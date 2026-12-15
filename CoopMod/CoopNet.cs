// CoopNet.cs - step 3 of the RE2 co-op mod: the network link.
// One PC hosts, the other joins by IP. They exchange a hello, measure ping, and send
// each other's player position 20 times a second. The other player is drawn as a marker
// over the game (step 4a); a real body comes next. Settings and stats are in the
// REFramework menu (Insert) under "REFramework.NET Script Generated UI" > "Co-op Net".
//
// Pure System.Net.Sockets UDP, no extra DLLs, so it works as a single runtime-compiled file.
// Use a ZeroTier or Tailscale IP for "Host IP" when playing over the internet.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Hexa.NET.ImGui;
using REFrameworkNET;
using REFrameworkNET.Attributes;
using REFrameworkNET.Callbacks;

public class CoopNet {
    const int ProtocolVersion = 19; // 19: levers, key item uses, files, maps; 18: doors + partner gun; 2: yaw; 3: anim layers; 4: equipped ammo + events; 5: appearance; 6: pickup sync; 7: boxed keys; 8: keys handed back on reconnect; 9: flag sync; 10: enemies; 11: cutscenes; 12: enemy kind; 13: enemy animation; 14: downed/revive; 15: out + spectate; 16: revive carries position; 17: save sync
    const byte MsgHello = 1, MsgPing = 2, MsgPong = 3, MsgState = 4, MsgBye = 5;
    const int SendIntervalMs = 50;        // 20 position updates a second
    const int TimeoutMs = 5000;           // peer counts as gone after 5 s of silence

    enum Role { None, Host, Guest }

    // --- settings (edited in the menu) ---
    static string s_hostIp = "127.0.0.1";
    static int s_port = 39500;

    // --- connection state (touched by game thread and receive thread) ---
    static readonly object s_lock = new();
    static Role s_role = Role.None;
    static UdpClient s_udp;
    static Thread s_recvThread;
    static volatile bool s_running;
    static IPEndPoint s_peer;             // guest: the host; host: whoever said hello last
    static long s_lastHeardMs = -1;
    static string s_status = "Not connected";

    // --- data from the peer ---
    static float s_remoteX, s_remoteY, s_remoteZ, s_remoteYaw;

    // --- animation (step 4c): what each motion layer is playing ---
    const int MaxLayers = 4;
    struct LayerState { public uint Bank, Motion; public float Frame, Speed; }
    static readonly LayerState[] s_localLayers = new LayerState[MaxLayers];
    static int s_localLayerCount;
    static readonly LayerState[] s_remoteLayers = new LayerState[MaxLayers];
    static volatile int s_remoteLayerCount;
    static readonly object s_animLock = new();
    static bool s_syncAnim = true;
    static string s_animStatus = "";
    static _System.Type s_motionType;
    static bool s_remoteHasPlayer;
    static uint s_remoteSeq;
    static double s_pingMs = -1;
    static int s_packetsIn, s_packetsOut;

    // --- local ---
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static long s_lastSendMs, s_lastPingMs;
    static uint s_sendSeq, s_pingSeq;
    static float s_localX, s_localY, s_localZ, s_localYaw;
    static bool s_localHasPlayer;

    // --- marker (step 4a) ---
    const float MarkerHeight = 1.7f;      // draw at head height above the feet position
    static bool s_showMarker = true;
    static bool s_columnMajor = true;     // verified in game 2026-12-13; untick if the marker is misplaced
    static float s_smX, s_smY, s_smZ;     // smoothed remote position
    static float s_smYaw;
    static long s_grabSnapUntil;          // a zombie P2 is fighting is right on them: place the body exactly                 // smoothed remote facing (radians)
    static bool s_smValid;
    static long s_lastUpdateMs;
    static bool s_markerOnScreen;
    static float s_markerNdcX, s_markerNdcY, s_markerDist;

    [PluginEntryPoint]
    public static void Main() { LoadBoxed(); InstallFlagHook(); API.LogInfo("[CoopNet] loaded"); }

    [PluginExitPoint]
    public static void Unload() {
        Stop();
        s_unloaded = true; // the flag hook may outlive a script reload; it checks this and does nothing
        // Take this copy's hooks out, so a Rider rebuild (script reload) doesn't leave hooks pointing at
        // unloaded code. Several reloads in one game run were followed by a crash (log 14:24).
        try {
            if (s_flagHook != null && s_flagDelegate != null)
                typeof(MethodHook).GetMethod("remove_OnPreStart")?.Invoke(s_flagHook, new object[] { s_flagDelegate });
        } catch (Exception e) { API.LogInfo("[CoopNet] flag unhook failed: " + e.Message); }
        DespawnGhost(); // a script reload would otherwise orphan the body
        foreach (var le in s_enemies.Values) if (le.Puppet) ReleasePuppet(le); // never leave zombies with their AI paused
        API.LogInfo("[CoopNet] unloaded");
    }

    // ---------------- game thread ----------------

    [Callback(typeof(UpdateBehavior), CallbackType.Post)]
    public static void OnUpdate() {
        ReadLocalPlayer();
        long now = s_clock.ElapsedMilliseconds;
        SmoothRemote(now);
        UpdateItems(now);
        if (s_role == Role.None) return;

        IPEndPoint peer;
        lock (s_lock) peer = s_peer;
        if (peer == null) return;

        if (now - s_lastSendMs >= SendIntervalMs) {
            s_lastSendMs = now;
            SendState(peer);
        }
        if (now - s_lastPingMs >= 1000) {
            s_lastPingMs = now;
            SendPing(peer);
            if (s_role == Role.Guest && s_lastHeardMs < 0) SendHello(peer); // keep knocking until the host answers
        }
        if (s_lastHeardMs >= 0 && now - s_lastHeardMs > TimeoutMs) {
            if (s_status != "Peer timed out") s_peerGone = true;
            s_status = "Peer timed out";
        }
    }

    // Packets arrive 20 times a second; ease toward the latest so the marker glides.
    static void SmoothRemote(long now) {
        float dt = Math.Clamp((now - s_lastUpdateMs) / 1000f, 0f, 0.25f);
        s_lastUpdateMs = now;
        if (!s_remoteHasPlayer) { s_smValid = false; return; }
        float tx = s_remoteX, ty = s_remoteY, tz = s_remoteZ;
        float dx = tx - s_smX, dy = ty - s_smY, dz = tz - s_smZ;
        if (!s_smValid || dx * dx + dy * dy + dz * dz > 25f || s_lastUpdateMs < s_snapGhostUntil || s_lastUpdateMs < s_grabSnapUntil) { // first sample, a jump over 5 m, or just revived: snap
            s_smX = tx; s_smY = ty; s_smZ = tz; s_smYaw = s_remoteYaw; s_smValid = true; return;
        }
        float a = 1f - MathF.Exp(-dt * 15f);
        s_smX += dx * a; s_smY += dy * a; s_smZ += dz * a;
        float dyaw = MathF.IEEERemainder(s_remoteYaw - s_smYaw, MathF.Tau); // shortest way round
        s_smYaw += dyaw * a;
    }

    // Project the remote player into screen space on the game thread, after the camera has moved.
    [Callback(typeof(BeginRendering), CallbackType.Pre)]
    public static void OnBeginRendering() {
        UpdateTradePrompt();
        s_markerOnScreen = false;
        if (!s_showMarker || !s_smValid) return;
        try {
            var cam = via.SceneManager.MainView?.PrimaryCamera;
            if (cam == null) return;
            var m = cam.ViewProjMatrix;
            float x = s_smX, y = s_smY + MarkerHeight, z = s_smZ;
            float cx, cy, cw;
            if (!s_columnMajor) { // row vector * matrix (DirectX style, translation in row 3)
                cx = x * m.m00 + y * m.m10 + z * m.m20 + m.m30;
                cy = x * m.m01 + y * m.m11 + z * m.m21 + m.m31;
                cw = x * m.m03 + y * m.m13 + z * m.m23 + m.m33;
            } else {              // matrix * column vector
                cx = m.m00 * x + m.m01 * y + m.m02 * z + m.m03;
                cy = m.m10 * x + m.m11 * y + m.m12 * z + m.m13;
                cw = m.m30 * x + m.m31 * y + m.m32 * z + m.m33;
            }
            if (cw <= 0.001f) return; // behind the camera
            s_markerNdcX = cx / cw;
            s_markerNdcY = cy / cw;
            if (MathF.Abs(s_markerNdcX) > 1.2f || MathF.Abs(s_markerNdcY) > 1.2f) return;
            if (s_localHasPlayer) {
                float dx = s_smX - s_localX, dy = s_smY - s_localY, dz = s_smZ - s_localZ;
                s_markerDist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            } else s_markerDist = -1;
            s_markerOnScreen = true;
        } catch {
            s_markerOnScreen = false;
        }
    }

    // Draw the marker on top of the game every frame, menu open or not.
    [Callback(typeof(ImGuiRender), CallbackType.Pre)]
    public static void OnImGuiRender() {
        DrawTrade();
        if (!s_markerOnScreen) return;
        var size = ImGui.GetIO().DisplaySize;
        var p = new System.Numerics.Vector2((s_markerNdcX + 1f) * 0.5f * size.X, (1f - s_markerNdcY) * 0.5f * size.Y);
        float r = s_markerDist > 0 ? Math.Clamp(60f / s_markerDist, 4f, 14f) : 8f;
        var dl = ImGui.GetBackgroundDrawList();
        uint fill = ImGui.GetColorU32(new System.Numerics.Vector4(0.2f, 0.9f, 1f, 0.85f));
        uint ring = ImGui.GetColorU32(new System.Numerics.Vector4(0f, 0f, 0f, 0.9f));
        uint text = ImGui.GetColorU32(new System.Numerics.Vector4(1f, 1f, 1f, 1f));
        dl.AddCircleFilled(p, r, fill);
        dl.AddCircle(p, r, ring, 0, 2f);
        string label = s_markerDist > 0 ? $"P2  {s_markerDist:F1} m" : "P2";
        dl.AddText(new System.Numerics.Vector2(p.X + r + 4f, p.Y - 7f), text, label);
    }

    // ---------------- body lifecycle: saves and disconnects (edge cases) ----------------
    // Saving with an extra character in the world can break a run (HUNK'y Friend warns about this),
    // so the body is removed just before any game save and put back a few seconds later.
    [MethodHook(typeof(app.ropeway.gamemastering.SaveDataManager), nameof(app.ropeway.gamemastering.SaveDataManager.requestSaveGameData), MethodHookType.Pre, false)]
    static PreHookResult OnSaveRequested(Span<ulong> args) {
        // Host-only saves: the guest's typewriter is refused (the game shows its own "couldn't save"),
        // and the host is asked to save. When the host saves, the guest's game autosaves at the same
        // moment, so both PCs keep a save from the same point.
        if (!s_unloaded && s_hostOnlySaves && s_role == Role.Guest && s_remoteHasPlayer) {
            s_guestSaveBlocked = true;
            return PreHookResult.Skip;
        }
        RemoveBodyForSave("save");
        if (!s_unloaded && s_role == Role.Host && s_remoteHasPlayer) s_tellSaved = true;
        return PreHookResult.Continue;
    }
    static bool s_hostOnlySaves = true, s_syncSaving, s_joinHostAfterLoad = true;
    static volatile bool s_guestSaveBlocked, s_tellSaved, s_syncSaveRequested;
    static ulong s_lastPlayerAddr;
    static long s_playerChangedAt = -1, s_nextGhostCheck;

    static void UpdateSaves(long now) {
        if (s_guestSaveBlocked) {
            s_guestSaveBlocked = false;
            Toast("Only the host saves in co-op. Asked P2 to save; your game saves when theirs does");
            SendEvent(EvSave, w => w.Write((byte)1)); // 1 = please save
        }
        if (s_tellSaved) { s_tellSaved = false; SendEvent(EvSave, w => w.Write((byte)0)); } // 0 = I saved
        if (s_syncSaveRequested) {
            s_syncSaveRequested = false;
            try {
                s_syncSaving = true;
                bool ok = API.GetManagedSingletonT<app.ropeway.gamemastering.SaveDataManager>().requestSaveGameDataAuto();
                Toast(ok ? "P2 saved, so your game saved too (autosave slot)" : "P2 saved, but your autosave was refused");
                API.LogInfo("[CoopNet] synced autosave: " + ok);
            } catch (Exception e) { API.LogInfo("[CoopNet] synced autosave failed: " + e.Message); }
            finally { s_syncSaving = false; }
        }
        // after a load or a respawn the player object is new: the guest goes back to the host
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            ulong addr = player != null ? (player as IObject).GetAddress() : 0;
            if (addr != 0 && addr != s_lastPlayerAddr) {
                if (s_lastPlayerAddr != 0) { s_playerChangedAt = now; s_gameOverAllowed = false; API.LogInfo("[CoopNet] new player object (load or respawn)"); }
                s_lastPlayerAddr = addr;
            }
        } catch { }
        if (s_playerChangedAt >= 0 && now - s_playerChangedAt > 3000) {
            s_playerChangedAt = -1;
            if (s_joinHostAfterLoad && s_role == Role.Guest && s_remoteHasPlayer) {
                float dx = s_remoteX - s_localX, dz = s_remoteZ - s_localZ;
                if (dx * dx + dz * dz > 20f * 20f) { RequestTeleport(s_remoteX, s_remoteY, s_remoteZ); Toast("Loaded: joining P2"); }
            }
        }
        // the body goes with the old scene on a load: notice and bring it back
        if (s_ghost != null && now >= s_nextGhostCheck) {
            s_nextGhostCheck = now + 1000;
            bool lost = false;
            try { var t = s_ghost.Transform; if (t == null) lost = true; } catch { lost = true; }
            if (lost) {
                int keep = s_lastSpawnIndex;
                s_ghost = null; s_spawned.Clear(); s_borrowedBanks = false;
                s_lastSpawnIndex = keep; s_respawnAt = now + 2000;
                API.LogInfo("[CoopNet] P2's body was removed by a scene change; respawning");
            }
        }
    }

    [MethodHook(typeof(app.ropeway.gamemastering.SaveDataManager), nameof(app.ropeway.gamemastering.SaveDataManager.requestSaveGameDataAuto), MethodHookType.Pre, false)]
    static PreHookResult OnAutoSaveRequested(Span<ulong> args) { RemoveBodyForSave(s_syncSaving ? "save with P2" : "autosave"); return PreHookResult.Continue; }

    static void RemoveBodyForSave(string what) {
        try {
            if (s_ghost == null && s_spawned.Count == 0) return;
            int keep = s_lastSpawnIndex;
            DespawnGhost();
            s_lastSpawnIndex = keep;
            s_respawnAt = s_clock.ElapsedMilliseconds + 4000;
            Toast($"P2's body removed for the {what}; it comes back in a few seconds");
        } catch (Exception e) {
            API.LogError("[CoopNet] save hook: " + e.Message);
        }
    }

    // Peer left: remove the body. Peer back: bring it back (same prefab as before).
    static void HandleBodyLifecycle(long now) {
        if (s_peerGone) {
            s_peerGone = false;
            if (s_ghost != null) { int keep = s_lastSpawnIndex; DespawnGhost(); s_lastSpawnIndex = keep; Toast("P2 left; body removed"); }
            s_boxKeysRequested = true;
        }
        if (s_boxKeysRequested) { s_boxKeysRequested = false; BoxPartnerKeys(); }
        if (s_peerBack) {
            s_peerBack = false;
            if (s_ghost == null && s_lastSpawnIndex >= 0) s_respawnAt = now + 500;
            SendBoxedKeys();
        }
        if (s_respawnAt >= 0 && now >= s_respawnAt && SaveBusy()) s_respawnAt = now + 1000; // never spawn mid-save
        if (s_respawnAt >= 0 && now >= s_respawnAt) {
            s_respawnAt = -1;
            if (s_ghost == null && s_lastSpawnIndex >= 0 && s_role != Role.None && s_remoteHasPlayer) {
                if (s_prefabs.Count == 0) ScanPrefabs();
                SpawnGhost(s_lastSpawnIndex);
            }
        }
        // Partner body appears by itself once the partner is in the game (unless you removed it by hand).
        if (s_autoPartnerBody && !s_bodyRemovedByHand && s_ghost == null && s_respawnAt < 0
            && s_role != Role.None && s_remoteHasPlayer && now >= s_nextAutoBody
            && s_lastHeardMs >= 0 && now - s_lastHeardMs < 2000 && !s_peerGone && !SaveBusy() && !s_inCutscene) {
            s_nextAutoBody = now + 3000; // first try may only start loading the prefab
            API.LogInfo("[CoopNet] partner is in the game, adding their body");
            SpawnPartnerBody();
        }
        // Guest joins wherever their own save left them: once per session, jump to the host.
        if (s_role == Role.Guest && s_joinTeleport && !s_joinTpDone && s_remoteHasPlayer && !s_peerGone
            && s_lastHeardMs >= 0 && now - s_lastHeardMs < 1000 && !SaveBusy() && !InAnyScene()) {
            if (s_joinTpAt < 0) s_joinTpAt = now + 3000; // let positions settle first
            else if (now >= s_joinTpAt) {
                s_joinTpDone = true;
                float dx = s_remoteX - s_localX, dz = s_remoteZ - s_localZ;
                if (dx * dx + dz * dz > 8f * 8f) {
                    API.LogInfo($"[CoopNet] joined {MathF.Sqrt(dx * dx + dz * dz):F0} m from the host, teleporting to them");
                    RequestTeleport(s_remoteX, s_remoteY, s_remoteZ);
                }
            }
        }
        if (s_role == Role.None) { s_joinTpDone = false; s_joinTpAt = -1; }
    }
    static bool s_joinTeleport = true, s_joinTpDone;
    static long s_joinTpAt = -1;

    // ---------------- ghost body (step 4b) ----------------
    // The game keeps prefabs for each survivor (Leon, Claire, ...) in SurvivorManager, in three
    // roles: Player (controllable), Npc (AI partner) and Actor (cutscene puppet). We list them,
    // spawn one as the other player's body, and pin it to the network position every frame.
    // Which role makes the best ghost is what this step finds out.

    static readonly List<via.Prefab> s_prefabs = new();
    static readonly List<app.ropeway.SurvivorPrefabInfo> s_infos = new();
    static readonly List<bool> s_prefabReady = new();
    static volatile int s_loadRequest = -1;
    static volatile bool s_forceVisibleRequested;
    static string s_ghostInfo = "";
    static int s_dressFrames;             // >0 while we wait to dress a fresh body

    // Stray survivors: bodies left by older builds (they were never tracked) or anything else that
    // has a costume changer and isn't the real player. Listed so you can remove them by hand.
    static readonly List<via.GameObject> s_strays = new();
    static readonly List<string> s_strayLabels = new();
    static volatile bool s_strayScanRequested;
    static volatile int s_strayRemoveRequest = -1;

    // Body components with on/off switches, to find which ones make a Player copy react to your controller.
    static readonly List<via.Behavior> s_ghostBehaviors = new();
    static readonly List<string> s_ghostBehaviorNames = new();
    static bool[] s_ghostBehaviorOn = Array.Empty<bool>();
    static volatile int s_toggleRequest = -1;
    static uint s_missingBank;
    static readonly List<string> s_prefabLabels = new();
    static volatile bool s_scanRequested, s_despawnRequested;
    static volatile int s_spawnRequest = -1;
    static via.GameObject s_ghost;
    static readonly List<via.GameObject> s_spawned = new(); // everything we created, so nothing is left behind
    static string s_ghostStatus = "No body spawned";

    // via.vec3 is a proxy interface, so build a fresh value from Zero * 0 (never modify Zero itself).
    static via.vec3 Vec(float x, float y, float z) {
        var v = via.vec3.Zero * 0f;
        v.x = x; v.y = y; v.z = z;
        return v;
    }

    static float YawFromQuat(float x, float y, float z, float w) =>
        MathF.Atan2(2f * (w * y + x * z), 1f - 2f * (x * x + y * y));

    // Requests from the menu are carried out here, on the game thread.
    static void ProcessGhostRequests() {
        if (s_scanRequested) { s_scanRequested = false; ScanPrefabs(); }
        if (s_despawnRequested) { s_despawnRequested = false; DespawnGhost(); s_lastSpawnIndex = -1; s_bodyRemovedByHand = true; } // manual removal: don't bring it back
        if (s_partnerBodyRequested) { s_partnerBodyRequested = false; SpawnPartnerBody(); }
        if (s_borrowBanksRequested) { s_borrowBanksRequested = false; if (s_ghost != null) BorrowBanks(); }
        int idx = s_spawnRequest;
        if (idx >= 0) { s_spawnRequest = -1; SpawnGhost(idx); }
        int li = s_loadRequest;
        if (li >= 0) { s_loadRequest = -1; LoadPrefab(li); }
        if (s_forceVisibleRequested) { s_forceVisibleRequested = false; ForceVisible(); }
        if (s_strayScanRequested) { s_strayScanRequested = false; ScanStrays(); }
        int sr = s_strayRemoveRequest;
        if (sr >= 0) { s_strayRemoveRequest = -1; RemoveStray(sr); }
        int tr = s_toggleRequest;
        if (tr >= 0) { s_toggleRequest = -1; ToggleBehavior(tr); }
        if (s_dressFrames > 0 && s_ghost != null) { s_dressFrames--; if (TryDressGhost()) s_dressFrames = 0; }
        if (s_ghost != null && (s_clock.ElapsedMilliseconds % 500) < 20) DescribeGhost();
    }

    static void ScanPrefabs() {
        s_prefabs.Clear();
        s_prefabLabels.Clear();
        s_infos.Clear();
        s_prefabReady.Clear();
        try {
            var sm = API.GetManagedSingletonT<app.ropeway.SurvivorManager>();
            if (sm == null) { s_ghostStatus = "SurvivorManager not found"; return; }
            var list = sm.PrefabInfoList;
            int n = list.Count;
            for (int i = 0; i < n; i++) {
                var info = list[i];
                if (info == null) continue;
                var prefab = info.Prefab;
                string path = prefab?.Path ?? "(no prefab)";
                bool ready = prefab != null && prefab.Ready;
                s_prefabs.Add(prefab);
                s_infos.Add(info);
                s_prefabReady.Add(ready);
                s_prefabLabels.Add($"{info.RoleType} {info.SurvivorType}  {(ready ? "ready" : "not loaded")}  {path}");
                API.LogInfo($"[CoopNet] prefab {i}: {s_prefabLabels[^1]}");
            }
            s_ghostStatus = $"Found {s_prefabs.Count} survivor prefabs";
        } catch (Exception e) {
            s_ghostStatus = "Scan failed: " + e.Message;
            API.LogError("[CoopNet] " + s_ghostStatus);
        }
    }

    static int s_lastSpawnIndex = -1;    // so the body can come back after a save or a reconnect
    static long s_respawnAt = -1;
    static bool SaveBusy() {
        try { var sm = API.GetManagedSingletonT<app.ropeway.gamemastering.SaveDataManager>(); return sm != null && sm.IsBusy; }
        catch { return false; }
    }
    static volatile bool s_peerGone, s_peerBack;

    static volatile bool s_partnerBodyRequested;
    static bool s_autoPartnerBody = true, s_bodyRemovedByHand;
    static long s_nextAutoBody;
    static void SpawnPartnerBody() {
        s_bodyRemovedByHand = false;
        ScanPrefabs(); // refreshes the "ready" flags after a load
        string want = $"ACTOR PL{(ScenarioCharacter() == Claire ? "1000" : "0000")} ";
        int idx = s_prefabLabels.FindIndex(l => l.StartsWith(want));
        if (idx < 0) { s_ghostStatus = $"No {want.Trim()} prefab found; press Scan survivor prefabs"; return; }
        if (!s_prefabReady[idx]) { LoadPrefab(idx); s_ghostStatus = $"Loading {want.Trim()}; press Spawn partner body again in a few seconds"; return; }
        DespawnGhost();
        SpawnGhost(idx);
    }

    static void SpawnGhost(int idx) {
        DespawnGhost();
        s_lastSpawnIndex = idx;
        try {
            if (idx >= s_prefabs.Count || s_prefabs[idx] == null) { s_ghostStatus = "No such prefab"; return; }
            var prefab = s_prefabs[idx];
            if (!prefab.Ready) { s_ghostStatus = "That prefab isn't loaded in this area"; return; }
            var pos = s_smValid ? Vec(s_smX, s_smY, s_smZ)
                                : Vec(s_localX + 1.5f, s_localY, s_localZ); // beside me when nobody is connected
            s_ghost = prefab.instantiate(pos);
            s_borrowedBanks = false;
            if (s_ghost != null) { s_ghost.Name = "CoopGhost"; s_spawned.Add(s_ghost); }
            s_ghostStatus = s_ghost != null ? $"Spawned: {s_prefabLabels[idx]}" : "instantiate returned null";
            API.LogInfo("[CoopNet] " + s_ghostStatus);
            if (s_ghost != null) { s_dressFrames = 120; ListGhostBehaviors(); DescribeGhost(); API.LogInfo("[CoopNet] body: " + s_ghostInfo.Replace("\n", " | ")); }
        } catch (Exception e) {
            s_ghost = null;
            s_ghostStatus = "Spawn failed: " + e.Message;
            API.LogError("[CoopNet] " + s_ghostStatus);
        }
    }

    // Ask the game to stream a prefab in. It loads in the background; scan again after a moment.
    static void LoadPrefab(int idx) {
        try {
            if (idx >= s_infos.Count) return;
            var info = s_infos[idx];
            var sm = API.GetManagedSingletonT<app.ropeway.SurvivorManager>();
            sm.loadPrefab(info);
            s_ghostStatus = $"Load requested for {s_prefabLabels[idx].Split("  ")[0]}; press Scan again in a few seconds";
            API.LogInfo("[CoopNet] " + s_ghostStatus);
        } catch (Exception e) {
            s_ghostStatus = "Load failed: " + e.Message;
            API.LogError("[CoopNet] " + s_ghostStatus);
        }
    }

    // A survivor prefab is only a skeleton plus props (hence the floating flashlight). Its body, face and
    // hair are separate costume prefabs that SurvivorCostumeChanger attaches. Copy the local player's
    // costume onto the spawned body so the changer builds the visible parts.
    static _System.Type s_changerType;
    static app.ropeway.survivor.SurvivorCostumeChanger GetChanger(via.GameObject go) {
        s_changerType ??= app.ropeway.survivor.SurvivorCostumeChanger.REFType.GetRuntimeType().As<_System.Type>();
        var c = go?.getComponent(s_changerType);
        return c == null ? null : (c as IObject).As<app.ropeway.survivor.SurvivorCostumeChanger>();
    }

    static bool TryDressGhost() {
        try {
            var mine = GetChanger(API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);
            var theirs = GetChanger(s_ghost);
            if (mine == null || theirs == null) {
                if (s_dressFrames == 1) s_ghostStatus = $"No costume changer found (mine {(mine != null)}, body {(theirs != null)})";
                return false;
            }
            if (s_remoteAppearanceType >= 0) {
                s_dressedGhostAs = -2; // KeepGhostDressed applies the partner's own look
                KeepGhostDressed();
                return true;
            }
            theirs.change(mine.SurvivorType, mine.CurrentCostume);
            s_ghostStatus = $"Dressed body as {mine.SurvivorType} / {mine.CurrentCostume}";
            API.LogInfo("[CoopNet] " + s_ghostStatus);
            return true;
        } catch (Exception e) {
            s_ghostStatus = "Dress failed: " + e.Message;
            API.LogError("[CoopNet] " + s_ghostStatus);
            return true; // don't retry an error every frame
        }
    }

    // Turn drawing and updating on for the body and everything parented under it.
    static void ForceVisible() {
        if (s_ghost == null) { s_ghostStatus = "No body to show"; return; }
        int n = 0;
        try {
            var stack = new Stack<via.Transform>();
            stack.Push(s_ghost.Transform);
            while (stack.Count > 0 && n < 500) {
                var t = stack.Pop();
                var go = t.GameObject;
                if (go != null) { go.DrawSelf = true; go.UpdateSelf = true; n++; }
                foreach (var c in t.Children) stack.Push(c);
            }
            s_ghostStatus = $"Forced {n} objects visible";
        } catch (Exception e) {
            s_ghostStatus = $"Force visible stopped after {n}: {e.Message}";
        }
        API.LogInfo("[CoopNet] " + s_ghostStatus);
    }

    // What the spawned body looks like to the engine, to find out why it might not show.
    static void DescribeGhost() {
        var sb = new System.Text.StringBuilder();
        var go = s_ghost;
        if (go == null) { s_ghostInfo = ""; return; }
        void Try(string label, Func<string> f) {
            try { sb.Append(label).Append(' ').Append(f()).Append("  "); }
            catch (Exception e) { sb.Append(label).Append(" <").Append(e.Message).Append(">  "); }
        }
        Try("Name", () => go.Name);
        Try("DrawSelf", () => go.DrawSelf.ToString());
        Try("UpdateSelf", () => go.UpdateSelf.ToString());
        Try("Pos", () => { var p = go.Transform.Position; return $"({p.x:F2}, {p.y:F2}, {p.z:F2})"; });
        Try("Costume changer", () => GetChanger(go) != null ? "yes" : "no");
        Try("Body mesh", () => GetChanger(go)?.BodyObject != null ? "yes" : "no");
        sb.Append("\nComponents:");
        try {
            int count = 0;
            foreach (var c in go.Components) {
                if (c == null) continue;
                sb.Append(count % 3 == 0 ? "\n  " : ", ");
                sb.Append((c as IObject)?.GetTypeDefinition()?.FullName ?? "?");
                if (++count >= 30) { sb.Append(" ..."); break; }
            }
        } catch (Exception e) { sb.Append(" <").Append(e.Message).Append('>'); }
        s_ghostInfo = sb.ToString();
    }

    static _System.Type s_behaviorType;

    static void ScanStrays() {
        s_strays.Clear(); s_strayLabels.Clear();
        try {
            var me = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            s_changerType ??= app.ropeway.survivor.SurvivorCostumeChanger.REFType.GetRuntimeType().As<_System.Type>();
            var found = via.SceneManager.CurrentScene.findComponents(s_changerType);
            foreach (var c in found) {
                var go = c?.GameObject;
                if (go == null || go.Equals(me)) continue;
                bool mine = s_ghost != null && go.Equals(s_ghost);
                var p = go.Transform.Position;
                float dx = p.x - s_localX, dz = p.z - s_localZ;
                s_strays.Add(go);
                s_strayLabels.Add($"{go.Name}{(mine ? " (current body)" : "")}  {MathF.Sqrt(dx * dx + dz * dz):F1} m away");
            }
            s_ghostStatus = $"Found {s_strays.Count} other survivor objects";
        } catch (Exception e) {
            s_ghostStatus = "Stray scan failed: " + e.Message;
        }
        API.LogInfo("[CoopNet] " + s_ghostStatus + ": " + string.Join(" | ", s_strayLabels));
    }

    static void RemoveStray(int i) {
        if (i >= s_strays.Count) return;
        try {
            var go = s_strays[i];
            if (s_ghost != null && go.Equals(s_ghost)) { DespawnGhost(); }
            else via.GameObject.destroy(go);
            s_ghostStatus = "Removed " + s_strayLabels[i];
        } catch (Exception e) {
            s_ghostStatus = "Remove failed: " + e.Message;
        }
        ScanStrays();
    }

    static void ListGhostBehaviors() {
        s_ghostBehaviors.Clear(); s_ghostBehaviorNames.Clear();
        try {
            s_behaviorType ??= via.Behavior.REFType.GetRuntimeType().As<_System.Type>();
            foreach (var c in s_ghost.Components) {
                if (c == null) continue;
                var io = c as IObject;
                var td = io?.GetTypeDefinition();
                if (td == null || !td.IsDerivedFrom(via.Behavior.REFType)) continue;
                s_ghostBehaviors.Add(io.As<via.Behavior>());
                s_ghostBehaviorNames.Add(td.FullName);
            }
            s_ghostBehaviorOn = new bool[s_ghostBehaviors.Count];
            for (int i = 0; i < s_ghostBehaviors.Count; i++) s_ghostBehaviorOn[i] = s_ghostBehaviors[i].Enabled;
        } catch (Exception e) {
            s_ghostStatus = "Listing components failed: " + e.Message;
        }
    }

    static void ToggleBehavior(int i) {
        if (i >= s_ghostBehaviors.Count) return;
        try {
            bool on = !s_ghostBehaviors[i].Enabled;
            s_ghostBehaviors[i].Enabled = on;
            s_ghostBehaviorOn[i] = on;
            API.LogInfo($"[CoopNet] body component {s_ghostBehaviorNames[i]} -> {(on ? "on" : "off")}");
        } catch (Exception e) {
            s_ghostStatus = "Toggle failed: " + e.Message;
        }
    }

    // Destroys every body this plugin spawned, not only the current one. Earlier versions only
    // removed the last body, which left orphans such as a floating flashlight from test spawns.
    static void DespawnGhost() {
        DestroyGhostWeapon();
        DestroyGhostFlash();
        foreach (var go in s_spawned) {
            try { via.GameObject.destroy(go); } catch { }
        }
        s_spawned.Clear();
        s_ghostBehaviors.Clear(); s_ghostBehaviorNames.Clear(); s_ghostBehaviorOn = Array.Empty<bool>();
        s_ghost = null;
        s_ghostInfo = "";
        s_ghostStatus = "Body removed";
    }

    // After the game has animated and moved everything, put the ghost where the other player is.
    [Callback(typeof(LateUpdateBehavior), CallbackType.Post)]
    public static void OnLateUpdate() {
        ProcessGhostRequests();
        HandleBodyLifecycle(s_clock.ElapsedMilliseconds);
        if (s_ghost == null || !s_smValid) return;
        try {
            var t = s_ghost.Transform;
            t.Position = Vec(s_smX, s_smY, s_smZ);
            float h = s_smYaw * 0.5f;
            var rot = t.Rotation;
            rot.x = 0f; rot.y = MathF.Sin(h); rot.z = 0f; rot.w = MathF.Cos(h);
            t.Rotation = rot;
            try { ApplyRemoteMotion(); } catch (Exception e) { s_animStatus = "Anim error: " + e.Message; }
            try { UpdateGhostExtras(s_clock.ElapsedMilliseconds); } catch (Exception e) { s_weaponStatus = "Body extras error: " + e.Message; }
        } catch {
            s_ghost = null; // destroyed by the game, e.g. on an area change
            s_ghostStatus = "Body was removed by the game (area change?)";
        }
    }

    static via.motion.Motion GetMotion(via.GameObject go) {
        s_motionType ??= via.motion.Motion.REFType.GetRuntimeType().As<_System.Type>();
        var c = go?.getComponent(s_motionType);
        return c == null ? null : (c as IObject).As<via.motion.Motion>();
    }

    // Copy my player's dynamic motion banks onto the body, so a body built on another skeleton
    // (Claire's) can still play the motions the other player's game sends (Leon's bank 10000 etc).
    static volatile bool s_borrowBanksRequested;
    static bool s_borrowedBanks;
    static long s_nextBorrow;
    static void BorrowBanks() {
        try {
            var mine = GetMotion(API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);
            var body = GetMotion(s_ghost);
            if (mine == null || body == null) { s_animStatus = "Borrow banks: no player or no body"; return; }
            int myCount = mine.getDynamicMotionBankCount(), bodyCount = body.getDynamicMotionBankCount();
            // Main bank list first (bank 1, the base locomotion, lives here, not in the dynamic list).
            string mainNote = "main bank list kept";
            try {
                var asset = mine.MotionBankAsset;
                if (asset != null) { body.MotionBankAsset = asset; mainNote = "main bank list copied"; }
            } catch (Exception e) { mainNote = "main bank list copy failed: " + e.Message; }
            // Then mirror the dynamic list exactly (replacing, so pressing twice doesn't stack copies).
            body.setDynamicMotionBankCount(myCount);
            for (int i = 0; i < myCount; i++) body.setDynamicMotionBank(i, mine.getDynamicMotionBank(i));
            s_animStatus = $"Borrowed {myCount} dynamic motion banks (body had {bodyCount}), {mainNote}";
            API.LogInfo("[CoopNet] " + s_animStatus);
        } catch (Exception e) {
            s_animStatus = "Borrow banks failed: " + e.Message;
            API.LogError("[CoopNet] " + s_animStatus);
        }
    }

    static void ReadLocalMotion(via.GameObject player) {
        try {
            var motion = GetMotion(player);
            if (motion == null) { s_localLayerCount = 0; return; }
            int n = (int)Math.Min(motion.getLayerCount(), (uint)MaxLayers);
            for (int i = 0; i < n; i++) {
                var layer = motion.getLayer((uint)i);
                if (layer == null) { n = i; break; }
                s_localLayers[i] = new LayerState {
                    Bank = layer.MotionBankID, Motion = layer.MotionID, Frame = layer.Frame, Speed = layer.Speed
                };
            }
            s_localLayerCount = n;
        } catch {
            s_localLayerCount = 0;
        }
    }

    // Make the body play what the other player's character is playing. Same character, same
    // motion banks, so bank and motion ids line up. Only switch when the motion changes, and only
    // correct the frame when it drifts, so the body animates smoothly between packets.
    static void ApplyRemoteMotion() {
        if (!s_syncAnim) return;
        var motion = GetMotion(s_ghost);
        if (motion == null) { s_animStatus = "Body has no Motion component"; return; }
        if ((s_partnerDowned || s_partnerOut) && GhostLieDown(motion)) return;
        LayerState[] layers = new LayerState[MaxLayers];
        int n;
        lock (s_animLock) { n = s_remoteLayerCount; Array.Copy(s_remoteLayers, layers, n); }
        int applied = 0, missing = 0;
        uint ghostLayers = motion.getLayerCount();
        for (int i = 0; i < n && i < ghostLayers; i++) {
            var want = layers[i];
            if (want.Bank == 0 && want.Motion == 0) continue;
            var layer = motion.getLayer((uint)i);
            if (layer == null) continue;
            if (layer.MotionBankID != want.Bank || layer.MotionID != want.Motion) {
                if (motion.findMotionBank(want.Bank) == null) { missing++; s_missingBank = want.Bank; continue; }
                // blend into the new motion over a few frames instead of snapping (the snaps looked janky)
                if (s_blendFrames > 0) layer.changeMotion(want.Bank, want.Motion, want.Frame, s_blendFrames, via.motion.InterpolationMode.CrossFade, via.motion.InterpolationCurve.Smooth);
                else layer.changeMotion(want.Bank, want.Motion, want.Frame);
            } else if (MathF.Abs(layer.Frame - want.Frame) > s_resyncFrames && !(want.Speed > 0f && layer.Frame > want.Frame && layer.Frame - want.Frame < s_resyncFrames * 3f)) {
                layer.Frame = want.Frame; // resync when well off (a body running a little ahead of a 50 ms old packet is fine)
            }
            layer.Speed = want.Speed;
            applied++;
        }
        // my own loaded banks change (weapons, situations), so borrow again when the partner needs one the body lacks
        long nowB = s_clock.ElapsedMilliseconds;
        if (missing > 0 && nowB >= s_nextBorrow) { s_nextBorrow = nowB + 2000; s_borrowedBanks = true; BorrowBanks(); return; }
        s_animStatus = $"Anim: {applied}/{n} layers synced" + (missing > 0 ? $", {missing} need bank {s_missingBank} which this body lacks" : "")
                     + $"  (body has {ghostLayers} layers)";
    }


    // ---------------- the partner's gun, flashlight and colliders (body extras) ----------------
    // Gun: the partner sends the weapon type they have equipped. The body gets its own copy of that
    // weapon's prefab (EquipmentManager.PrefabInfoList), with the weapon's scripts and colliders off,
    // parented to the same hand joint my own gun hangs from, at my gun's local offset.
    // Flashlight: the body's own flashlight piece floats; it is attached to the joint my flashlight uses.
    // Colliders: everything that can collide or be hit on the body is switched off, so it no longer
    // blocks aiming or shots beside it (enemies near the partner are fought on the partner's PC anyway).
    static int s_localWeaponType, s_remoteWeaponType;
    static via.GameObject s_ghostWeapon, s_ghostWeaponOwner;
    static int s_ghostWeaponType;
    static string s_weaponJoint;
    static int s_weaponLocalFor = -1;
    static float s_wpx, s_wpy, s_wpz, s_wqx, s_wqy, s_wqz, s_wqw = 1f;
    static long s_nextWeaponRead, s_nextWeaponTry, s_nextExtrasSweep;
    static string s_weaponStatus = "", s_extrasStatus = "";
    static bool s_showPartnerGun = true, s_ghostNoColliders = true, s_hierarchyDumped;
    static float s_blendFrames = 8f, s_resyncFrames = 8f;
    static readonly HashSet<string> s_disabledTypes = new();

    static void ReadLocalWeapon(via.GameObject player) {
        long now = s_clock.ElapsedMilliseconds;
        if (now < s_nextWeaponRead) return;
        s_nextWeaponRead = now + 250;
        try {
            var em = API.GetManagedSingletonT<app.ropeway.EquipmentManager>();
            if (em == null) return;
            int wt = (int)em.CurrentWeaponType;
            s_localWeaponType = wt > 0 && wt < 1000 ? wt : 0;
            via.GameObject w = null;
            try { w = em.getMainWeapon(); } catch { }
            if (w == null || string.IsNullOrEmpty(w.Transform.ParentJoint)) {
                // getMainWeapon gave nothing on the Game Pass build: the gun is a child of my player
                // named wpNNNN hanging from a hand joint (hierarchy.txt: "wp0000 @r_weapon")
                var c = player?.Transform.Child; int guard = 0;
                while (c != null && guard++ < 200) {
                    try { var go = c.GameObject; string nm = go.Name ?? ""; if (nm.StartsWith("wp") && !string.IsNullOrEmpty(c.ParentJoint)) { w = go; break; } } catch { }
                    c = c.Next;
                }
            }
            if (w == null) return;
            var t = w.Transform;
            string joint = t.ParentJoint;
            if (!string.IsNullOrEmpty(joint) && joint != s_weaponJoint) { s_weaponJoint = joint; API.LogInfo($"[CoopNet] my gun hangs from joint '{joint}' (parent {t.Parent?.GameObject?.Name})"); }
            var lp = t.LocalPosition; var lq = t.LocalRotation;
            s_wpx = lp.x; s_wpy = lp.y; s_wpz = lp.z; s_wqx = lq.x; s_wqy = lq.y; s_wqz = lq.z; s_wqw = lq.w;
            s_weaponLocalFor = s_localWeaponType;
        } catch { }
    }

    static void DestroyGhostWeapon() {
        var w = s_ghostWeapon; s_ghostWeapon = null; s_ghostWeaponType = 0;
        if (w == null) return;
        try { if (s_ghostWeaponOwner != null && s_ghostWeaponOwner == s_ghost) via.GameObject.destroy(w); } catch { }
        s_ghostWeaponOwner = null;
    }

    static void UpdateGhostExtras(long now) {
        if (s_ghost == null) return;
        if (s_ghostWeaponOwner != null && s_ghostWeaponOwner != s_ghost) { s_ghostWeapon = null; s_ghostWeaponOwner = null; } // went with an old body
        // gun
        int want = s_showPartnerGun && !s_partnerDowned && !s_partnerOut ? s_remoteWeaponType : 0;
        if (s_ghostWeapon != null && want != s_ghostWeaponType) DestroyGhostWeapon();
        if (s_ghostWeapon == null && want > 0 && now >= s_nextWeaponTry) { s_nextWeaponTry = now + 2000; SpawnGhostWeapon(want); }
        if (s_ghostWeapon != null) {
            try {
                bool show = !s_ghostHiddenForCutscene; if (s_ghostWeapon.DrawSelf != show) s_ghostWeapon.DrawSelf = show;
                var gt = s_ghostWeapon.Transform;
                string j = string.IsNullOrEmpty(s_weaponJoint) ? "r_weapon" : s_weaponJoint;
                if (gt.ParentJoint != j) gt.ParentJoint = j; // my gun's joint may only be known after the body's gun spawned
                if (s_weaponLocalFor == s_ghostWeaponType) {
                    gt.LocalPosition = Vec(s_wpx, s_wpy, s_wpz);
                    var q = gt.LocalRotation; q.x = s_wqx; q.y = s_wqy; q.z = s_wqz; q.w = s_wqw; gt.LocalRotation = q;
                }
            } catch { s_ghostWeapon = null; }
        }
        // colliders and the flashlight: costume parts arrive late, so sweep now and then
        if (now >= s_nextExtrasSweep) {
            s_nextExtrasSweep = now + 3000;
            if (s_ghostNoColliders) SweepGhost();
            AttachGhostFlashlight();
            if (!s_hierarchyDumped) { s_hierarchyDumped = true; DumpHierarchies(); }
        }
    }

    static void SpawnGhostWeapon(int type) {
        try {
            var em = API.GetManagedSingletonT<app.ropeway.EquipmentManager>();
            var list = em?.PrefabInfoList;
            if (list == null) { s_weaponStatus = "No weapon list"; return; }
            app.ropeway.WeaponPrefabInfo info = null;
            for (int i = 0; i < list.Count; i++) { var x = list[i]; if (x != null && (int)x.Type == type) { info = x; break; } }
            if (info == null) { s_weaponStatus = $"No prefab for weapon {(app.ropeway.EquipmentDefine.WeaponType)type}"; return; }
            var pf = (info as IObject).As<app.ropeway.PrefabInfo>().Prefab;
            if (pf == null) { s_weaponStatus = "Weapon prefab missing"; return; }
            if (!pf.Ready) {
                (info as IObject).As<app.ropeway.PrefabInfo>().load();
                s_weaponStatus = $"Loading {(app.ropeway.EquipmentDefine.WeaponType)type}";
                return;
            }
            var gp = s_ghost.Transform.Position;
            var go = pf.instantiate(Vec(gp.x, gp.y + 1f, gp.z));
            if (go == null) { s_weaponStatus = "Weapon instantiate returned null"; return; }
            go.Name = "CoopGhostWeapon";
            int off = DisableLogic(go, true);
            var t = go.Transform;
            t.setParent(s_ghost.Transform, false);
            t.ParentJoint = string.IsNullOrEmpty(s_weaponJoint) ? "r_weapon" : s_weaponJoint;
            if (s_weaponLocalFor == type) {
                t.LocalPosition = Vec(s_wpx, s_wpy, s_wpz);
                var q = t.LocalRotation; q.x = s_wqx; q.y = s_wqy; q.z = s_wqz; q.w = s_wqw; t.LocalRotation = q;
            } else {
                t.LocalPosition = Vec(0f, 0f, 0f);
                var q = t.LocalRotation; q.x = 0f; q.y = 0f; q.z = 0f; q.w = 1f; t.LocalRotation = q;
            }
            s_ghostWeapon = go; s_ghostWeaponOwner = s_ghost; s_ghostWeaponType = type;
            s_weaponStatus = $"Partner holds {(app.ropeway.EquipmentDefine.WeaponType)type} (joint '{s_weaponJoint ?? "none yet"}', {off} scripts/colliders off)";
            API.LogInfo("[CoopNet] " + s_weaponStatus);
        } catch (Exception e) { s_weaponStatus = "Partner gun failed: " + e.Message; API.LogInfo("[CoopNet] " + s_weaponStatus); }
    }

    // Visit a GameObject and everything under it.
    static void ForEachDescendant(via.GameObject root, Action<via.GameObject, int> visit, int depth = 0) {
        if (root == null || depth > 12) return;
        visit(root, depth);
        try {
            var c = root.Transform.Child;
            int guard = 0;
            while (c != null && guard++ < 200) { ForEachDescendant(c.GameObject, visit, depth + 1); c = c.Next; }
        } catch { }
    }

    static bool IsColliderType(string n) => n.Contains("Collider") || n.Contains("HitController") || n.Contains("physics.") || n.Contains("Lockon") || n.Contains("AimTarget") || n.Contains("Terrain");

    // Switch off scripts (app.*) and colliders on an object we spawned for show only. Renderers, motion
    // and transforms stay. Returns how many components were switched off.
    static int DisableLogic(via.GameObject root, bool scriptsToo) {
        int n = 0;
        ForEachDescendant(root, (go, d) => {
            try {
                foreach (var c in go.Components) {
                    if (c == null) continue;
                    var io = c as IObject; var td = io?.GetTypeDefinition(); if (td == null) continue;
                    string name = td.FullName ?? "";
                    bool off = IsColliderType(name) || (scriptsToo && name.StartsWith("app.") && td.IsDerivedFrom(via.Behavior.REFType));
                    if (!off) continue;
                    try {
                        bool on = (bool)io.Call("get_Enabled", new object[0]);
                        if (on) { io.Call("set_Enabled", new object[] { false }); n++; if (s_disabledTypes.Add(name)) API.LogInfo("[CoopNet] body extras: switched off " + name + " on " + go.Name); }
                    } catch { }
                }
            } catch { }
        });
        return n;
    }

    static void SweepGhost() {
        int n = DisableLogic(s_ghost, false);
        if (n > 0) s_extrasStatus = $"Switched off {n} colliders on P2's body (so it doesn't block your aim)";
    }

    // Attach the body's flashlight piece(s) like mine: same parent joint and local offset, light on.
    static void AttachGhostFlashlight() {
        try {
            var me = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (me == null || s_ghost == null) return;
            var mine = new Dictionary<string, via.GameObject>();
            ForEachDescendant(me, (go, d) => { try { string nm = go.Name ?? ""; if (nm.IndexOf("light", StringComparison.OrdinalIgnoreCase) >= 0 && !mine.ContainsKey(nm)) mine[nm] = go; } catch { } });
            int fixedN = 0;
            ForEachDescendant(s_ghost, (go, d) => {
                try {
                    string nm = go.Name ?? "";
                    if (nm.IndexOf("light", StringComparison.OrdinalIgnoreCase) < 0 || !mine.TryGetValue(nm, out var src)) return;
                    var st = src.Transform; var gt = go.Transform;
                    if (gt.ParentJoint != st.ParentJoint) gt.ParentJoint = st.ParentJoint;
                    var lp = st.LocalPosition; gt.LocalPosition = Vec(lp.x, lp.y, lp.z);
                    var sq = st.LocalRotation; var q = gt.LocalRotation; q.x = sq.x; q.y = sq.y; q.z = sq.z; q.w = sq.w; gt.LocalRotation = q;
                    // light components: copy on/off from mine
                    var srcLights = new Dictionary<string, bool>();
                    foreach (var c in src.Components) { var io = c as IObject; var n = io?.GetTypeDefinition()?.FullName ?? ""; if (n.Contains("Light")) try { srcLights[n] = (bool)io.Call("get_Enabled", new object[0]); } catch { } }
                    foreach (var c in go.Components) { var io = c as IObject; var n = io?.GetTypeDefinition()?.FullName ?? ""; if (srcLights.TryGetValue(n, out bool on)) try { io.Call("set_Enabled", new object[] { on }); } catch { } }
                    fixedN++;
                } catch { }
            });
            if (fixedN == 0) { EnsureGhostFlash(me); return; } // the body has no flashlight of its own: build one
            string st2 = $"Flashlight: {fixedN} piece(s) attached like yours ({mine.Count} on you)";
            if (st2 != s_flashStatus) { s_flashStatus = st2; API.LogInfo("[CoopNet] " + st2); }
        } catch (Exception e) { s_flashStatus = "Flashlight attach failed: " + e.Message; }
    }
    static string s_flashStatus = "";

    // ---- the body's own flashlight ----
    // P2's body (an ACTOR prefab) has no flashlight object at all (hierarchy.txt: CoopGhost has no
    // children), so there is nothing to move. Instead build one: a new object on the body's l_weapon
    // joint with a copy of my FlashLight's mesh, and copies of its light children (FakeGI point light,
    // IESLight, LightShaft). Only render components are copied, never the app.* scripts.
    static bool s_ghostFlashOn = true;
    static via.GameObject s_ghostFlash, s_ghostFlashOwner;
    static long s_nextFlashTry;
    static readonly List<(IObject dst, IObject src)> s_flashLights = new();

    static bool SkipProp(string p) =>
        p.Contains("GameObject") || p.Contains("Owner") || p.Contains("Transform") || p.Contains("Joint") ||
        p.Contains("Parent") || p.Contains("Folder") || p == "Enabled" || p.StartsWith("Shadow") || p.Contains("Cache");

    static int CopyProps(IObject src, IObject dst) {
        int n = 0;
        var seen = new HashSet<string>();
        for (var t = src.GetTypeDefinition(); t != null; t = t.ParentType) {
            string tn = t.FullName ?? "";
            if (tn == "via.Component" || tn == "System.Object" || tn == "via.Object") break;
            foreach (var m in t.GetMethods()) {
                try {
                    string name = m.Name;
                    if (m.IsStatic() || !name.StartsWith("set_") || m.GetNumParams() != 1) continue;
                    string prop = name.Substring(4);
                    if (SkipProp(prop) || !seen.Add(prop)) continue;
                    var v = src.Call("get_" + prop, new object[0]);
                    if (v == null) continue;
                    dst.Call(name, new object[] { v });
                    n++;
                } catch { }
            }
        }
        return n;
    }

    static bool IsRenderPart(string typeName) =>
        typeName.StartsWith("via.render.") && (typeName.Contains("Light") || typeName == "via.render.Mesh" || typeName == "via.render.LightShaft");

    static via.GameObject CloneRenderObject(via.GameObject src, string name, via.Transform parent) {
        var go = via.GameObject.create(name);
        if (go == null) return null;
        var t = go.Transform; var st = src.Transform;
        t.setParent(parent, false);
        var lp = st.LocalPosition; t.LocalPosition = Vec(lp.x, lp.y, lp.z);
        var sq = st.LocalRotation; var q = t.LocalRotation; q.x = sq.x; q.y = sq.y; q.z = sq.z; q.w = sq.w; t.LocalRotation = q;
        foreach (var c in src.Components) {
            var io = c as IObject; var td = io?.GetTypeDefinition(); if (td == null) continue;
            string tn = td.FullName ?? "";
            if (!IsRenderPart(tn)) continue;
            var nc = go.createComponent(td.GetRuntimeType().As<_System.Type>()) as IObject;
            if (nc == null) continue;
            int n = CopyProps(io, nc);
            if (tn.Contains("Light")) {
                try { nc.Call("set_ShadowEnable", new object[] { false }); } catch { } // one shadow-casting flashlight is enough
                s_flashLights.Add((nc, io));
            }
            API.LogInfo($"[CoopNet] flashlight copy: {name} {tn}, {n} settings copied");
        }
        return go;
    }

    static void DestroyGhostFlash() {
        if (s_ghostFlash != null) { try { via.GameObject.destroy(s_ghostFlash); } catch { } }
        s_ghostFlash = null; s_ghostFlashOwner = null; s_flashLights.Clear();
    }

    static void EnsureGhostFlash(via.GameObject me) {
        if (!s_ghostFlashOn || s_ghost == null) { if (s_ghostFlash != null) DestroyGhostFlash(); return; }
        if (s_ghostFlash != null && s_ghostFlashOwner != s_ghost) { s_ghostFlash = null; s_flashLights.Clear(); } // went with an old body
        if (s_ghostFlash == null) {
            long now = s_clock.ElapsedMilliseconds;
            if (now < s_nextFlashTry) return;
            s_nextFlashTry = now + 10000;
            via.GameObject mine = null;
            ForEachDescendant(me, (go, d) => { try { if (mine == null && go.Name == "FlashLight") mine = go; } catch { } });
            if (mine == null) { s_flashStatus = "No flashlight on you to copy"; return; }
            try {
                var root = CloneRenderObject(mine, "CoopGhostFlashLight", s_ghost.Transform);
                if (root == null) { s_flashStatus = "Couldn't create the body's flashlight"; return; }
                string joint = mine.Transform.ParentJoint;
                if (!string.IsNullOrEmpty(joint)) root.Transform.ParentJoint = joint;
                var c = mine.Transform.Child; int guard = 0;
                while (c != null && guard++ < 20) {
                    var cg = c.GameObject;
                    CloneRenderObject(cg, "CoopGhost" + cg.Name, root.Transform);
                    c = c.Next;
                }
                s_ghostFlash = root; s_ghostFlashOwner = s_ghost;
                s_flashStatus = $"Gave P2's body a flashlight on {joint} ({s_flashLights.Count} lights)";
                API.LogInfo("[CoopNet] " + s_flashStatus);
            } catch (Exception e) { s_flashStatus = "Body flashlight failed: " + e.Message; API.LogInfo("[CoopNet] " + s_flashStatus); }
        }
        // lights follow mine (on in the dark, off where I have it off) and go out in cutscenes
        foreach (var (dst, src) in s_flashLights) {
            try {
                bool on = !s_ghostHiddenForCutscene && (bool)src.Call("get_Enabled", new object[0]);
                if ((bool)dst.Call("get_Enabled", new object[0]) != on) dst.Call("set_Enabled", new object[] { on });
            } catch { }
        }
        try { bool show = !s_ghostHiddenForCutscene; if (s_ghostFlash != null && s_ghostFlash.DrawSelf != show) s_ghostFlash.DrawSelf = show; } catch { }
    }


    // One-time dump of my player's and the body's object trees, to see what hangs where.
    static void DumpHierarchies() {
        try {
            var sb = new System.Text.StringBuilder();
            void Dump(string title, via.GameObject root) {
                sb.AppendLine("== " + title);
                ForEachDescendant(root, (go, d) => {
                    string joint = ""; try { joint = go.Transform.ParentJoint; } catch { }
                    var types = new List<string>();
                    try { foreach (var c in go.Components) { var n = (c as IObject)?.GetTypeDefinition()?.FullName; if (n != null) types.Add(n); } } catch { }
                    sb.AppendLine(new string(' ', d * 2) + go.Name + (string.IsNullOrEmpty(joint) ? "" : $"  @{joint}") + "  [" + string.Join(", ", types) + "]");
                });
            }
            Dump("my player", API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);
            Dump("P2's body", s_ghost);
            try { Dump("my gun", API.GetManagedSingletonT<app.ropeway.EquipmentManager>()?.getMainWeapon()); } catch { }
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RE2Coop");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "hierarchy.txt"), sb.ToString());
            API.LogInfo("[CoopNet] wrote object trees to " + System.IO.Path.Combine(dir, "hierarchy.txt"));
        } catch (Exception e) { API.LogInfo("[CoopNet] hierarchy dump failed: " + e.Message); }
    }

    static void ReadLocalPlayer() {
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) { s_localHasPlayer = false; return; }
            var p = player.Transform.Position;
            s_localX = p.x; s_localY = p.y; s_localZ = p.z;
            var q = player.Transform.Rotation;
            s_localYaw = YawFromQuat(q.x, q.y, q.z, q.w);
            s_localHasPlayer = true;
            ReadLocalMotion(player);
            ReadLocalWeapon(player);
        } catch {
            s_localHasPlayer = false;
        }
    }

    [Callback(typeof(ImGuiDrawUI), CallbackType.Pre)]
    public static void OnDrawUI() {
        if (!ImGui.CollapsingHeader("Co-op Net")) return;

        if (s_role == Role.None) {
            ImGui.InputText("Host IP", ref s_hostIp, (nuint)64);
            ImGui.InputInt("Port", ref s_port);
            if (ImGui.Button("Host")) StartHost();
            ImGui.SameLine();
            if (ImGui.Button("Join")) StartGuest();
        } else {
            ImGui.Text($"Role: {s_role}   Port: {s_port}");
            if (ImGui.Button("Disconnect")) Stop();
        }

        ImGui.Separator();
        ImGui.Text("Status: " + s_status);
        ImGui.Text(s_pingMs >= 0 ? $"Ping: {s_pingMs:F0} ms" : "Ping: -");
        ImGui.Text($"Packets in/out: {s_packetsIn} / {s_packetsOut}");
        ImGui.Text(s_localHasPlayer ? $"Me:   ({s_localX:F2}, {s_localY:F2}, {s_localZ:F2})" : "Me:   no player");
        ImGui.Text(s_remoteHasPlayer ? $"Them: ({s_remoteX:F2}, {s_remoteY:F2}, {s_remoteZ:F2})" : "Them: no player");
        if (s_localHasPlayer && s_remoteHasPlayer) {
            float dx = s_remoteX - s_localX, dy = s_remoteY - s_localY, dz = s_remoteZ - s_localZ;
            ImGui.Text($"Distance: {MathF.Sqrt(dx * dx + dy * dy + dz * dz):F1} m");
        }
        ImGui.Separator();
        DrawCharacterUI();
        DrawWorldUI();
        DrawFlagUI();
        DrawEnemyUI();
        DrawCutsceneUI();
        DrawDoorUI();
        DrawWorldShareUI();
        DrawBodyExtrasUI();
        DrawDownedUI();
        DrawTestToolsUI();
        DrawItemsUI();
        ImGui.Separator();
        ImGui.Checkbox("Show P2 marker", ref s_showMarker);
        ImGui.Checkbox("Marker: other matrix order (try if it's in the wrong place)", ref s_columnMajor);
        ImGui.Text(s_markerOnScreen ? "Marker: on screen" : "Marker: off screen / behind you");

        ImGui.Separator();
        ImGui.Text($"Body test (step 4b)   build: protocol v{ProtocolVersion}");
        ImGui.Text(s_remoteAppearanceType >= 0
            ? $"Partner says they look like: {CharName(s_remoteAppearanceType)} (costume {s_remoteAppearanceCostume})"
            : "Partner hasn't sent their look yet (old FakePeer or old build?), so Dress body copies yours");
        if (ImGui.Button("Scan survivor prefabs")) s_scanRequested = true;
        ImGui.SameLine();
        if (ImGui.Button("Spawn partner body")) s_partnerBodyRequested = true;
        ImGui.SameLine(); ImGui.Checkbox("Add it automatically", ref s_autoPartnerBody);
        ImGui.SameLine();
        if (ImGui.Button("Borrow my animation banks")) s_borrowBanksRequested = true;
        ImGui.TextWrapped("Spawn partner body uses the campaign lead's skeleton (ACTOR PL0000 in Leon's campaign) dressed as the partner, "
                        + "because the partner really plays on that skeleton, so all its animations exist. A Claire skeleton lacks Leon's banks and T-poses.");
        ImGui.SameLine();
        if (ImGui.Button("Remove body")) s_despawnRequested = true;
        ImGui.SameLine();
        if (ImGui.Button("Force visible")) s_forceVisibleRequested = true;
        ImGui.SameLine();
        if (ImGui.Button("Dress body")) s_dressFrames = 120;
        ImGui.Checkbox("Copy animation", ref s_syncAnim);
        if (s_ghost != null && s_animStatus.Length > 0) ImGui.Text(s_animStatus);
        if (s_localLayerCount > 0) {
            var l0 = s_localLayers[0];
            ImGui.Text($"My layer 0: bank {l0.Bank} motion {l0.Motion} frame {l0.Frame:F0}");
        }
        if (ImGui.Button("Find stray survivors")) s_strayScanRequested = true;
        for (int i = 0; i < s_strayLabels.Count; i++) {
            if (ImGui.Button($"Remove##stray{i}")) s_strayRemoveRequest = i;
            ImGui.SameLine();
            ImGui.Text(s_strayLabels[i]);
        }
        if (s_ghostBehaviorNames.Count > 0 && ImGui.TreeNode("Body components (untick to switch off)")) {
            for (int i = 0; i < s_ghostBehaviorNames.Count; i++) {
                bool on = s_ghostBehaviorOn[i];
                if (ImGui.Checkbox($"{s_ghostBehaviorNames[i]}##bc{i}", ref on)) s_toggleRequest = i;
            }
            ImGui.TreePop();
        }
        ImGui.Text(s_ghostStatus);
        if (s_ghostInfo.Length > 0) ImGui.TextWrapped(s_ghostInfo);
        for (int i = 0; i < s_prefabLabels.Count; i++) {
            if (s_prefabReady[i]) { if (ImGui.Button($"Spawn##{i}")) s_spawnRequest = i; }
            else if (ImGui.Button($"Load##{i}")) s_loadRequest = i;
            ImGui.SameLine();
            ImGui.Text(s_prefabLabels[i]);
        }
    }

    // ---------------- connection ----------------

    static void StartHost() {
        try {
            s_udp = new UdpClient(new IPEndPoint(IPAddress.Any, s_port));
            s_role = Role.Host;
            s_status = $"Hosting on UDP {s_port}, waiting for guest";
            StartReceive();
            API.LogInfo("[CoopNet] " + s_status);
        } catch (Exception e) {
            Fail("Host failed: " + e.Message);
        }
    }

    static void StartGuest() {
        try {
            if (!IPAddress.TryParse(s_hostIp.Trim(), out var ip)) { s_status = "Bad IP address"; return; }
            s_udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)); // any free local port
            lock (s_lock) s_peer = new IPEndPoint(ip, s_port);
            s_role = Role.Guest;
            s_playAsPartner = true;
            s_status = $"Joining {ip}:{s_port}...";
            StartReceive();
            SendHello(s_peer);
            API.LogInfo("[CoopNet] " + s_status);
        } catch (Exception e) {
            Fail("Join failed: " + e.Message);
        }
    }

    static void Stop() {
        IPEndPoint peer;
        lock (s_lock) peer = s_peer;
        if (s_udp != null && peer != null) Send(peer, w => w.Write(MsgBye));
        s_running = false;
        try { s_udp?.Close(); } catch { }
        try { s_recvThread?.Join(500); } catch { }
        s_udp = null;
        s_recvThread = null;
        lock (s_lock) s_peer = null;
        s_role = Role.None;
        s_boxKeysRequested = true; // I'm going solo: the partner's key items go to my item box
        s_lastHeardMs = -1;
        s_pingMs = -1;
        s_remoteHasPlayer = false;
        ResetEvents();
        s_status = "Not connected";
    }

    static void Fail(string msg) {
        Stop();
        s_status = msg;
        API.LogError("[CoopNet] " + msg);
    }

    // ---------------- sending (game thread) ----------------

    static void SendHello(IPEndPoint to) => Send(to, w => { w.Write(MsgHello); w.Write(ProtocolVersion); });

    static void SendPing(IPEndPoint to) => Send(to, w => { w.Write(MsgPing); w.Write(++s_pingSeq); w.Write(s_clock.ElapsedTicks); });

    static void SendState(IPEndPoint to) => Send(to, w => {
        w.Write(MsgState);
        w.Write(++s_sendSeq);
        w.Write(s_localHasPlayer);
        if (s_out) { w.Write(s_outX); w.Write(s_outY); w.Write(s_outZ); w.Write(s_outYaw); } // P2 sees my body where I fell
        else { w.Write(s_localX); w.Write(s_localY); w.Write(s_localZ); w.Write(s_localYaw); }
        int n = s_localLayerCount;
        w.Write((byte)n);
        for (int i = 0; i < n; i++) {
            var l = s_localLayers[i];
            w.Write(l.Bank); w.Write(l.Motion); w.Write(l.Frame); w.Write(l.Speed);
        }
        w.Write(s_localMainBullet);
        w.Write(s_appearanceType); w.Write(s_appearanceCostume);
        w.Write(s_localWeaponType);
    });

    static void Send(IPEndPoint to, Action<BinaryWriter> build) {
        var udp = s_udp;
        if (udp == null || to == null) return;
        try {
            using var ms = new MemoryStream(64);
            using (var w = new BinaryWriter(ms)) build(w);
            var buf = ms.ToArray();
            udp.Send(buf, buf.Length, to);
            Interlocked.Increment(ref s_packetsOut);
        } catch (SocketException) {
            // peer not reachable yet; the next send will try again
        } catch (ObjectDisposedException) { }
    }

    // ---------------- receiving (background thread: no game API calls here) ----------------

    static void StartReceive() {
        s_running = true;
        s_recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "CoopNet recv" };
        s_recvThread.Start();
    }

    static void ReceiveLoop() {
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (s_running) {
            byte[] data;
            try {
                data = s_udp.Receive(ref any);
            } catch (SocketException) {
                continue; // e.g. ICMP "port unreachable" while the host isn't up yet
            } catch {
                break;    // socket closed
            }
            try {
                Handle(data, any);
            } catch {
                // ignore malformed packets
            }
        }
    }

    static void Handle(byte[] data, IPEndPoint from) {
        Interlocked.Increment(ref s_packetsIn);
        using var r = new BinaryReader(new MemoryStream(data));
        byte type = r.ReadByte();

        // The host only listens to one guest: the first that says hello.
        if (s_role == Role.Host) {
            lock (s_lock) {
                if (s_peer == null) {
                    if (type != MsgHello) return;
                    s_peer = new IPEndPoint(from.Address, from.Port);
                } else if (!s_peer.Equals(from)) {
                    return;
                }
            }
        }

        s_lastHeardMs = s_clock.ElapsedMilliseconds;

        switch (type) {
            case MsgHello: {
                int version = r.ReadInt32();
                if (version != ProtocolVersion) {
                    s_status = $"Version mismatch (mine {ProtocolVersion}, theirs {version})";
                    return;
                }
                s_peerBack = true;
                if (s_role == Role.Host) {
                    s_status = $"Guest connected from {from}";
                    SendHello(from); // answer so the guest knows we're here
                } else {
                    s_status = $"Connected to host {from}";
                }
                break;
            }
            case MsgPing: {
                uint seq = r.ReadUInt32();
                long ticks = r.ReadInt64();
                Send(from, w => { w.Write(MsgPong); w.Write(seq); w.Write(ticks); });
                break;
            }
            case MsgPong: {
                r.ReadUInt32();
                long sentTicks = r.ReadInt64();
                s_pingMs = (s_clock.ElapsedTicks - sentTicks) * 1000.0 / Stopwatch.Frequency;
                break;
            }
            case MsgEnemies: ReadEnemyPacket(r); break;
            case MsgState: {
                uint seq = r.ReadUInt32();
                if (seq <= s_remoteSeq && s_remoteSeq - seq < 1000) return; // old or duplicate
                s_remoteSeq = seq;
                s_remoteHasPlayer = r.ReadBoolean();
                s_remoteX = r.ReadSingle(); s_remoteY = r.ReadSingle(); s_remoteZ = r.ReadSingle();
                s_remoteYaw = r.ReadSingle();
                int layerCount = Math.Min((int)r.ReadByte(), MaxLayers);
                lock (s_animLock) {
                    for (int i = 0; i < layerCount; i++)
                        s_remoteLayers[i] = new LayerState {
                            Bank = r.ReadUInt32(), Motion = r.ReadUInt32(), Frame = r.ReadSingle(), Speed = r.ReadSingle()
                        };
                    s_remoteLayerCount = layerCount;
                }
                s_remoteMainBullet = r.ReadInt32();
                s_remoteAppearanceType = r.ReadInt32(); s_remoteAppearanceCostume = r.ReadInt32();
                s_remoteWeaponType = r.BaseStream.Length - r.BaseStream.Position >= 4 ? r.ReadInt32() : 0;
                break;
            }
            case MsgReliable: HandleReliable(r, from); break;
            case MsgAck: HandleAck(r); break;
            case MsgBye: {
                s_peerGone = true;
                s_status = "Peer disconnected";
                s_remoteHasPlayer = false;
                if (s_role == Role.Host) lock (s_lock) s_peer = null; // free the slot for a rejoin
                break;
            }
        }
    }

    // =====================================================================================
    // Step 5: items between players (reliable events, trading, ammo hotkeys, weapon finds)
    // =====================================================================================
    //
    // Reliable channel: MsgReliable carries an id + event; the receiver always answers MsgAck and
    // ignores ids it has already seen. The sender resends every 250 ms, up to 20 times, then gives
    // up and runs the event's fail action (for gifts: put the item back in my inventory).
    //
    // Ownership rule for gifts: the giver removes the item first, then sends it. If the receiver
    // can't take it (full inventory) it sends it back as GiftRefused, so items are never duplicated
    // or lost.

    const byte MsgReliable = 6, MsgAck = 7, MsgEnemies = 8;
    const byte EvNotice = 1, EvItemGift = 2, EvGiftRefused = 3, EvAmmoRequest = 4, EvWeaponFound = 5, EvPickupTaken = 6, EvKeysBoxed = 7, EvFlag = 8, EvCutscene = 9, EvDowned = 10, EvRevive = 11, EvSave = 12, EvDoor = 13, EvSummon = 14, EvWorld = 15;
    const byte GiftItem = 0, GiftWeapon = 1;

    class PendingEvent { public uint Id; public byte[] Data; public long LastSend; public int Tries; public Action OnFail; }
    static readonly Dictionary<uint, PendingEvent> s_pendingEvents = new();
    static readonly object s_relLock = new();
    static uint s_nextEventId = 1;
    static readonly HashSet<uint> s_seenEvents = new();
    static readonly Queue<uint> s_seenOrder = new();
    static readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> s_inbox = new();
    static readonly System.Collections.Concurrent.ConcurrentQueue<Action> s_failed = new();

    static void SendEvent(byte ev, Action<BinaryWriter> body, Action onFail = null) {
        IPEndPoint peer;
        lock (s_lock) peer = s_peer;
        if (peer == null || s_udp == null) { onFail?.Invoke(); Toast("Not connected"); return; }
        uint id;
        byte[] data;
        lock (s_relLock) {
            id = s_nextEventId++;
            using var ms = new MemoryStream(64);
            using (var w = new BinaryWriter(ms)) { w.Write(MsgReliable); w.Write(id); w.Write(ev); body?.Invoke(w); }
            data = ms.ToArray();
            s_pendingEvents[id] = new PendingEvent { Id = id, Data = data, LastSend = s_clock.ElapsedMilliseconds, OnFail = onFail };
        }
        SendRaw(peer, data);
    }

    static void SendRaw(IPEndPoint to, byte[] buf) {
        try { s_udp?.Send(buf, buf.Length, to); Interlocked.Increment(ref s_packetsOut); } catch { }
    }

    // Game thread, every frame.
    static void PumpEvents(long now) {
        IPEndPoint peer;
        lock (s_lock) peer = s_peer;
        if (peer != null) {
            List<PendingEvent> giveUp = null;
            lock (s_relLock) {
                foreach (var p in s_pendingEvents.Values) {
                    if (now - p.LastSend < 250) continue;
                    if (++p.Tries > 20) { (giveUp ??= new()).Add(p); continue; }
                    p.LastSend = now;
                    SendRaw(peer, p.Data);
                }
                if (giveUp != null) foreach (var p in giveUp) s_pendingEvents.Remove(p.Id);
            }
            if (giveUp != null) foreach (var p in giveUp) { p.OnFail?.Invoke(); }
        }
        while (s_failed.TryDequeue(out var f)) f();
        while (s_inbox.TryDequeue(out var msg)) {
            try { HandleEvent(msg); } catch (Exception e) { API.LogError("[CoopNet] event failed: " + e.Message); }
        }
    }

    // Receive thread: ack, drop duplicates, queue for the game thread.
    static void HandleReliable(BinaryReader r, IPEndPoint from) {
        uint id = r.ReadUInt32();
        Send(from, w => { w.Write(MsgAck); w.Write(id); });
        lock (s_relLock) {
            if (!s_seenEvents.Add(id)) return;
            s_seenOrder.Enqueue(id);
            while (s_seenOrder.Count > 512) s_seenEvents.Remove(s_seenOrder.Dequeue());
        }
        var rest = r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position));
        s_inbox.Enqueue(rest);
    }

    static void HandleAck(BinaryReader r) {
        uint id = r.ReadUInt32();
        lock (s_relLock) s_pendingEvents.Remove(id);
    }

    static void ResetEvents() {
        lock (s_relLock) { s_pendingEvents.Clear(); s_seenEvents.Clear(); s_seenOrder.Clear(); }
        while (s_inbox.TryDequeue(out var _drop)) { }
    }

    // ---------------- toasts ----------------
    static readonly List<(string text, long until)> s_toasts = new();
    static readonly object s_toastLock = new();
    static bool s_showToasts = true; // messages still go to the log when this is off
    static void Toast(string text) {
        lock (s_toastLock) { s_toasts.Add((text, s_clock.ElapsedMilliseconds + 5000)); if (s_toasts.Count > 6) s_toasts.RemoveAt(0); }
        API.LogInfo("[CoopNet] " + text);
    }

    [Callback(typeof(ImGuiRender), CallbackType.Pre)]
    public static void OnDrawToasts() {
        List<string> lines = new();
        long now = s_clock.ElapsedMilliseconds;
        lock (s_toastLock) { s_toasts.RemoveAll(t => t.until < now); foreach (var t in s_toasts) lines.Add(t.text); }
        DrawDownedOverlay(lines);
        if (s_cutscenePrompt) lines.Add($"P2 is in a cutscene ({s_partnerCutsceneName}).  F7: join them   F8: stay here");
        else { var offer = GiftOfferLine(); if (offer != null) lines.Add(offer); }
        if (lines.Count == 0 || !s_showToasts) return;
        // Only calls already proven safe by the P2 marker: the first toast build used
        // GetForegroundDrawList + CalcTextSize and crashed the game the moment it drew.
        var dl = ImGui.GetBackgroundDrawList();
        var size = ImGui.GetIO().DisplaySize;
        float y = size.Y * 0.12f;
        uint bg = ImGui.GetColorU32(new System.Numerics.Vector4(0f, 0f, 0f, 0.6f));
        uint fg = ImGui.GetColorU32(new System.Numerics.Vector4(0.6f, 1f, 1f, 1f));
        foreach (var line in lines) {
            float w = line.Length * 7.5f, h = 16f; // rough size for the default font
            float x = (size.X - w) * 0.5f;
            dl.AddRectFilled(new System.Numerics.Vector2(x - 8, y - 4), new System.Numerics.Vector2(x + w + 8, y + h + 4), bg);
            dl.AddText(new System.Numerics.Vector2(x, y), fg, line);
            y += h + 12;
        }
    }

    // ---------------- inventory access ----------------
    static _System.Type s_inventoryType;
    static app.ropeway.survivor.Inventory GetInventory() {
        var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
        if (player == null) return null;
        s_inventoryType ??= app.ropeway.survivor.Inventory.REFType.GetRuntimeType().As<_System.Type>();
        var c = player.getComponent(s_inventoryType);
        return c == null ? null : (c as IObject).As<app.ropeway.survivor.Inventory>();
    }

    static int CountItem(app.ropeway.survivor.Inventory inv, int itemId) =>
        inv.getNumber((app.ropeway.gamemastering.Item.ID)itemId);

    // Adds stackable items; returns how many actually fit.
    static int AddItem(int itemId, int number) {
        var inv = GetInventory();
        if (inv == null || number <= 0) return 0;
        var id = (app.ropeway.gamemastering.Item.ID)itemId;
        int before = inv.getNumber(id);
        try { if (before > 0) inv.addSlotNumber(id, number); } catch { }
        int added = inv.getNumber(id) - before;
        try {
            while (added < number) {
                var empty = inv.getSlotEmpty();
                if (empty == null) break;
                int mid = inv.getNumber(id);
                inv.setSlot(empty.Index, id, number - added, null, null);
                int now = inv.getNumber(id);
                if (now <= mid) break; // the game refused
                added += now - mid;
            }
        } catch (Exception e) {
            API.LogError("[CoopNet] AddItem: " + e.Message); // whatever didn't fit is sent back by the caller
        }
        return Math.Max(0, inv.getNumber(id) - before);
    }

    static bool AddWeapon(int weaponType, int bulletId, int rounds) {
        var inv = GetInventory();
        if (inv == null) return false;
        try {
            var empty = inv.getSlotEmpty();
            if (empty == null) return false;
            return inv.setSlot(empty.Index, (app.ropeway.EquipmentDefine.WeaponType)weaponType,
                               (app.ropeway.EquipmentDefine.WeaponParts)0, (app.ropeway.gamemastering.Item.ID)bulletId, rounds, null);
        } catch (Exception e) {
            API.LogError("[CoopNet] AddWeapon: " + e.Message);
            return false;
        }
    }

    // Walks the real slots (getSlots/getNumber by weapon type said "yes" for guns the player didn't have).
    static bool HasWeapon(app.ropeway.survivor.Inventory inv, int weaponType) {
        var slots = inv.Slots;
        for (int i = 0; i < slots.Count; i++) {
            var s = slots[i];
            if (s != null && !s.IsBlank && s.IsWeapon && (int)s.WeaponType == weaponType) return true;
        }
        return false;
    }

    // First ammo item a weapon takes, from the game's own weapon table.
    static int BulletItemForWeapon(int weaponType) {
        try {
            var em = API.GetManagedSingletonT<app.ropeway.EquipmentManager>();
            var list = em?.getMainWeaponBulletList((app.ropeway.EquipmentDefine.WeaponType)weaponType, (app.ropeway.EquipmentDefine.WeaponParts)0);
            if (list == null || list.Count == 0) return 0;
            return (int)app.ropeway.EquipmentDefine.getItemID(list[0]);
        } catch { return 0; }
    }

    static string WeaponName(int weaponType) => ((app.ropeway.EquipmentDefine.WeaponType)weaponType).ToString();

    // What I have equipped, for the state packet, so the partner's F6 knows which ammo to send me.
    static int s_localMainBullet, s_remoteMainBullet;
    static void ReadLocalEquip() {
        try {
            var slot = GetInventory()?.MainSlot;
            s_localMainBullet = slot != null && slot.IsWeapon ? (int)slot.BulletID : 0;
        } catch { s_localMainBullet = 0; }
    }

    // ---------------- gifts ----------------
    // Give from one of my slots. Items: 'count' of the stack. Weapons: the whole weapon with its loaded rounds.
    static volatile int s_giveSlotRequest = -1, s_giveCount;
    // Hand-over range: giving items or ammo only works when the players are close (0 = no limit).
    // Key items still get the disconnect safety net in World items, whatever the range.
    static float s_giveRange = 3f;
    static float PartnerDistance() {
        if (!s_localHasPlayer || !s_remoteHasPlayer) return float.MaxValue;
        float dx = s_remoteX - s_localX, dy = s_remoteY - s_localY, dz = s_remoteZ - s_localZ;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    static bool InGiveRange(out float d) { d = PartnerDistance(); return s_giveRange <= 0f || d <= s_giveRange; }
    static string TooFar(float d) => d == float.MaxValue ? "P2 isn't nearby" : $"P2 is too far away ({d:F1} m, hand-over range {s_giveRange:F0} m)";

    static void GiveFromSlot(int index, int count) {
        if (!InGiveRange(out var dist)) { Toast(TooFar(dist)); return; }
        var inv = GetInventory();
        if (inv == null) return;
        var slot = inv.getSlot(index);
        if (slot == null || slot.IsBlank) return;
        string name = SlotName(slot);
        if (slot.IsWeapon) {
            int wt = (int)slot.WeaponType, bullet = (int)slot.BulletID, rounds = slot.Number;
            if (!inv.removeSlot(index)) { Toast("Couldn't take " + name + " out of your inventory"); return; }
            SendEvent(EvItemGift, w => { w.Write(GiftWeapon); w.Write(wt); w.Write(rounds); w.Write(bullet); w.Write(name); },
                      () => s_failed.Enqueue(() => { AddWeapon(wt, bullet, rounds); Toast($"{name} couldn't be sent, kept it"); }));
            Toast($"Sent {name} to P2");
        } else {
            int id = (int)slot.ItemID;
            count = Math.Clamp(count, 1, slot.Number);
            int before = CountItem(inv, id);
            inv.reduceSlot(index, count);
            int after = CountItem(inv, id);
            API.LogInfo($"[CoopNet] give {name}: had {before}, asked to send {count}, now {after}");
            if (before - after <= 0) { Toast($"Couldn't take {name} out of your inventory, nothing sent"); return; }
            count = Math.Min(count, before - after);
            SendEvent(EvItemGift, w => { w.Write(GiftItem); w.Write(id); w.Write(count); w.Write(0); w.Write(name); },
                      () => s_failed.Enqueue(() => { AddItem(id, count); Toast($"{name} x{count} couldn't be sent, kept it"); }));
            Toast($"Sent {name} x{count} to P2");
            if (id >= FirstKeyItemId) NotePartnerKey(id, count);
        }
    }

    static string SlotName(app.ropeway.inventory.Slot slot) {
        try {
            var n = slot.IsWeapon ? slot.WeaponName : slot.ItemName;
            if (!string.IsNullOrEmpty(n)) return n;
        } catch { }
        return slot.IsWeapon ? slot.WeaponType.ToString() : slot.ItemID.ToString();
    }

    // ---------------- ammo hotkeys ----------------
    // F5: ask the partner for ammo for my equipped weapon. F6: send the partner ammo for theirs.
    const int AmmoAskAmount = 15;
    static bool s_autoShareAmmo = true;   // answer F5 requests automatically
    static long s_lastAmmoAsk;
    static void RequestAmmo() {
        long nowA = s_clock.ElapsedMilliseconds;
        if (nowA - s_lastAmmoAsk < 1500) return; // a held key or button repeats; one ask is enough
        s_lastAmmoAsk = nowA;
        if (s_localMainBullet == 0) { Toast("Equip a gun first"); return; }
        if (!InGiveRange(out var dist)) { Toast(TooFar(dist)); return; }
        int bullet = s_localMainBullet;
        SendEvent(EvAmmoRequest, w => { w.Write(bullet); w.Write(AmmoAskAmount); });
        Toast("Asked P2 for ammo");
    }

    static void GiveAmmoToPartner(int bullet, int want, bool fromRequest) {
        var inv = GetInventory();
        if (inv == null) return;
        if (bullet == 0) { Toast("P2 has no gun equipped"); return; }
        if (!InGiveRange(out var dist)) {
            if (fromRequest) { float dd = dist; SendEvent(EvNotice, w => w.Write("Too far away to hand over ammo" + (dd == float.MaxValue ? "" : $" ({dd:F1} m)"))); }
            Toast(TooFar(dist));
            return;
        }
        int have = CountItem(inv, bullet);
        int give = Math.Min(want, Math.Max(have / 2, Math.Min(have, 1))); // up to half, at least 1 if I have any
        string name = ((app.ropeway.gamemastering.Item.ID)bullet).ToString();
        if (give <= 0) {
            if (fromRequest) SendEvent(EvNotice, w => w.Write("P2 has no ammo for that gun"));
            Toast("You have no ammo for P2's gun");
            return;
        }
        inv.reduceSlot((app.ropeway.gamemastering.Item.ID)bullet, give);
        // only send what actually left my inventory
        int after = CountItem(inv, bullet), taken = have - after;
        API.LogInfo($"[CoopNet] ammo {name}: had {have}, asked to send {give}, now {after}");
        if (taken <= 0) { Toast("Couldn't take the ammo out of your inventory, nothing sent"); return; }
        give = Math.Min(give, taken);
        SendEvent(EvItemGift, w => { w.Write(GiftItem); w.Write(bullet); w.Write(give); w.Write(0); w.Write("ammo"); },
                  () => s_failed.Enqueue(() => { AddItem(bullet, give); Toast("Ammo couldn't be sent, kept it"); }));
        Toast($"Sent {give} ammo to P2 ({after} left)");
    }

    // ---------------- weapon finds ----------------
    // When a weapon appears in my inventory for the first time this session, tell the partner.
    // They get a different gun that uses the same ammo if one exists, otherwise the same gun.
    enum WeaponRewardMode { Alternate, Same, Off, Counterpart }
    static WeaponRewardMode s_weaponReward = WeaponRewardMode.Counterpart;
    static readonly HashSet<int> s_weaponsSeen = new();
    static readonly HashSet<int> s_weaponsFromPartner = new();
    static bool s_weaponsPrimed;
    static long s_lastWeaponScan;

    static void ScanForNewWeapons(long now) {
        if (now - s_lastWeaponScan < 1000) return;
        s_lastWeaponScan = now;
        var inv = GetInventory();
        if (inv == null) { s_weaponsPrimed = false; return; }
        var current = new List<int>();
        var slots = inv.Slots;
        for (int i = 0; i < slots.Count; i++) {
            var s = slots[i];
            if (s != null && !s.IsBlank && s.IsWeapon) current.Add((int)s.WeaponType);
        }
        var fresh = current.FindAll(w => !s_weaponsSeen.Contains(w));
        foreach (var w in current) s_weaponsSeen.Add(w);
        if (!s_weaponsPrimed) { s_weaponsPrimed = true; return; }       // first look after a load: just remember
        if (fresh.Count != 1) return;                                     // several at once = a load, not a pickup
        int found = fresh[0];
        if (s_weaponsFromPartner.Remove(found)) return;                   // it was a gift, not a find
        if (ConvertFoundGun(inv, found)) found = Counterpart(found);       // partner character: swap for my version
        if (s_role == Role.None || s_weaponReward == WeaponRewardMode.Off) return;
        SendEvent(EvWeaponFound, w => { w.Write(found); w.Write(WeaponName(found)); });
        Toast($"You found {WeaponName(found)}; P2 gets a gun too");
    }

    static int PickRewardWeapon(int found, app.ropeway.survivor.Inventory inv) {
        if (s_weaponReward == WeaponRewardMode.Same) return found;
        if (s_weaponReward == WeaponRewardMode.Counterpart) {
            // The partner found their lead's gun; I get my character's version of it.
            if (IsCharactersGun(found, MyCharacter())) return found; // they found one of mine (e.g. after a swap)
            int c = Counterpart(found);
            return c >= 0 ? c : found;
        }
        int ammo = BulletItemForWeapon(found);
        if (ammo != 0) {
            // Same ammo, different gun, one I don't already have. Main story guns only (WP0000..WP4600).
            for (int wt = 1; wt <= 49; wt++) {
                if (wt == found || HasWeapon(inv, wt)) continue;
                if (!app.ropeway.EquipmentDefine.isMainWeapon((app.ropeway.EquipmentDefine.WeaponType)wt)) continue;
                if (BulletItemForWeapon(wt) == ammo) return wt;
            }
        }
        return found;
    }

    // ---------------- incoming events (game thread) ----------------
    static void HandleEvent(byte[] msg) {
        using var r = new BinaryReader(new MemoryStream(msg));
        byte ev = r.ReadByte();
        switch (ev) {
            case EvNotice:
                Toast(r.ReadString());
                break;
            case EvWorld: {
                byte kind = r.ReadByte(); string name = r.ReadString();
                float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
                int a = r.ReadInt32(), b = r.ReadInt32();
                lock (s_worldIn) s_worldIn.Add((kind, name, x, y, z, a, b));
                break;
            }
            case EvSummon: {
                float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
                if (!s_out && !s_downed) { RequestTeleport(x, y, z); Toast("P2 brought you to them"); }
                break;
            }
            case EvDoor: {
                byte kind = r.ReadByte(); string name = r.ReadString();
                float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
                bool en = r.ReadBoolean(); int side = r.ReadInt32(); bool full = r.ReadBoolean();
                PartnerDoor(kind, name, x, y, z, en, side, full);
                break;
            }
            case EvSave: {
                byte what = r.ReadByte();
                if (what == 0 && s_role == Role.Guest) s_syncSaveRequested = true;
                else if (what == 1) Toast("P2 wants to save: use a typewriter to save for both of you");
                break;
            }
            case EvDowned: {
                byte state = r.ReadByte(); // 0 up again, 1 downed, 2 bled out
                PartnerDownedChanged(state);
                break;
            }
            case EvRevive: {
                float rx = r.ReadSingle(), ry = r.ReadSingle(), rz = r.ReadSingle();
                RevivedByPartner(rx, ry, rz);
                break;
            }
            case EvPickupTaken: {
                uint key = r.ReadUInt32(); int item = r.ReadInt32(); int wt = r.ReadInt32();
                PartnerTookPickup(key, item, wt);
                break;
            }
            case EvCutscene: {
                bool start = r.ReadBoolean(); int id = r.ReadInt32(); string name = r.ReadString();
                float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
                PartnerCutscene(start, id, name, x, y, z);
                break;
            }
            case EvFlag: {
                var g = new Guid(r.ReadBytes(16)); bool v = r.ReadBoolean();
                ApplyRemoteFlag(g, v);
                break;
            }
            case EvKeysBoxed: {
                int n = r.ReadInt32(); var list = new Dictionary<int, int>();
                for (int i = 0; i < n; i++) { int id = r.ReadInt32(); list[id] = r.ReadInt32(); }
                TakeBackMyKeys(list);
                break;
            }
            case EvItemGift: {
                byte kind = r.ReadByte(); int id = r.ReadInt32(); int number = r.ReadInt32(); int bullet = r.ReadInt32(); string name = r.ReadString();
                if (s_askBeforeAccept) {
                    s_giftOffers.Add((kind, id, number, bullet, name, s_clock.ElapsedMilliseconds + 30000));
                    API.LogInfo($"[CoopNet] P2 offers {name} x{number}, waiting for F7/F8");
                } else AcceptGift(kind, id, number, bullet, name);
                break;
            }
            case EvGiftRefused: {
                byte kind = r.ReadByte(); int id = r.ReadInt32(); int number = r.ReadInt32(); int bullet = r.ReadInt32(); string name = r.ReadString();
                if (kind == GiftWeapon) AddWeapon(id, bullet, number); else AddItem(id, number);
                Toast($"P2 had no room, {name} came back");
                break;
            }
            case EvAmmoRequest: {
                int bullet = r.ReadInt32(); int want = r.ReadInt32();
                if (s_autoShareAmmo) GiveAmmoToPartner(bullet, want, true);
                else { SendEvent(EvNotice, w => w.Write("P2 has auto-share off")); Toast("P2 asked for ammo (press F6 to send)"); }
                break;
            }
            case EvWeaponFound: {
                int found = r.ReadInt32(); string name = r.ReadString();
                var inv = GetInventory();
                if (inv == null) break;
                int reward = PickRewardWeapon(found, inv);
                if (HasWeapon(inv, reward)) { Toast($"P2 found {name} (you already have your {WeaponName(reward)})"); break; }
                int bullet = BulletItemForWeapon(reward);
                s_weaponsFromPartner.Add(reward);
                if (AddWeapon(reward, bullet, 0)) Toast($"P2 found {name}, you got {WeaponName(reward)}");
                else { s_weaponsFromPartner.Remove(reward); Toast($"P2 found {name}, but your inventory is full"); }
                break;
            }
        }
    }

    // Gifts land straight in your inventory unless "Ask before taking gifts" is on: then each one waits
    // for F7 (take) or F8 (send back). A cutscene prompt, if showing, gets those keys first.
    // An offer nobody answers within 30 s is taken, so items never vanish.
    static bool s_askBeforeAccept;
    static volatile int s_giftAnswer;
    static readonly List<(byte kind, int id, int number, int bullet, string name, long until)> s_giftOffers = new();
    static string GiftOfferLine() => s_giftOffers.Count == 0 ? null
        : $"P2 offers {s_giftOffers[0].name}{(s_giftOffers[0].kind == GiftWeapon ? "" : $" x{s_giftOffers[0].number}")}.  F7: take   F8: send back" + (s_giftOffers.Count > 1 ? $"   (+{s_giftOffers.Count - 1} more)" : "");
    static void AnswerGift(bool take) {
        if (s_giftOffers.Count == 0) return;
        var g = s_giftOffers[0]; s_giftOffers.RemoveAt(0);
        if (take) AcceptGift(g.kind, g.id, g.number, g.bullet, g.name);
        else {
            SendEvent(EvGiftRefused, w => { w.Write(g.kind); w.Write(g.id); w.Write(g.number); w.Write(g.bullet); w.Write(g.name); });
            Toast($"Sent {g.name} back to P2");
        }
    }
    static void ExpireGiftOffers(long now) {
        while (s_giftOffers.Count > 0 && now > s_giftOffers[0].until) { Toast("No answer, taking it"); AnswerGift(true); }
    }

    static void AcceptGift(byte kind, int id, int number, int bullet, string name) {
        if (kind == GiftWeapon) {
            s_weaponsFromPartner.Add(id);
            if (AddWeapon(id, bullet, number)) Toast($"P2 gave you {name}");
            else {
                s_weaponsFromPartner.Remove(id);
                SendEvent(EvGiftRefused, w => { w.Write(kind); w.Write(id); w.Write(number); w.Write(bullet); w.Write(name); });
                Toast($"No room for {name}, sent it back");
            }
        } else {
            s_expectedAmmo[id] = (s_expectedAmmo.TryGetValue(id, out var e0) ? e0 : 0) + number;
            int got = AddItem(id, number);
            if (got > 0) Toast($"P2 gave you {name} x{got}");
            if (got > 0 && id >= FirstKeyItemId) NotePartnerKey(id, -got);
            if (got < number) {
                int back = number - got;
                SendEvent(EvGiftRefused, w => { w.Write(kind); w.Write(id); w.Write(back); w.Write(bullet); w.Write(name); });
                Toast($"No room for {back} {name}, sent back");
            }
        }
    }

    // ---------------- hotkeys (Win32, only while the game window is focused) ----------------
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    const int VK_F5 = 0x74, VK_F6 = 0x75, VK_F7 = 0x76, VK_F8 = 0x77;
    static bool s_f5Down, s_f6Down;

    static bool GameFocused() {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    static void PollHotkeys() {
        bool focused = GameFocused();
        bool f5 = focused && (GetAsyncKeyState(VK_F5) & 0x8000) != 0;
        bool f6 = focused && (GetAsyncKeyState(VK_F6) & 0x8000) != 0;
        if (f5 && !s_f5Down && s_role != Role.None) RequestAmmo();
        if (f6 && !s_f6Down && s_role != Role.None) GiveAmmoToPartner(s_remoteMainBullet, AmmoAskAmount, false);
        s_f5Down = f5; s_f6Down = f6;
        bool f7 = focused && (GetAsyncKeyState(VK_F7) & 0x8000) != 0;
        bool f8 = focused && (GetAsyncKeyState(VK_F8) & 0x8000) != 0;
        PollTradeKeys(focused);
        PollBringBackKey(focused);
        if (f7 && !s_f7Down) { if (s_cutscenePrompt) AnswerCutscenePrompt(true); else AnswerGift(true); }
        if (f8 && !s_f8Down) { if (s_cutscenePrompt) AnswerCutscenePrompt(false); else AnswerGift(false); }
        s_f7Down = f7; s_f8Down = f8;
    }

    // ---------------- Trade: look at your partner up close and press interact ----------------
    // The game's own interact prompts come from gimmick objects (collision volume + message-table
    // text) placed in the level; the partner body is a bare cutscene actor with none of that, so
    // this draws a look-alike prompt instead and reads the interact button itself:
    // keyboard E, or A on an Xbox pad. The trade panel is driven with arrows/Enter/Backspace or
    // the pad's D-pad/A/B, so the mouse and the REFramework menu aren't needed.
    static bool s_tradeEnabled = true, s_tradePrompt, s_tradeOpen, s_padUsed;
    static float s_tradeNdcX, s_tradeNdcY;
    static int s_tradeSel, s_tradeAmount; // amount: 0 = 1, 1 = half, 2 = all
    static readonly string[] TradeAmounts = { "1", "Half", "All" };
    static ushort s_padPrev; static bool s_kE, s_kEnter, s_kUp, s_kDown, s_kLeft, s_kRight, s_kBack;
    static bool s_xinputMissing;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct XInputState { public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }
    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")] static extern uint XInputGetState(uint user, out XInputState state);
    const ushort PadUp = 0x1, PadDown = 0x2, PadLeft = 0x4, PadRight = 0x8, PadA = 0x1000, PadB = 0x2000;

    static void UpdateTradePrompt() {
        s_tradePrompt = false;
        if (!s_tradeEnabled || s_role == Role.None || !s_smValid || !s_localHasPlayer || s_inCutscene || s_partnerOut || s_out || s_downed) { s_tradeOpen = false; return; }
        float dx = s_smX - s_localX, dy = s_smY - s_localY, dz = s_smZ - s_localZ;
        float d = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float range = s_giveRange > 0f ? s_giveRange : 3f;
        s_reviveDist = d;
        if (s_partnerDowned) range = MathF.Max(range, ReviveRange);
        if (d > range) { if (s_tradeOpen) { s_tradeOpen = false; Toast("Walked away, trade closed"); } return; }
        try {
            var cam = via.SceneManager.MainView?.PrimaryCamera;
            if (cam == null) return;
            var m = cam.ViewProjMatrix;
            float x = s_smX, y = s_smY + 1.2f, z = s_smZ, cx, cy, cw;
            if (!s_columnMajor) {
                cx = x * m.m00 + y * m.m10 + z * m.m20 + m.m30; cy = x * m.m01 + y * m.m11 + z * m.m21 + m.m31; cw = x * m.m03 + y * m.m13 + z * m.m23 + m.m33;
            } else {
                cx = m.m00 * x + m.m01 * y + m.m02 * z + m.m03; cy = m.m10 * x + m.m11 * y + m.m12 * z + m.m13; cw = m.m30 * x + m.m31 * y + m.m32 * z + m.m33;
            }
            if (cw <= 0.001f) return;
            s_tradeNdcX = cx / cw; s_tradeNdcY = cy / cw;
            // "highlighted": roughly in the middle of the screen, like the game's own prompts
            s_tradePrompt = MathF.Abs(s_tradeNdcX) < 0.45f && MathF.Abs(s_tradeNdcY) < 0.8f;
        } catch { }
    }

    static bool Pressed(int vk, ref bool was, bool focused) {
        bool down = focused && (GetAsyncKeyState(vk) & 0x8000) != 0;
        bool hit = down && !was; was = down; return hit;
    }

    static void PollTradeKeys(bool focused) {
        ushort pad = 0;
        if (!s_xinputMissing && focused) {
            try { if (XInputGetState(0, out var st) == 0) pad = st.Buttons; } catch { s_xinputMissing = true; }
        }
        ushort padHit = (ushort)(pad & ~s_padPrev); s_padPrev = pad;
        if (padHit != 0) s_padUsed = true;
        bool e = Pressed(0x45, ref s_kE, focused), enter = Pressed(0x0D, ref s_kEnter, focused);
        bool up = Pressed(0x26, ref s_kUp, focused), down = Pressed(0x28, ref s_kDown, focused);
        bool left = Pressed(0x25, ref s_kLeft, focused), right = Pressed(0x27, ref s_kRight, focused);
        bool back = Pressed(0x08, ref s_kBack, focused);
        if (e || enter || up || down || back) s_padUsed = false;
        if (s_partnerDowned) { s_tradeOpen = false; UpdateReviveHold(focused, (pad & PadA) != 0); return; }
        if (!s_tradeOpen) {
            if (s_tradePrompt && (e || (padHit & PadA) != 0)) { s_tradeOpen = true; s_tradeSel = 0; }
            return;
        }
        int rows = 3; lock (s_slotViewLock) rows += s_slotView.Count;
        if (up || (padHit & PadUp) != 0) s_tradeSel = (s_tradeSel + rows - 1) % rows;
        if (down || (padHit & PadDown) != 0) s_tradeSel = (s_tradeSel + 1) % rows;
        if (left || (padHit & PadLeft) != 0) s_tradeAmount = (s_tradeAmount + 2) % 3;
        if (right || (padHit & PadRight) != 0) s_tradeAmount = (s_tradeAmount + 1) % 3;
        if (back || e || (padHit & PadB) != 0) { s_tradeOpen = false; return; }
        if (enter || (padHit & PadA) != 0) TradeAct();
    }

    static void TradeAct() {
        if (s_tradeSel == 0) { RequestAmmo(); return; }
        if (s_tradeSel == 1) { GiveAmmoToPartner(s_remoteMainBullet, AmmoAskAmount, false); return; }
        if (s_tradeSel == 2) { s_tradeOpen = false; OpenTradeBox(); return; }
        (int index, string name, int number, bool weapon) v;
        lock (s_slotViewLock) { if (s_tradeSel - 3 >= s_slotView.Count) return; v = s_slotView[s_tradeSel - 3]; }
        s_giveCount = v.weapon ? 0 : s_tradeAmount == 0 ? 1 : s_tradeAmount == 1 ? Math.Max(1, v.number / 2) : v.number;
        s_giveSlotRequest = v.index; // done on the game thread next update, same as the menu's Give buttons
    }

    static void DrawTrade() {
        if (!s_tradePrompt && !s_tradeOpen) return;
        var dl = ImGui.GetBackgroundDrawList();
        var size = ImGui.GetIO().DisplaySize;
        uint white = ImGui.GetColorU32(new System.Numerics.Vector4(1f, 1f, 1f, 1f));
        uint dim = ImGui.GetColorU32(new System.Numerics.Vector4(0.75f, 0.75f, 0.75f, 1f));
        uint bg = ImGui.GetColorU32(new System.Numerics.Vector4(0f, 0f, 0f, 0.7f));
        uint sel = ImGui.GetColorU32(new System.Numerics.Vector4(0.85f, 0.65f, 0.2f, 0.85f));
        string key = s_padUsed ? "A" : "E";
        if (s_partnerDowned) {
            if (!s_tradePrompt || s_reviveDist > ReviveRange) return;
            var rp = new System.Numerics.Vector2((s_tradeNdcX + 1f) * 0.5f * size.X, (1f - s_tradeNdcY) * 0.5f * size.Y);
            dl.AddCircleFilled(rp, 15f, bg);
            dl.AddCircle(rp, 15f, white, 0, 2f);
            dl.AddText(new System.Numerics.Vector2(rp.X - 4f, rp.Y - 7f), white, key);
            dl.AddRectFilled(new System.Numerics.Vector2(rp.X + 20f, rp.Y - 11f), new System.Numerics.Vector2(rp.X + 130f, rp.Y + 11f), bg);
            if (s_reviveProgress > 0f)
                dl.AddRectFilled(new System.Numerics.Vector2(rp.X + 20f, rp.Y + 8f), new System.Numerics.Vector2(rp.X + 20f + 110f * s_reviveProgress, rp.Y + 11f), sel);
            dl.AddText(new System.Numerics.Vector2(rp.X + 28f, rp.Y - 7f), white, "Hold: Revive");
            return;
        }
        if (!s_tradeOpen) {
            // look-alike of the game's interact prompt: a key in a ring, then the action
            var p = new System.Numerics.Vector2((s_tradeNdcX + 1f) * 0.5f * size.X, (1f - s_tradeNdcY) * 0.5f * size.Y);
            dl.AddCircleFilled(p, 15f, bg);
            dl.AddCircle(p, 15f, white, 0, 2f);
            dl.AddText(new System.Numerics.Vector2(p.X - 4f, p.Y - 7f), white, key);
            dl.AddRectFilled(new System.Numerics.Vector2(p.X + 20f, p.Y - 11f), new System.Numerics.Vector2(p.X + 82f, p.Y + 11f), bg);
            dl.AddText(new System.Numerics.Vector2(p.X + 28f, p.Y - 7f), white, "Trade");
            return;
        }
        var rows = new List<string> { "Ask P2 for ammo", "Send P2 ammo for their gun", "Trade box (switched off for now)" };
        lock (s_slotViewLock) foreach (var v in s_slotView)
            rows.Add(v.weapon ? $"Give {v.name}" : $"Give {v.name}  (have {v.number})");
        if (s_tradeSel >= rows.Count) s_tradeSel = rows.Count - 1;
        float w = 380f, lh = 22f, x = size.X * 0.62f, y = size.Y * 0.25f;
        float h = 64f + rows.Count * lh;
        dl.AddRectFilled(new System.Numerics.Vector2(x, y), new System.Numerics.Vector2(x + w, y + h), bg);
        dl.AddText(new System.Numerics.Vector2(x + 12f, y + 8f), white, $"Trade with P2        amount: < {TradeAmounts[s_tradeAmount]} >");
        for (int i = 0; i < rows.Count; i++) {
            float ry = y + 32f + i * lh;
            if (i == s_tradeSel) dl.AddRectFilled(new System.Numerics.Vector2(x + 6f, ry - 2f), new System.Numerics.Vector2(x + w - 6f, ry + lh - 4f), sel);
            dl.AddText(new System.Numerics.Vector2(x + 14f, ry), i == s_tradeSel ? white : dim, rows[i]);
        }
        string help = s_padUsed ? "D-pad: choose / amount    A: do it    B: close" : "Arrows: choose / amount    Enter: do it    Backspace or E: close";
        dl.AddText(new System.Numerics.Vector2(x + 12f, y + h - 24f), dim, help);
    }

    // ---------------- trade box: the game's own item box screen ----------------
    // The game opens its item box with GUIMaster.openInventoryItemBoxMode(ref list of StockItem):
    // your inventory on one side, the box list on the other. The trade box opens that same screen
    // with an empty list of our own. Whatever you move into it goes to P2 when you close it,
    // with the game's own icons, cursor and controls. (Experimental: every step is logged.)
    // The real item box's list is also logged when you open one, to learn its exact type.
    const int TradeBoxSlots = 8;
    static ManagedObject s_tradeBoxList;
    static readonly List<ManagedObject> s_tradeBoxItems = new();
    static bool s_tradeBoxOpen;
    static long s_tradeBoxOpenedAt;
    static string s_boxListType, s_tradeBoxStatus = "";
    static bool s_tradeBoxOpening;
    static string s_tradeBoxFailed;
    static IntPtr s_tradeBoxRef; // unmanaged slot holding the list address, passed as the ref argument

    // DISABLED: with this hook installed, opening a real item box crashed the game (2026-12-14, no managed error logged).
    // The trade box stays off until it can be rebuilt without touching the real item box path.
    const bool TradeBoxEnabled = false;
    // [MethodHook(typeof(app.ropeway.gui.GUIMaster), nameof(app.ropeway.gui.GUIMaster.openInventoryItemBoxMode), MethodHookType.Pre, false)]
    static PreHookResult OnItemBoxOpen(Span<ulong> args) {
        try {
            if (s_unloaded || args.Length < 3 || args[2] == 0) return PreHookResult.Continue;
            ulong listAddr = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64((IntPtr)(long)args[2]); // ref: pointer to the variable
            if (s_tradeBoxOpening) {
                // our own open: only let it through if the game got exactly our list, otherwise skip so a bad argument never reaches the game
                ulong mine = s_tradeBoxList != null ? s_tradeBoxList.GetAddress() : 0;
                if (listAddr != mine || !ManagedObject.IsManagedObject(listAddr)) {
                    s_tradeBoxFailed = $"the game got {listAddr:X} instead of our list {mine:X}";
                    API.LogInfo("[CoopNet] trade box: blocked the open, " + s_tradeBoxFailed);
                    return PreHookResult.Skip;
                }
            }
            if (!ManagedObject.IsManagedObject(listAddr)) { API.LogInfo($"[CoopNet] item box opened, list arg not an object ({listAddr:X})"); return PreHookResult.Continue; }
            var list = ManagedObject.ToManagedObject(listAddr);
            var td = list.GetTypeDefinition();
            s_boxListType ??= td?.FullName;
            if (!s_tradeBoxOpen && s_realBoxList == null) { try { s_realBoxList = list.Globalize(); } catch { } }
            object count = null; try { count = list.Call("get_Count", new object[0]); } catch { }
            API.LogInfo($"[CoopNet] item box opened: list type {td?.FullName}, {count} entries{(s_tradeBoxOpen ? " (trade box)" : "")}");
        } catch (Exception e) { API.LogInfo("[CoopNet] item box open log failed: " + e.Message); }
        return PreHookResult.Continue;
    }

    static void OpenTradeBox() {
        if (!TradeBoxEnabled) { Toast("Trade box is switched off for now; use the trade list"); return; }
        if (s_role == Role.None) { Toast("Not connected"); return; }
        if (s_tradeBoxOpen) return;
        var steps = new List<string>();
        try {
            var tdb = TDB.Get();
            var listTd = (s_boxListType != null ? tdb.FindType(s_boxListType) : null)
                      ?? tdb.FindType("System.Collections.Generic.List`1<app.ropeway.gamemastering.InventoryManager.StockItem>");
            if (listTd == null) { Toast("Trade box: list type not found (open a real item box once, then try again)"); API.LogInfo("[CoopNet] trade box: no list type"); return; }
            steps.Add("list type " + listTd.FullName);
            var elTd = tdb.FindType("app.ropeway.gamemastering.InventoryManager.StockItem");
            if (elTd == null) throw new Exception("StockItem type not found");
            s_tradeBoxItems.Clear();
            for (int i = 0; i < TradeBoxSlots; i++) {
                var el = NewObject(elTd, out string how) ?? throw new Exception("couldn't create a StockItem");
                if (i == 0) steps.Add("slot made by " + how);
                el.As<app.ropeway.gamemastering.InventoryManager.StockItem>().setBlank();
                s_tradeBoxItems.Add(el);
            }
            ManagedObject list = null;
            if (s_realBoxList != null) {
                try {
                    // copy the real box's list object, then give the copy its own storage
                    list = (s_realBoxList.Call("MemberwiseClone", new object[0]) as IObject as ManagedObject)?.Globalize();
                    if (list != null) {
                        var arr = elTd.CreateManagedArray((uint)TradeBoxSlots).Globalize();
                        for (int i = 0; i < TradeBoxSlots; i++) arr.Call("SetValue", new object[] { s_tradeBoxItems[i], i });
                        var ltd = list.GetTypeDefinition();
                        var fi = ltd.FindField("_items"); var fs = ltd.FindField("_size");
                        if (fi == null || fs == null) throw new Exception("list has no _items/_size");
                        fi.SetDataBoxed(list.GetAddress(), arr, false);
                        fs.SetDataBoxed(list.GetAddress(), TradeBoxSlots, false);
                        steps.Add("list copied from the real item box");
                    }
                } catch (Exception e) { steps.Add("copy failed: " + e.Message); list = null; }
            }
            if (list == null) {
                list = NewObject(listTd, out string listHow, allowActivator: false); // Activator threw inside the game last time
                if (list != null) {
                    steps.Add("list made by " + listHow);
                    foreach (var el in s_tradeBoxItems) list.Call("Add", new object[] { el });
                }
            }
            if (list == null) {
                throw new Exception("no list yet (open a real item box once first)");
            }
            if (!(list.GetTypeDefinition()?.FullName ?? "").Contains("List")) throw new Exception("made object is not a List: " + list.GetTypeDefinition()?.FullName);
            object n = list.Call("get_Count", new object[0]);
            steps.Add($"{n} blank slots");
            s_tradeBoxList = list;
            var gm = API.GetManagedSingletonT<app.ropeway.gui.GUIMaster>();
            s_tradeBoxOpen = true; s_tradeBoxOpenedAt = s_clock.ElapsedMilliseconds;
            var open = TDB.Get().FindType("app.ropeway.gui.GUIMaster")?.FindMethod("openInventoryItemBoxMode");
            if (open == null) throw new Exception("openInventoryItemBoxMode not found");
            if (s_tradeBoxRef == IntPtr.Zero) s_tradeBoxRef = System.Runtime.InteropServices.Marshal.AllocHGlobal(16); // kept for the whole session
            System.Runtime.InteropServices.Marshal.WriteInt64(s_tradeBoxRef, (long)list.GetAddress());
            s_tradeBoxFailed = null; s_tradeBoxOpening = true;
            try { open.Invoke(gm as IObject, new object[] { (ulong)(long)s_tradeBoxRef }); }
            finally { s_tradeBoxOpening = false; }
            if (s_tradeBoxFailed != null) throw new Exception("open blocked: " + s_tradeBoxFailed);
            steps.Add("opened");
            Toast("Trade box: move items into the box to give them to P2, then close it");
        } catch (Exception e) {
            steps.Add("failed: " + e.Message);
            s_tradeBoxOpen = false;
            Toast(e.Message.StartsWith("no list yet") ? "Trade box: open any real item box once, then try again"
                                                       : "Trade box couldn't open (see log); use the trade list instead");
        }
        s_tradeBoxStatus = string.Join(", ", steps);
        API.LogInfo("[CoopNet] trade box: " + s_tradeBoxStatus);
    }

    static ManagedObject s_realBoxList;

    // Make a game object of this type with its constructor run: CreateInstance first, else the
    // game's own System.Activator.CreateInstance(Type).
    static ManagedObject NewObject(TypeDefinition td, out string how, bool allowActivator = true) {
        how = "?";
        try {
            var o = td.CreateInstance(0);
            if (o != null) {
                o = o.Globalize();
                try { foreach (var m in td.GetMethods()) if (m.Name == ".ctor" && m.GetParameters().Count == 0) { m.Invoke(o, new object[0]); break; } } catch { }
                how = "CreateInstance"; return o;
            }
        } catch (Exception e) { API.LogInfo($"[CoopNet] CreateInstance {td.FullName}: {e.Message}"); }
        if (!allowActivator) return null;
        try {
            var act = TDB.Get().FindType("System.Activator");
            foreach (var m in act.GetMethods()) {
                if (m.Name != "CreateInstance") continue;
                var ps = m.GetParameters();
                if (ps.Count != 1 || !ps[0].Type.FullName.Contains("System.Type")) continue;
                var r = m.InvokeBoxed(typeof(object), null, new object[] { td.GetRuntimeType() });
                if (r is IObject io) { how = "Activator"; return (io as ManagedObject)?.Globalize() ?? io.As<ManagedObject>(); }
            }
        } catch (Exception e) { API.LogInfo($"[CoopNet] Activator {td.FullName}: {e.Message}"); }
        return null;
    }

    static void UpdateTradeBox(long now) {
        if (!TradeBoxEnabled) return;
        if (!s_tradeBoxOpen || now - s_tradeBoxOpenedAt < 700) return;
        bool busy = true;
        try { busy = API.GetManagedSingletonT<app.ropeway.gui.GUIMaster>().isBusyItemBox(); } catch { }
        if (busy) return;
        s_tradeBoxOpen = false;
        int sent = 0;
        // read the list itself: the screen may have put new entries in place of ours
        var entries = new List<IObject>();
        try {
            int cnt = Convert.ToInt32(s_tradeBoxList.Call("get_Count", new object[0]));
            for (int i = 0; i < cnt; i++) if (s_tradeBoxList.Call("get_Item", new object[] { i }) is IObject o) entries.Add(o);
        } catch (Exception e) { API.LogInfo("[CoopNet] trade box read failed, using our own slots: " + e.Message); entries.Clear(); foreach (var el0 in s_tradeBoxItems) entries.Add(el0); }
        foreach (var el in entries) {
            try {
                var d = el.As<app.ropeway.gamemastering.InventoryManager.ItemData>();
                if (d.isBlank()) continue;
                var it = d.DefaultItem;
                string name = d.getName() ?? "item";
                if (d.isWeaponMain()) {
                    int wt = (int)it.WeaponId, bullet = (int)it.BulletId, rounds = it.Count;
                    SendEvent(EvItemGift, w => { w.Write(GiftWeapon); w.Write(wt); w.Write(rounds); w.Write(bullet); w.Write(name); },
                              () => s_failed.Enqueue(() => { AddWeapon(wt, bullet, rounds); Toast($"{name} couldn't be sent, kept it"); }));
                } else {
                    int id = (int)it.ItemId, count = it.Count;
                    SendEvent(EvItemGift, w => { w.Write(GiftItem); w.Write(id); w.Write(count); w.Write(0); w.Write(name); },
                              () => s_failed.Enqueue(() => { AddItem(id, count); Toast($"{name} x{count} couldn't be sent, kept it"); }));
                    if (id >= FirstKeyItemId) NotePartnerKey(id, count);
                }
                API.LogInfo($"[CoopNet] trade box: sending {name}");
                d.setBlank();
                sent++;
            } catch (Exception e) { API.LogInfo("[CoopNet] trade box item failed: " + e.Message); }
        }
        Toast(sent > 0 ? $"Trade box closed: sent {sent} item{(sent == 1 ? "" : "s")} to P2" : "Trade box closed, nothing sent");
        foreach (var el in s_tradeBoxItems) { try { el.ReleaseIfGlobalized(); } catch { } }
        s_tradeBoxItems.Clear();
        try { s_tradeBoxList?.ReleaseIfGlobalized(); } catch { }
        s_tradeBoxList = null;
    }

    // ---------------- menus don't pause the world in co-op ----------------
    // RE2 freezes the world for the inventory, map, item box, item inspection and pause menu by asking
    // ObjectUpdateAndDrawRestrictManager.requestRestrictStart(MENU_PAUSE / INVENTORY / ITEM_DETAIL).
    // With a partner connected the world has to keep going (for them, and for enemy and network sync),
    // so those requests are turned into NONE before the game sees them: the menu still opens normally
    // (its callback still runs), but zombies keep moving and can hurt you while you're in it, Dark Souls
    // style. The matching "end" requests are rewritten the same way. Cutscenes, loading and event
    // pauses are left alone. Off when nobody is connected.
    static bool s_noMenuPause = true;
    static int s_menuPausesSkipped;
    static readonly int[] s_skippedOpen = new int[32];
    static bool IsMenuPause(ulong t) => t == 2 || t == 3 || t == 4; // MENU_PAUSE, INVENTORY, ITEM_DETAIL

    [MethodHook(typeof(app.ropeway.ObjectUpdateAndDrawRestrictManager), nameof(app.ropeway.ObjectUpdateAndDrawRestrictManager.requestRestrictStart), MethodHookType.Pre, false)]
    static PreHookResult OnRestrictStart(Span<ulong> args) {
        try {
            if (s_unloaded || args.Length < 3) return PreHookResult.Continue;
            ulong t = args[2] & 0xFFFFFFFF;
            if (t < 32) {
                if (!s_restrictSeen[t]) { s_restrictSeen[t] = true; API.LogInfo($"[CoopNet] restrict type {t} seen for the first time"); }
                if (IsSceneRestrict(t)) s_sceneRestricts[t]++;
            }
            if (!s_noMenuPause || s_role == Role.None || !s_remoteHasPlayer) return PreHookResult.Continue;
            bool escPause = s_clock.ElapsedMilliseconds < s_escPauseUntil && t != 1 && t != 20 && !IsSceneRestrict(t); // the Esc menu's own pause, whatever type it uses
            if (!IsMenuPause(t) && !escPause) return PreHookResult.Continue;
            args[2] = 0; // NONE: nothing gets frozen
            s_skippedOpen[t]++; s_menuPausesSkipped++;
            s_menuPauseLog = $"menu pause {t} skipped (world keeps running for P2)";
            API.LogInfo("[CoopNet] " + s_menuPauseLog);
        } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.ObjectUpdateAndDrawRestrictManager), nameof(app.ropeway.ObjectUpdateAndDrawRestrictManager.requestRestrictEnd), MethodHookType.Pre, false)]
    static PreHookResult OnRestrictEnd(Span<ulong> args) {
        try {
            if (s_unloaded || args.Length < 3) return PreHookResult.Continue;
            ulong t = args[2] & 0xFFFFFFFF;
            if (t < 32 && s_skippedOpen[t] > 0) { s_skippedOpen[t]--; args[2] = 0; } // only the ones we skipped
            else if (t < 32 && IsSceneRestrict(t) && s_sceneRestricts[t] > 0) s_sceneRestricts[t]--;
        } catch { }
        return PreHookResult.Continue;
    }
    static volatile string s_menuPauseLog;
    static readonly bool[] s_restrictSeen = new bool[32];
    static readonly int[] s_sceneRestricts = new int[32];
    // CUT_SCENE, GIMMICK_DEMO_PLEM, GIMMICK_DEMO_EM_ONLY, GIMMICK_MOVE_ACTOR, MOVIE: in-engine scenes
    static bool IsSceneRestrict(ulong t) => t == 12 || t == 13 || t == 14 || t == 15 || t == 18;
    // Ask the restrict manager itself (counting start/end calls drifted and left the guest dressed as the
    // lead after a cutscene). Checked 4 times a second.
    static bool s_sceneCached; static long s_sceneCheckedAt;
    static bool InAnyScene() {
        if (s_inCutscene) return true;
        long now = s_clock.ElapsedMilliseconds;
        if (now - s_sceneCheckedAt < 250) return s_sceneCached;
        s_sceneCheckedAt = now;
        bool any = false;
        try {
            var rm = API.GetManagedSingletonT<app.ropeway.ObjectUpdateAndDrawRestrictManager>();
            if (rm != null) foreach (int i in new[] { 12, 13, 14, 15, 18 }) if (rm.isRestricted((app.ropeway.ObjectUpdateAndDrawRestrictManager.RestrictType)i)) { any = true; break; }
        } catch { }
        s_sceneCached = any;
        return any;
    }

    // Esc (pause/options) menu: the game opens it through MainFlowManager.goPause / GUIMaster.openPause.
    // While connected, any pause request made right as it opens is skipped like the map's.
    static long s_escPauseUntil;
    [MethodHook(typeof(app.ropeway.gamemastering.MainFlowManager), nameof(app.ropeway.gamemastering.MainFlowManager.goPause), MethodHookType.Pre, false)]
    static PreHookResult OnGoPause(Span<ulong> args) {
        if (!s_unloaded && s_noMenuPause && s_role != Role.None) { s_escPauseUntil = s_clock.ElapsedMilliseconds + 1500; API.LogInfo("[CoopNet] Esc menu opening"); }
        return PreHookResult.Continue;
    }
    [MethodHook(typeof(app.ropeway.gui.GUIMaster), nameof(app.ropeway.gui.GUIMaster.openPause), MethodHookType.Pre, false)]
    static PreHookResult OnOpenPause(Span<ulong> args) {
        if (!s_unloaded && s_noMenuPause && s_role != Role.None) s_escPauseUntil = s_clock.ElapsedMilliseconds + 1500;
        return PreHookResult.Continue;
    }
    // Pausing a cutscene would make it run longer on one screen than the other: while connected the
    // cutscene keeps playing behind the pause menu.
    [MethodHook(typeof(app.ropeway.gamemastering.TimelineEventManager), nameof(app.ropeway.gamemastering.TimelineEventManager.pauseEvent), MethodHookType.Pre, false)]
    static PreHookResult OnCutscenePause(Span<ulong> args) {
        if (s_unloaded || !s_noMenuPause || s_role == Role.None || !s_remoteHasPlayer) return PreHookResult.Continue;
        API.LogInfo("[CoopNet] cutscene pause skipped (keeps both screens in step)");
        return PreHookResult.Skip;
    }

    // The inventory and map draw a still picture of the screen taken when they opened
    // (CameraSystem.captureToTexture). With the world still running, re-take that picture every frame
    // while one of those menus is open, so you see the live world behind it. Experimental, menu toggle;
    // it switches itself off if the call fails.
    static bool s_liveMenuBackground = true;
    static int s_liveCaptureErrors;
    [Callback(typeof(LateUpdateBehavior), CallbackType.Post)]
    public static void OnLiveMenuBackground() {
        if (!s_liveMenuBackground || s_unloaded) return;
        int open = 0; for (int i = 0; i < 32; i++) open += s_skippedOpen[i];
        if (open <= 0) return;
        try { API.GetManagedSingletonT<app.ropeway.camera.CameraSystem>()?.captureToTexture(); }
        catch (Exception e) { if (++s_liveCaptureErrors > 5) { s_liveMenuBackground = false; API.LogInfo("[CoopNet] live menu background off: " + e.Message); } }
    }

    // ---------------- downed and revive ----------------
    // While a partner is connected, damage that would kill you leaves you on 1 HP and "downed":
    // you can't move, enemies leave you for your partner, and a bleed-out timer runs. Your partner
    // walks up, looks at you and holds E (A on a pad) for 3 s to pick you back up. If the timer runs
    // out, or both of you are down, the hit lands for real and the game's own death and game over play.
    // How: the player's lethal damage is clamped in pre-hooks on HitPointController.checkDead /
    // addDamage and SurvivorCondition.addDamageHitPoint (so the game never decides "dead").
    static bool s_downedEnabled = true, s_downed, s_partnerDowned, s_allowDeath;
    static float s_bleedOutSec = 60f;
    const float ReviveRange = 2f, ReviveHoldSec = 3f;
    static long s_downedUntil, s_downedSince;
    static float s_downX, s_downY, s_downZ;
    static ulong s_myHpAddr, s_myConditionAddr;
    static app.ropeway.survivor.SurvivorCondition s_myCondition;
    static long s_lastHpLookup;
    static volatile int s_pendingDown;
    static volatile string s_clampLog; // set by hooks, handled on the next update
    static float s_reviveProgress, s_reviveDist = float.MaxValue;
    static long s_reviveLast;
    static int s_downCount, s_reviveCount;
    static _System.Type s_conditionType;

    static void FindMyHitPoints(long now) {
        if (now - s_lastHpLookup < 1000) return;
        s_lastHpLookup = now;
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) { s_myHpAddr = s_myConditionAddr = 0; s_myCondition = null; return; }
            s_conditionType ??= app.ropeway.survivor.SurvivorCondition.REFType.GetRuntimeType().As<_System.Type>();
            var c = player.getComponent(s_conditionType);
            if (c == null) return;
            s_myCondition = (c as IObject).As<app.ropeway.survivor.SurvivorCondition>();
            s_myConditionAddr = (c as IObject).GetAddress();
            var hp = s_myCondition.HitPointController;
            s_myHpAddr = hp != null ? (hp as IObject).GetAddress() : 0;
        } catch { }
    }

    static bool DownedActive() => s_downedEnabled && !s_allowDeath && s_role != Role.None && s_remoteHasPlayer && !s_partnerDowned && !s_partnerOut;

    // Lower a lethal hit to leave 1 HP. Returns true when it clamped.
    static bool ClampLethal(Span<ulong> args, int index) {
        if (s_myCondition == null || args.Length <= index) return false;
        int hp; try { hp = s_myCondition.CurrentHitPoint; } catch { return false; }
        int dmg = (int)(uint)args[index];
        if (s_downed) { args[index] = 0; return true; } // already down: no more damage
        if (dmg < hp) return false;
        args[index] = (ulong)(uint)Math.Max(0, hp - 1);
        s_pendingDown = 1;
        s_clampLog = $"lethal hit of {dmg} with {hp} HP left, lowered to {hp - 1}";
        return true;
    }

    [MethodHook(typeof(app.ropeway.HitPointController), nameof(app.ropeway.HitPointController.checkDead), MethodHookType.Pre, false)]
    static PreHookResult OnCheckDead(Span<ulong> args) {
        try { if (!s_unloaded && args.Length > 2 && args[1] == s_myHpAddr && s_myHpAddr != 0 && DownedActive()) ClampLethal(args, 2); } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.HitPointController), nameof(app.ropeway.HitPointController.addDamage), MethodHookType.Pre, false)]
    static PreHookResult OnAddDamage(Span<ulong> args) {
        try { if (!s_unloaded && args.Length > 2 && args[1] == s_myHpAddr && s_myHpAddr != 0 && DownedActive()) ClampLethal(args, 2); } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.survivor.SurvivorCondition), nameof(app.ropeway.survivor.SurvivorCondition.addDamageHitPoint), MethodHookType.Pre, false)]
    static PreHookResult OnSurvivorDamage(Span<ulong> args) {
        try { if (!s_unloaded && args.Length > 2 && args[1] == s_myConditionAddr && s_myConditionAddr != 0 && DownedActive()) ClampLethal(args, 2); } catch { }
        return PreHookResult.Continue;
    }

    // Some deaths (a zombie's finishing bite, falls) skip the damage path and call these directly.
    [MethodHook(typeof(app.ropeway.survivor.SurvivorCondition), nameof(app.ropeway.survivor.SurvivorCondition.deadHitPoint), MethodHookType.Pre, false)]
    static PreHookResult OnDeadHitPoint(Span<ulong> args) {
        try {
            if (!s_unloaded && args.Length > 1 && args[1] == s_myConditionAddr && s_myConditionAddr != 0 && DownedActive()) {
                s_pendingDown = 2; API.LogInfo("[CoopNet] caught deadHitPoint (finishing move): going down instead");
                return PreHookResult.Skip;
            }
        } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.HitPointController), nameof(app.ropeway.HitPointController.dead), MethodHookType.Pre, false)]
    static PreHookResult OnHpDead(Span<ulong> args) {
        try {
            if (!s_unloaded && args.Length > 1 && args[1] == s_myHpAddr && s_myHpAddr != 0 && DownedActive()) {
                s_pendingDown = 2; API.LogInfo("[CoopNet] caught HitPointController.dead: going down instead");
                return PreHookResult.Skip;
            }
        } catch { }
        return PreHookResult.Continue;
    }

    static void GoDown(string why) {
        if (s_downed) return;
        var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
        if (player == null) return;
        var p = player.Transform.Position;
        s_downX = p.x; s_downY = p.y; s_downZ = p.z;
        s_downed = true; s_downCount++;
        long now = s_clock.ElapsedMilliseconds;
        s_downedSince = now; s_downedUntil = now + (long)(s_bleedOutSec * 1000);
        try { var h0 = s_myCondition?.HitPointController; if (h0 != null) h0.Invincible = true; } catch { }
        Disarm();
        KnockDown();
        SendEvent(EvDowned, w => w.Write((byte)1));
        API.LogInfo($"[CoopNet] downed ({why}) at ({p.x:F1}, {p.y:F1}, {p.z:F1}), bleed-out in {s_bleedOutSec:F0} s");
    }

    static void GetUp(string why, bool tell) {
        if (!s_downed) return;
        s_downed = false;
        try {
            var hp = s_myCondition?.HitPointController;
            if (hp != null) {
                int target = Math.Max(1, hp.DefaultHitPoint / 3);
                if (hp.CurrentHitPoint < target) s_myCondition.recoveryHitPoint(target - hp.CurrentHitPoint);
                hp.Invincible = false;
            }
        } catch { }
        UndoDownPose();
        if (tell) SendEvent(EvDowned, w => w.Write((byte)0));
        API.LogInfo($"[CoopNet] back up ({why})");
    }

    static void BleedOut(string why) {
        s_downed = false;
        UndoDownPose();
        if (s_spectateEnabled && s_role != Role.None && s_remoteHasPlayer && !s_partnerDowned && !s_partnerOut) { GoOut(why); return; }
        RealDeath(why);
    }

    // The game can end a run without going through the hit point code we watch (a zombie's kill
    // sequence calls the game over itself). While P2 is still up, turn that game over into "out".
    static bool s_gameOverAllowed;
    static PreHookResult DivertGameOver(string which) {
        try {
            if (s_unloaded) return PreHookResult.Continue;
            bool partnerUp = s_role != Role.None && s_remoteHasPlayer && !s_partnerDowned && !s_partnerOut;
            API.LogInfo($"[CoopNet] game over requested ({which}); allowed={s_gameOverAllowed}, partner up={partnerUp}, out={s_out}");
            if (s_gameOverAllowed || !s_downedEnabled || !s_spectateEnabled || !partnerUp) return PreHookResult.Continue;
            if (!s_out) { s_downed = false; UndoDownPose(); GoOut("You died"); }
            return PreHookResult.Skip;
        } catch (Exception e) { API.LogInfo("[CoopNet] game over divert failed: " + e.Message); return PreHookResult.Continue; }
    }
    [MethodHook(typeof(app.ropeway.gamemastering.MainFlowManager), nameof(app.ropeway.gamemastering.MainFlowManager.goGameOver), MethodHookType.Pre, false)]
    static PreHookResult OnGoGameOver(Span<ulong> args) => DivertGameOver("goGameOver");
    [MethodHook(typeof(app.ropeway.gamemastering.MainFlowManager), nameof(app.ropeway.gamemastering.MainFlowManager.goGameOverSimple), MethodHookType.Pre, false)]
    static PreHookResult OnGoGameOverSimple(Span<ulong> args) => DivertGameOver("goGameOverSimple");
    [MethodHook(typeof(app.ropeway.gamemastering.MainFlowManager), nameof(app.ropeway.gamemastering.MainFlowManager.goGameOverWhite), MethodHookType.Pre, false)]
    static PreHookResult OnGoGameOverWhite(Span<ulong> args) => DivertGameOver("goGameOverWhite");

    static void RealDeath(string why) {
        s_gameOverAllowed = true; // both out: the real game over may run
        if (s_out) LeaveOut(false);
        SendEvent(EvDowned, w => w.Write((byte)2));
        Toast(why);
        s_allowDeath = true;
        try {
            var hp = s_myCondition?.HitPointController;
            if (hp != null) { hp.Invincible = false; s_myCondition.addDamageHitPoint(hp.CurrentHitPoint + 1000); }
        } catch (Exception e) { API.LogInfo("[CoopNet] bleed-out damage failed: " + e.Message); }
        s_allowDeath = false;
    }

    static void UpdateDowned(long now) {
        FindMyHitPoints(now);
        if (s_clampLog != null) { API.LogInfo("[CoopNet] " + s_clampLog); s_clampLog = null; }
        if (s_pendingDown != 0) { int why = s_pendingDown; s_pendingDown = 0; GoDown(why == 2 ? "finishing move" : "lethal hit"); }
        UpdateOut(now);
        if (s_freeMeRequested) { s_freeMeRequested = false; FreeMe(); }
        if (!s_downed && !s_out && now >= s_nextCalmSample) { // remember an ordinary standing/walking motion to get up into
            s_nextCalmSample = now + 500;
            try { var l = MyMotion()?.getLayer(0); if (l != null && (l.MotionBankID == 1 || l.MotionBankID == 1000)) { s_calmBank = l.MotionBankID; s_calmMotion = l.MotionID; } } catch { }
        }
        if (!s_downed) return;
        if (s_role == Role.None || !s_remoteHasPlayer) { GetUp("partner gone", false); return; }
        if (s_partnerDowned) { BleedOut("You're both down"); return; }
        if (now > s_downedUntil) { BleedOut("Bled out"); return; }
        if (s_replayDown) { s_replayDown = false; s_poseFrozen = false; PlayDownMotion(); }
        KeepDisarmed(now);
        UpdateDownPose(now);
        if (s_poseFreezeAt != 0 && !s_poseFrozen) return; // still falling: let the fall move you
        try { // hold still where you fell
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            var t = player?.Transform;
            if (t != null) {
                var p = t.Position;
                if ((p.x - s_downX) * (p.x - s_downX) + (p.z - s_downZ) * (p.z - s_downZ) > 0.01f) t.Position = Vec(s_downX, s_downY, s_downZ);
            }
        } catch { }
    }

    // --- what being down looks and plays like ---
    // Guns: every equipped weapon is unequipped (and kept unequipped) so you can't aim or shoot;
    // the first one is equipped again when you get up.
    // Pose: see ScanPlayerMotions below (a lying-down motion from the player's own banks).
    // Your partner sees the same pose, since their copy of you mirrors your animation.
    // Grabs and knockbacks are switched off through the survivor restriction system while down.
    static readonly List<int> s_disarmedSlots = new();
    static long s_nextDisarm, s_poseFreezeAt, s_poseLogUntil, s_nextPoseLog;
    static bool s_poseFrozen, s_restricted;
    static int s_downPose = 1; // 0 stand, 1 knocked to the floor
    static ManagedObject s_downRestriction;
    static _System.Type s_restrictType;

    static void Disarm() {
        s_disarmedSlots.Clear();
        UnequipAll(true);
    }
    static void UnequipAll(bool remember) {
        try {
            var inv = GetInventory(); if (inv == null) return;
            var slots = inv.Slots;
            for (int i = 0; i < slots.Count; i++) {
                var sl = slots[i];
                if (sl == null || sl.IsBlank || !sl.IsWeapon) continue;
                if (!inv.isEquipSlot(sl.Index)) continue;
                if (remember && !s_disarmedSlots.Contains(sl.Index)) s_disarmedSlots.Add(sl.Index);
                inv.unequipSlot(sl.Index);
                API.LogInfo($"[CoopNet] downed: put away {SlotName(sl)}");
            }
        } catch (Exception e) { API.LogInfo("[CoopNet] disarm failed: " + e.Message); }
    }
    static void KeepDisarmed(long now) {
        if (now < s_nextDisarm) return;
        s_nextDisarm = now + 200;
        UnequipAll(false);
    }

    static via.motion.Motion MyMotion() => GetMotion(API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);

    // Pose: setDamageAction throws in this build (log 13:50), so instead the mod looks through the
    // player's own animation banks for a lying-down motion by name (dead / down / crawl ...),
    // plays it, and holds its last frame while you're down. Position and facing are held too.
    // The whole name list is written to %LOCALAPPDATA%\RE2Coop\player_motions.txt for tuning.
    static readonly List<(uint bank, uint id, string name, float end)> s_downCandidates = new();
    static int s_downChoice = -1;
    static bool s_motionsScanned;
    static uint s_preDownBank, s_preDownMotion, s_calmBank, s_calmMotion;
    static long s_nextCalmSample;
    static volatile bool s_freeMeRequested;
    // Menu button for when you're stuck after a revive: drop every co-op restriction, unfreeze all
    // animation layers, play an ordinary motion and re-place you where you stand.
    static void FreeMe() {
        try {
            s_downed = false; s_poseFrozen = false; s_poseFreezeAt = 0;
            Restrict(false); RestrictOut(false);
            var hp = s_myCondition?.HitPointController; if (hp != null) hp.Invincible = false;
            var m = MyMotion();
            if (m != null) for (uint i = 0; i < m.getLayerCount(); i++) { var l = m.getLayer(i); if (l != null) l.Speed = 1f; }
            var l0 = m?.getLayer(0);
            if (l0 != null && s_calmBank != 0) l0.changeMotion(s_calmBank, s_calmMotion, 0f);
            WarpMe(s_localX, s_localY, s_localZ);
            API.LogInfo($"[CoopNet] free me: restrictions off, layers running, motion {s_calmBank}/{s_calmMotion}, re-placed");
            Toast("Tried to free you");
        } catch (Exception e) { API.LogInfo("[CoopNet] free me failed: " + e.Message); }
    }
    static float s_downYawX, s_downYawY, s_downYawZ, s_downYawW;
    static readonly string[] DownWords = { "dead", "death", "die", "down", "crawl", "lie", "lying", "faint", "collapse", "fall" };

    static void ScanPlayerMotions() {
        if (s_motionsScanned) return;
        s_motionsScanned = true;
        var all = new List<string>();
        try {
            var m = MyMotion(); if (m == null) { s_motionsScanned = false; return; }
            var info = via.motion.MotionInfo.REFType.CreateInstance(0).Globalize().As<via.motion.MotionInfo>();
            for (uint i = 0; i < m.getActiveMotionBankCount(); i++) {
                var bank = m.getActiveMotionBank(i); if (bank == null) continue;
                uint bid = bank.BankID;
                uint n = m.getMotionCount(bid);
                for (uint k = 0; k < n; k++) {
                    try {
                        if (!m.getMotionInfoByIndex(bid, k, info)) continue;
                        string name = info.MotionName ?? ""; uint id = info.MotionID; float end = info.MotionEndFrame;
                        all.Add($"{bid}\t{id}\t{end:F0}\t{name}");
                        string low = name.ToLowerInvariant();
                        int rank = Array.FindIndex(DownWords, w => low.Contains(w));
                        if (rank >= 0) s_downCandidates.Add((bid, id, name, end));
                    } catch { }
                }
            }
            // best guesses first: "dead"/"death" before "down"/"fall" and so on
            s_downCandidates.Sort((x, y) => Rank(x.name).CompareTo(Rank(y.name)));
            if (s_downChoice < 0 && s_downCandidates.Count > 0) s_downChoice = 0;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RE2Coop");
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "player_motions.txt"), all);
            API.LogInfo($"[CoopNet] player motions: {all.Count} listed, {s_downCandidates.Count} look like lying down; using {(s_downChoice >= 0 ? s_downCandidates[s_downChoice].name : "none (standing)")}");
            foreach (var c in s_downCandidates) API.LogInfo($"[CoopNet]   down candidate: bank {c.bank} motion {c.id} end {c.end:F0} {c.name}");
        } catch (Exception e) { API.LogInfo("[CoopNet] motion scan failed: " + e.Message); }
    }
    static int Rank(string name) { string low = name.ToLowerInvariant(); int r = Array.FindIndex(DownWords, w => low.Contains(w)); return r < 0 ? 99 : r; }

    static void KnockDown() {
        long now = s_clock.ElapsedMilliseconds;
        s_poseFrozen = false;
        s_poseLogUntil = now + 2500;
        try {
            var t = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer?.Transform;
            if (t != null) { var q = t.Rotation; s_downYawX = q.x; s_downYawY = q.y; s_downYawZ = q.z; s_downYawW = q.w; }
            var l = MyMotion()?.getLayer(0);
            if (l != null) { s_preDownBank = l.MotionBankID; s_preDownMotion = l.MotionID; }
        } catch { }
        Restrict(true);
        if (s_downPose == 1) { ScanPlayerMotions(); PlayDownMotion(); }
    }

    static void PlayDownMotion() {
        if (s_downChoice < 0 || s_downChoice >= s_downCandidates.Count) return;
        var c = s_downCandidates[s_downChoice];
        try {
            var l = MyMotion()?.getLayer(0); if (l == null) return;
            l.changeMotion(c.bank, c.id, 0f); l.Speed = 1f;
            s_poseFreezeAt = s_clock.ElapsedMilliseconds + 100; // then hold once it reaches its end
            API.LogInfo($"[CoopNet] downed: playing {c.name} (bank {c.bank} motion {c.id})");
        } catch (Exception e) { API.LogInfo("[CoopNet] down motion failed: " + e.Message); }
    }

    static void UpdateDownPose(long now) {
        if (now < s_poseLogUntil && now >= s_nextPoseLog) {
            s_nextPoseLog = now + 200;
            try { var l = MyMotion()?.getLayer(0); if (l != null) API.LogInfo($"[CoopNet] downed pose: bank {l.MotionBankID} motion {l.MotionID} frame {l.Frame:F0} speed {l.Speed:F2}"); } catch { }
        }
        try { // keep facing where you fell
            var t = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer?.Transform;
            if (t != null) { var q = t.Rotation; if (MathF.Abs(q.y - s_downYawY) + MathF.Abs(q.w - s_downYawW) > 0.001f) { q.x = s_downYawX; q.y = s_downYawY; q.z = s_downYawZ; q.w = s_downYawW; t.Rotation = q; } }
        } catch { }
        if (s_downPose != 1 || s_downChoice < 0 || s_downChoice >= s_downCandidates.Count || now < s_poseFreezeAt) return;
        var c = s_downCandidates[s_downChoice];
        try {
            var l = MyMotion()?.getLayer(0); if (l == null) return;
            if (l.MotionBankID != c.bank || l.MotionID != c.id) { // the game switched it back (idle, stagger): put it back at the end
                l.changeMotion(c.bank, c.id, MathF.Max(0f, c.end - 1f)); l.Speed = 0f; s_poseFrozen = true; return;
            }
            if (!s_poseFrozen && l.Frame >= c.end - 2f) { l.Speed = 0f; s_poseFrozen = true; }
            else if (s_poseFrozen && l.Speed != 0f) l.Speed = 0f;
        } catch { }
    }

    static void UndoDownPose() {
        s_poseFreezeAt = 0;
        bool wasFrozen = s_poseFrozen; s_poseFrozen = false;
        try {
            var l = MyMotion()?.getLayer(0);
            if (l != null) {
                l.Speed = 1f;
                // straight back to standing: an ordinary motion seen before going down (the motion playing at the
                // moment of the lethal hit can be a bite or grab, which left you frozen after a revive)
                if (s_downPose == 1 && wasFrozen) {
                    if (s_calmBank != 0) l.changeMotion(s_calmBank, s_calmMotion, 0f);
                    else if (s_preDownBank != 0) l.changeMotion(s_preDownBank, s_preDownMotion, 0f);
                }
            }
        } catch { }
        Restrict(false);
        try {
            var inv = GetInventory();
            if (inv != null && s_disarmedSlots.Count > 0) inv.equipSlot(s_disarmedSlots[0]);
        } catch { }
        s_disarmedSlots.Clear();
    }

    static void Restrict(bool on) {
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) return;
            s_restrictType ??= app.ropeway.survivor.SurvivorRestrictionCollector.REFType.GetRuntimeType().As<_System.Type>();
            var c = player.getComponent(s_restrictType);
            if (c == null) return;
            var col = (c as IObject).As<app.ropeway.survivor.SurvivorRestrictionCollector>();
            if (on && !s_restricted) {
                s_downRestriction ??= app.ropeway.SurvivorDefine.Restriction.Request.REFType.CreateInstance(0).Globalize();
                var req = s_downRestriction.As<app.ropeway.SurvivorDefine.Restriction.Request>();
                req.Layer = app.ropeway.SurvivorDefine.Restriction.Layer.Debug;
                req.Target = app.ropeway.SurvivorDefine.Restriction.Target.IgnoreGrapple | app.ropeway.SurvivorDefine.Restriction.Target.IgnoreBlow | app.ropeway.SurvivorDefine.Restriction.Target.Invincible;
                col.register(req); col.apply(); s_restricted = true;
                API.LogInfo("[CoopNet] downed: grabs and knockbacks off");
            } else if (!on && s_restricted) {
                col.unregister(app.ropeway.SurvivorDefine.Restriction.Layer.Debug); col.apply(); s_restricted = false;
            }
        } catch (Exception e) { API.LogInfo("[CoopNet] restriction failed: " + e.Message); }
    }

    // P2's body lies down here with the same lying-down animation my own character uses (the body
    // borrowed my animation banks, so the ids are valid), whatever P2's game is playing.
    static bool GhostLieDown(via.motion.Motion motion) {
        ScanPlayerMotions();
        if (s_downChoice < 0 || s_downChoice >= s_downCandidates.Count) return false;
        var c = s_downCandidates[s_downChoice];
        try {
            var l = motion.getLayer(0); if (l == null) return false;
            if (l.MotionBankID != c.bank || l.MotionID != c.id) { if (motion.findMotionBank(c.bank) == null) return false; l.changeMotion(c.bank, c.id, 0f); l.Speed = 1f; }
            else if (l.Frame >= c.end - 2f) { l.Frame = c.end - 1f; l.Speed = 0f; }
            for (uint i = 1; i < motion.getLayerCount(); i++) { var o = motion.getLayer(i); if (o != null) o.Speed = 0f; }
            s_animStatus = "Anim: P2 is down, lying-down pose";
            return true;
        } catch { return false; }
    }

    // When P2 comes back (revived or brought back) their body appears at the new spot, no sliding.
    static long s_snapGhostUntil;
    static void SnapGhostForAWhile() => s_snapGhostUntil = s_clock.ElapsedMilliseconds + 1500;

    static void PartnerDownedChanged(byte state) {
        bool was = s_partnerDowned, wasOut = s_partnerOut;
        if (state == 0 && (was || wasOut)) SnapGhostForAWhile();
        s_partnerDowned = state == 1;
        s_partnerOut = state == 3;
        s_reviveProgress = 0f;
        if (state == 1 && !was) Toast("P2 is down! Get to them and hold E (A) to revive");
        else if (state == 0 && (was || wasOut)) Toast("P2 is back up");
        else if (state == 3) Toast($"P2 is out and watching you. Bring them back with a healing item: {BringBackKeyName} (anywhere) or the Downed menu");
        else if (state == 2) { Toast("P2 didn't make it"); if (s_out) RealDeath("P2 didn't make it either"); }
        if (state == 1 && s_downed) BleedOut("You're both down");
        if (state == 3 && s_downed) RealDeath("You're both out");
    }

    static void RevivedByPartner(float rx, float ry, float rz) {
        if (s_out) { s_reviveCount++; s_reviverX = rx; s_reviverY = ry; s_reviverZ = rz; LeaveOut(true); Toast("P2 brought you back"); return; }
        if (!s_downed) return;
        s_reviveCount++;
        GetUp("revived by P2", true);
        Toast("P2 picked you up");
    }

    // ---------------- out: bled out while the partner is still up ----------------
    // Instead of a game over you're "out": your character is hidden, can't be hurt or grabbed, and is
    // quietly moved along with your partner (so the world around them stays loaded on your PC), while
    // your camera follows their body from behind. Your partner can bring you back at any time by
    // using up one healing item (green herb, mixed herb or first aid spray): F9, or the Downed menu.
    // You come back next to them with a third of your health. If they go down and bleed out too, or
    // die, it's a real game over for both.
    static bool s_spectateEnabled = true, s_out, s_partnerOut, s_bringBackNeedsItem = true, s_camFlip;
    static long s_nextOutWarp;
    static float s_reviverX, s_reviverY, s_reviverZ, s_outX, s_outY, s_outZ, s_outYaw;
    static volatile bool s_bringBackRequested;
    static float s_camDist = 3f, s_camHeight = 1.8f;
    const int VK_F9 = 0x78;
    const string BringBackKeyName = "F9";
    static bool s_f9Down;

    static void GoOut(string why) {
        s_outX = s_localX; s_outY = s_localY; s_outZ = s_localZ; s_outYaw = s_localYaw; // the body stays here for P2
        s_reviverX = s_remoteX; s_reviverY = s_remoteY; s_reviverZ = s_remoteZ;
        s_out = true;
        s_downed = false;
        Disarm();
        RestrictOut(true);
        try { var go = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer; if (go != null) go.DrawSelf = false; } catch { }
        SendEvent(EvDowned, w => w.Write((byte)3));
        Toast(why + ". You're out: watching P2 until they bring you back");
        API.LogInfo("[CoopNet] out (" + why + "), spectating P2");
    }

    static void LeaveOut(bool backInGame) {
        if (!s_out) return;
        s_out = false;
        RestrictOut(false);
        try { var go = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer; if (go != null) go.DrawSelf = true; } catch { }
        if (backInGame) {
            WarpMe(s_reviverX + 1f, s_reviverY, s_reviverZ); // next to whoever brought you back
            try {
                var hp = s_myCondition?.HitPointController;
                if (hp != null) {
                    int target = Math.Max(1, hp.DefaultHitPoint / 3);
                    if (hp.CurrentHitPoint < target) s_myCondition.recoveryHitPoint(target - hp.CurrentHitPoint);
                    hp.Invincible = false;
                }
            } catch { }
            try { var inv = GetInventory(); if (inv != null && s_disarmedSlots.Count > 0) inv.equipSlot(s_disarmedSlots[0]); } catch { }
            s_disarmedSlots.Clear();
            SendEvent(EvDowned, w => w.Write((byte)0));
        }
        API.LogInfo("[CoopNet] back in the game" + (backInGame ? "" : " (to die)"));
    }

    static void WarpMe(float x, float y, float z) {
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) return;
            var c = player.getComponent(app.ropeway.CharacterHandler.REFType.GetRuntimeType().As<_System.Type>());
            if (c != null) (c as IObject).As<app.ropeway.CharacterHandler>().warp(Vec(x, y, z), player.Transform.Rotation);
            else player.Transform.Position = Vec(x, y, z);
        } catch { }
    }

    static ManagedObject s_outRestriction;
    static void RestrictOut(bool on) {
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) return;
            s_restrictType ??= app.ropeway.survivor.SurvivorRestrictionCollector.REFType.GetRuntimeType().As<_System.Type>();
            var c = player.getComponent(s_restrictType); if (c == null) return;
            var col = (c as IObject).As<app.ropeway.survivor.SurvivorRestrictionCollector>();
            if (on) {
                s_outRestriction ??= app.ropeway.SurvivorDefine.Restriction.Request.REFType.CreateInstance(0).Globalize();
                var req = s_outRestriction.As<app.ropeway.SurvivorDefine.Restriction.Request>();
                req.Layer = app.ropeway.SurvivorDefine.Restriction.Layer.Npc;
                req.Target = app.ropeway.SurvivorDefine.Restriction.Target.Hide | app.ropeway.SurvivorDefine.Restriction.Target.Invincible
                    | app.ropeway.SurvivorDefine.Restriction.Target.IgnoreGrapple | app.ropeway.SurvivorDefine.Restriction.Target.IgnoreBlow
                    | app.ropeway.SurvivorDefine.Restriction.Target.DisabledCharacterController;
                col.register(req); col.apply();
            } else { col.unregister(app.ropeway.SurvivorDefine.Restriction.Layer.Npc); col.apply(); }
        } catch (Exception e) { API.LogInfo("[CoopNet] out restriction failed: " + e.Message); }
    }

    static void UpdateOut(long now) {
        if (s_bringBackRequested) { s_bringBackRequested = false; BringPartnerBack(); }
        if (!s_out) return;
        if (s_role == Role.None || !s_remoteHasPlayer) { LeaveOut(true); Toast("P2 left, you're back in"); return; }
        KeepDisarmed(now);
        if (now >= s_nextOutWarp) { s_nextOutWarp = now + 1000; WarpMe(s_remoteX, s_remoteY, s_remoteZ); }
        try { var go = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer; if (go != null && go.DrawSelf) go.DrawSelf = false; } catch { }
    }

    // Follow camera: behind and above P2's body, looking at their shoulders. Written after the game's
    // own camera update (late update) and again just before the scene is locked for rendering.
    [Callback(typeof(LateUpdateBehavior), CallbackType.Post)]
    public static void OnSpectateLate() { if (s_out) PlaceSpectateCamera(); if (s_downed) HoldDownTransform(); }
    [Callback(typeof(BeforeLockSceneRendering), CallbackType.Pre)]
    public static void OnSpectateBeforeRender() { if (s_out) PlaceSpectateCamera(); if (s_downed) HoldDownTransform(); }

    // While down, put facing (and, once landed, position) back after the game's own late update
    // and again right before drawing, so a turn input never shows on screen.
    static void HoldDownTransform() {
        try {
            var t = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer?.Transform;
            if (t == null) return;
            var q = t.Rotation;
            if (q.x != s_downYawX || q.y != s_downYawY || q.z != s_downYawZ || q.w != s_downYawW) { q.x = s_downYawX; q.y = s_downYawY; q.z = s_downYawZ; q.w = s_downYawW; t.Rotation = q; }
            if (s_poseFreezeAt == 0 || s_poseFrozen) {
                var p = t.Position;
                if (p.x != s_downX || p.z != s_downZ) t.Position = Vec(s_downX, s_downY, s_downZ);
            }
        } catch { }
    }

    static void PlaceSpectateCamera() {
        try {
            if (!s_smValid) return;
            var cam = via.SceneManager.MainView?.PrimaryCamera;
            var t = cam?.GameObject?.Transform;
            if (t == null) return;
            float fx = MathF.Sin(s_smYaw), fz = MathF.Cos(s_smYaw);
            float cx = s_smX - fx * s_camDist, cy = s_smY + s_camHeight, cz = s_smZ - fz * s_camDist;
            float lx = s_smX - cx, ly = s_smY + 1.3f - cy, lz = s_smZ - cz;
            if (s_camFlip) { lx = -lx; ly = -ly; lz = -lz; } // in case this camera looks down -Z
            float yaw = MathF.Atan2(lx, lz), pitch = -MathF.Atan2(ly, MathF.Sqrt(lx * lx + lz * lz));
            float cyw = MathF.Cos(yaw * 0.5f), syw = MathF.Sin(yaw * 0.5f), cp = MathF.Cos(pitch * 0.5f), sp = MathF.Sin(pitch * 0.5f);
            t.Position = Vec(cx, cy, cz);
            var q = t.Rotation; // yaw (Y) then pitch (X)
            q.w = cyw * cp; q.x = cyw * sp; q.y = syw * cp; q.z = -syw * sp;
            t.Rotation = q;
        } catch { }
    }

    static readonly string[] HealOrder = { "green herb", "mixed herb", "herb", "first aid" };
    static void BringPartnerBack() {
        if (!s_partnerOut) { Toast("P2 isn't out"); return; }
        if (s_downed || s_out) return;
        if (s_bringBackNeedsItem) {
            var inv = GetInventory(); if (inv == null) return;
            int best = -1, bestRank = 99; string bestName = null;
            var slots = inv.Slots;
            for (int i = 0; i < slots.Count; i++) {
                var sl = slots[i]; if (sl == null || sl.IsBlank || sl.IsWeapon) continue;
                string n = SlotName(sl), low = n.ToLowerInvariant();
                if (low.Contains("red herb") || low.Contains("blue herb")) continue; // those don't heal on their own
                int r = Array.FindIndex(HealOrder, h => low.Contains(h));
                if (r >= 0 && r < bestRank) { bestRank = r; best = sl.Index; bestName = n; }
            }
            if (best < 0) { Toast("You need a healing item (herb or first aid spray) to bring P2 back"); return; }
            inv.reduceSlot(best, 1);
            Toast($"Used {bestName} to bring P2 back");
        } else Toast("Bringing P2 back");
        s_partnerOut = false;
        SnapGhostForAWhile();
        s_reviveCount++;
        SendEvent(EvRevive, w => { w.Write(s_localX); w.Write(s_localY); w.Write(s_localZ); });
    }

    static bool s_f10Down, s_f11Down;
    static void SummonPartner() {
        float x = s_localX, y = s_localY, z = s_localZ;
        SendEvent(EvSummon, w => { w.Write(x); w.Write(y); w.Write(z); });
        Toast("Asked P2's game to bring them to you");
    }
    static void PollBringBackKey(bool focused) {
        bool f9 = focused && (GetAsyncKeyState(VK_F9) & 0x8000) != 0;
        if (f9 && !s_f9Down && s_partnerOut) BringPartnerBack();
        s_f9Down = f9;
        // F10: go to P2.  F11: bring P2 to me.
        bool f10 = focused && (GetAsyncKeyState(0x79) & 0x8000) != 0, f11 = focused && (GetAsyncKeyState(0x7A) & 0x8000) != 0;
        if (f10 && !s_f10Down && s_role != Role.None && s_remoteHasPlayer && !s_out && !s_downed) RequestTeleport(s_remoteX, s_remoteY, s_remoteZ);
        if (f11 && !s_f11Down && s_role != Role.None && s_remoteHasPlayer) SummonPartner();
        s_f10Down = f10; s_f11Down = f11;
    }

    static void UpdateReviveHold(bool focused, bool padA) {
        long now = s_clock.ElapsedMilliseconds;
        float dt = s_reviveLast == 0 ? 0f : MathF.Min(0.1f, (now - s_reviveLast) / 1000f);
        s_reviveLast = now;
        bool holding = focused && ((GetAsyncKeyState(0x45) & 0x8000) != 0 || padA) && s_tradePrompt && s_reviveDist <= ReviveRange && !s_downed;
        if (!holding) { s_reviveProgress = 0f; return; }
        s_reviveProgress += dt / ReviveHoldSec;
        if (s_reviveProgress >= 1f) {
            s_reviveProgress = 0f;
            s_partnerDowned = false;
            s_reviveCount++;
            SendEvent(EvRevive, w => { w.Write(s_localX); w.Write(s_localY); w.Write(s_localZ); });
            Toast("You picked P2 up");
        }
    }

    static void DrawDownedOverlay(List<string> lines) {
        if (s_out) lines.Add("YOU'RE OUT.  Watching P2 until they bring you back.");
        if (s_partnerOut) lines.Add($"P2 is out.  {BringBackKeyName}: use a healing item to bring them back");
        if (!s_downed) return;
        long left = Math.Max(0, (s_downedUntil - s_clock.ElapsedMilliseconds) / 1000);
        lines.Add($"YOU'RE DOWN.  P2 can pick you up: {left} s");
    }

    static void DrawDownedUI() {
        if (!ImGui.TreeNode("Downed and revive")) return;
        ImGui.Checkbox("Go down instead of dying while P2 is connected", ref s_downedEnabled);
        ImGui.Checkbox("Saves: only the host saves (guest autosaves with them)", ref s_hostOnlySaves);
        ImGui.Checkbox($"Menus don't pause the world while P2 is connected ({s_menuPausesSkipped} skipped)", ref s_noMenuPause);
        ImGui.Checkbox("Live world behind the inventory and map (instead of a still picture)", ref s_liveMenuBackground);
        ImGui.Checkbox("After a load, the guest joins the host if far away", ref s_joinHostAfterLoad);
        ImGui.SliderFloat("Bleed-out time (s)", ref s_bleedOutSec, 15f, 180f, "%.0f");
        ImGui.Text($"Me: {(s_out ? "OUT" : s_downed ? "DOWN" : "up")}   P2: {(s_partnerOut ? "OUT" : s_partnerDowned ? "DOWN" : "up")}   downs {s_downCount}, revives {s_reviveCount}   (hp hooks on: {(s_myHpAddr != 0 ? "yes" : "no")})");
        ImGui.Text("Down pose:"); ImGui.SameLine();
        if (ImGui.RadioButton("on the floor", s_downPose == 1)) s_downPose = 1; ImGui.SameLine();
        if (ImGui.RadioButton("standing", s_downPose == 0)) s_downPose = 0;
        if (s_downCandidates.Count > 0) {
            ImGui.Text($"Lying-down animation: {(s_downChoice >= 0 ? s_downCandidates[s_downChoice].name : "none")}  ({s_downChoice + 1}/{s_downCandidates.Count})");
            if (ImGui.Button("< Prev##dm")) { s_downChoice = (s_downChoice + s_downCandidates.Count - 1) % s_downCandidates.Count; s_replayDown = true; }
            ImGui.SameLine();
            if (ImGui.Button("Next >##dm")) { s_downChoice = (s_downChoice + 1) % s_downCandidates.Count; s_replayDown = true; }
            ImGui.SameLine(); ImGui.Text("(while down, shows it straight away)");
        } else ImGui.Text("Lying-down animation: found the first time you go down");
        ImGui.Checkbox("Bleeding out with P2 still up: watch P2 instead of game over", ref s_spectateEnabled);
        ImGui.Checkbox("Bringing P2 back uses a healing item", ref s_bringBackNeedsItem);
        if (s_partnerOut && ImGui.Button($"Bring P2 back ({BringBackKeyName})")) s_bringBackRequested = true;
        ImGui.SliderFloat("Watch camera distance", ref s_camDist, 1.5f, 6f, "%.1f");
        ImGui.SliderFloat("Watch camera height", ref s_camHeight, 0.5f, 3f, "%.1f");
        ImGui.Checkbox("Watch camera faces the wrong way (flip)", ref s_camFlip);
        if (ImGui.Button("Test: go out now (skip the bleed-out)")) s_testOut = true;
        ImGui.SameLine();
        if (ImGui.Button("Test: go down now")) s_pendingDown = 1;
        ImGui.SameLine();
        if (ImGui.Button("Test: get up")) s_testGetUp = true;
        ImGui.SameLine(); if (ImGui.Button("I'm stuck: free me")) s_freeMeRequested = true;
        ImGui.TreePop();
    }
    static volatile bool s_testGetUp, s_replayDown, s_testOut, s_openTradeBoxRequested;

    // ---------------- menu ----------------
    static void DrawItemsUI() {
        if (!ImGui.TreeNode("Items and ammo (step 5)")) return;
        ImGui.Text("F5: ask P2 for ammo for your gun.  F6: send P2 ammo for their gun.");
        ImGui.Checkbox("Ask before taking gifts (F7 take, F8 send back)", ref s_askBeforeAccept);
        ImGui.Checkbox("Trade prompt: look at P2 up close and press E (or A on a pad)", ref s_tradeEnabled);
        if (ImGui.Button("Open the trade box (item box screen, experimental)")) s_openTradeBoxRequested = true;
        if (s_tradeBoxStatus.Length > 0) ImGui.TextWrapped("Trade box: " + s_tradeBoxStatus);
        if (s_giftOffers.Count > 0) {
            ImGui.Text(GiftOfferLine());
            if (ImGui.Button("Take##gift")) s_giftAnswer = 1; // answered on the game thread
            ImGui.SameLine();
            if (ImGui.Button("Send back##gift")) s_giftAnswer = 2;
        }
        ImGui.Checkbox("Answer ammo requests automatically (up to half your stock)", ref s_autoShareAmmo);
        ImGui.SliderFloat("Hand-over range (m, 0 = anywhere)", ref s_giveRange, 0f, 20f, "%.0f");
        ImGui.Checkbox("Show on-screen messages (turn off if the game crashes when one appears)", ref s_showToasts);
        int mode = (int)s_weaponReward;
        ImGui.Text("When P2 finds a gun, I get:");
        if (ImGui.RadioButton("my character's counterpart gun (Leon/Claire pairs)", mode == 3)) s_weaponReward = WeaponRewardMode.Counterpart;
        if (ImGui.RadioButton("a different gun with the same ammo", mode == 0)) s_weaponReward = WeaponRewardMode.Alternate;
        if (ImGui.RadioButton("the same gun", mode == 1)) s_weaponReward = WeaponRewardMode.Same;
        if (ImGui.RadioButton("nothing", mode == 2)) s_weaponReward = WeaponRewardMode.Off;
        ImGui.Separator();
        ImGui.Text("Give to P2:");
        lock (s_slotViewLock) {
            foreach (var v in s_slotView) {
                if (v.weapon) { if (ImGui.Button($"Give##w{v.index}")) { s_giveCount = 0; s_giveSlotRequest = v.index; } }
                else {
                    if (ImGui.Button($"1##a{v.index}")) { s_giveCount = 1; s_giveSlotRequest = v.index; }
                    ImGui.SameLine();
                    if (ImGui.Button($"Half##h{v.index}")) { s_giveCount = Math.Max(1, v.number / 2); s_giveSlotRequest = v.index; }
                    ImGui.SameLine();
                    if (ImGui.Button($"All##l{v.index}")) { s_giveCount = v.number; s_giveSlotRequest = v.index; }
                }
                ImGui.SameLine();
                ImGui.Text($"{v.name}  x{v.number}");
            }
        }
        ImGui.TreePop();
    }

    // Snapshot of my slots for the menu, refreshed on the game thread twice a second.
    static readonly List<(int index, string name, int number, bool weapon)> s_slotView = new();
    static readonly object s_slotViewLock = new();
    static long s_lastSlotView;
    static void RefreshSlotView(long now) {
        if (now - s_lastSlotView < 500) return;
        s_lastSlotView = now;
        var list = new List<(int, string, int, bool)>();
        try {
            var inv = GetInventory();
            if (inv != null) {
                var slots = inv.Slots;
                for (int i = 0; i < slots.Count; i++) {
                    var s = slots[i];
                    if (s == null || s.IsBlank) continue;
                    list.Add((s.Index, SlotName(s), s.Number, s.IsWeapon));
                }
            }
        } catch { }
        lock (s_slotViewLock) { s_slotView.Clear(); s_slotView.AddRange(list); }
    }

    // Everything above that runs every frame, called from OnUpdate.
    static void UpdateItems(long now) {
        ReadLocalEquip();
        UpdateCharacters(now);
        RefreshSlotView(now);
        int give = s_giveSlotRequest;
        if (give >= 0) { s_giveSlotRequest = -1; if (s_role != Role.None) GiveFromSlot(give, s_giveCount); else Toast("Not connected"); }
        if (s_role == Role.None) return;
        PollHotkeys();
        PumpEvents(now);
        ScanForNewWeapons(now);
    }

    // =====================================================================================
    // Step 6: Leon + Claire. In Leon's campaign the partner plays Claire, in Claire's campaign Leon.
    // =====================================================================================
    // Each game still runs the campaign's own character underneath (same skeleton, same scripts).
    // The partner's game re-dresses its player as the other lead, swaps that lead's guns for their
    // counterparts, and converts ammo it can't use into ammo for its own guns.

    const int Leon = 0, Claire = 1; // SurvivorDefine.SurvivorType PL0000 / PL1000
    static bool s_playAsPartner;     // ticked automatically when joining; the host plays the campaign lead
    static int s_appearanceType = -1, s_appearanceCostume = -1;      // what I look like (sent to the partner)
    static int s_remoteAppearanceType = -1, s_remoteAppearanceCostume = -1;
    static int s_dressedGhostAs = -2;
    static long s_lastSelfDress;
    static ulong s_selfDressedAddr; static int s_selfDressedAs = -1;
    static string s_charStatus = "";

    static int ScenarioCharacter() {
        try {
            var pm = API.GetManagedSingletonT<app.ropeway.PlayerManager>();
            return (int)pm.CurrentPlayerType == 1000 ? Claire : Leon;
        } catch { return Leon; }
    }
    static int MyCharacter() => s_playAsPartner ? 1 - ScenarioCharacter() : ScenarioCharacter();
    static string CharName(int c) => c == Claire ? "Claire" : c == Leon ? "Leon" : "?";

    // Counterpart guns, paired by where each campaign hands them out (same rooms, same puzzles).
    // ratio = how many of the Claire gun's ammo one round of the Leon gun's ammo is worth (guesses, tune in play).
    static readonly (int leon, int claire, float ratio, string label)[] s_gunPairs = {
        (1,  9,  1.0f, "Matilda / SLS 60 (starting handguns)"),
        (2,  3,  1.0f, "M19 / JMB Hp3 (second handguns)"),
        (11, 21, 10f,  "W-870 shotgun / MQ 11 SMG"),
        (31, 42, 1.0f, "Lightning Hawk magnum / GM 79 grenade launcher"),
        (43, 44, 0.5f, "Chemical Flamethrower / Spark Shot (sewer cage puzzle)"),
    };

    static int Counterpart(int weaponType) {
        foreach (var p in s_gunPairs) {
            if (p.leon == weaponType) return p.claire;
            if (p.claire == weaponType) return p.leon;
        }
        return -1;
    }
    static bool IsCharactersGun(int weaponType, int character) {
        foreach (var p in s_gunPairs) if ((character == Leon ? p.leon : p.claire) == weaponType) return true;
        return false;
    }

    // Dress my own player as the character I play, every couple of seconds (area loads reset it).
    static void KeepSelfDressed(long now) {
        if (now - s_lastSelfDress < 2000) return;
        s_lastSelfDress = now;
        try {
            var changer = GetChanger(API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);
            if (changer == null) return;
            int want = MyCharacter();
            int have = (int)changer.SurvivorType; // keeps reporting the campaign lead even after change(), so it can't tell us we're dressed
            ulong addr = (changer as IObject).GetAddress();
            if (s_playAsPartner && !s_dressedLeadForScene && (addr != s_selfDressedAddr || want != s_selfDressedAs)) {
                changer.change((app.ropeway.SurvivorDefine.SurvivorType)want, changer.CurrentCostume);
                s_selfDressedAddr = addr; s_selfDressedAs = want; // once per player object (area loads make a new one)
                s_charStatus = $"Dressed you as {CharName(want)}";
                API.LogInfo("[CoopNet] " + s_charStatus);
            }
            if (!s_playAsPartner) s_selfDressedAddr = 0;
            s_appearanceType = s_playAsPartner ? want : have;
            s_appearanceCostume = (int)changer.CurrentCostume;
        } catch (Exception e) {
            s_charStatus = "Self dress failed: " + e.Message;
        }
    }

    // Partner's body wears whatever the partner says they look like.
    static void KeepGhostDressed() {
        if (s_ghost == null || s_remoteAppearanceType < 0) return;
        int key = s_remoteAppearanceType * 100 + s_remoteAppearanceCostume;
        if (key == s_dressedGhostAs) return;
        try {
            var changer = GetChanger(s_ghost);
            if (changer == null) return;
            changer.change((app.ropeway.SurvivorDefine.SurvivorType)s_remoteAppearanceType,
                           (app.ropeway.SurvivorDefine.Costume)Math.Max(0, s_remoteAppearanceCostume));
            s_dressedGhostAs = key;
            s_ghostStatus = $"Body dressed as {CharName(s_remoteAppearanceType)} (costume {s_remoteAppearanceCostume})";
            API.LogInfo("[CoopNet] " + s_ghostStatus);
        } catch (Exception e) {
            s_dressedGhostAs = key; // don't retry every frame
            s_ghostStatus = "Body dress failed: " + e.Message;
        }
    }

    // If I play the partner and pick up the campaign lead's gun, swap it for my counterpart.
    static bool ConvertFoundGun(app.ropeway.survivor.Inventory inv, int found) {
        if (!s_playAsPartner || s_role == Role.None) return false;
        int me = MyCharacter();
        if (!IsCharactersGun(found, 1 - me)) return false;
        int mine = Counterpart(found);
        if (mine < 0 || HasWeapon(inv, mine)) return false;
        var slot = inv.getSlot((app.ropeway.EquipmentDefine.WeaponType)found, null);
        int loaded = slot?.Number ?? 0;
        if (slot == null || !inv.removeSlot(slot.Index)) return false;
        s_weaponsFromPartner.Add(mine); // so the scan doesn't treat the swap as a second find
        AddWeapon(mine, BulletItemForWeapon(mine), 0);
        ConvertAmmo(BulletItemForWeapon(found), loaded, inv);
        Toast($"{WeaponName(found)} is {CharName(1 - me)}'s gun; you got {WeaponName(mine)}");
        return true;
    }

    // ---------------- ammo conversion ----------------
    // Ammo for the other lead's guns that I pick up becomes ammo for my counterpart guns.
    static readonly Dictionary<int, int> s_expectedAmmo = new(); // gifts I'm about to receive, not pickups

    static void ConvertAmmo(int fromItem, int amount, app.ropeway.survivor.Inventory inv) {
        if (amount <= 0 || fromItem == 0) return;
        if (!ConvertMap().TryGetValue(fromItem, out var c)) { AddItem(fromItem, amount); return; } // my own ammo: give it back as is
        int give = Math.Max(1, (int)MathF.Round(amount * c.ratio));
        int got = AddItem(c.to, give);
        Toast($"{amount} {(app.ropeway.gamemastering.Item.ID)fromItem} became {got} {(app.ropeway.gamemastering.Item.ID)c.to}");
    }

    // ---------------- ammo for my character ----------------
    // (Replaces the old "every other pickup is the partner's" split, 2026-12-15.)
    // Whoever picks up ammo for the OTHER character's gun gets their own counterpart ammo instead:
    // Claire picking up shotgun shells gets SMG rounds, Leon picking up shotgun shells keeps them.
    // Every pickup is converted, not every other one. Ammo that one of my own guns uses is never
    // touched (handgun ammo is used by both leads). Gifts from the partner and the item box are
    // treated the same way: any of the other character's ammo that lands in my inventory is converted.
    static bool s_convertAmmo = true;
    static int s_pickupsConverted;
    static Dictionary<int, (int to, float ratio)> s_convMap;
    static int s_convMapFor = -1;
    static readonly Dictionary<int, int> s_ammoSeen = new();
    static long s_lastPickupScan, s_lastPickupFullScan;
    static _System.Type s_itemPosType;
    static string s_pickupStatus = "";

    // other character's ammo item -> (my ammo item, how many of mine one of theirs is worth)
    static Dictionary<int, (int to, float ratio)> ConvertMap() {
        int me = MyCharacter();
        if (s_convMap != null && s_convMapFor == me && s_convMap.Count > 0) return s_convMap;
        var mine = new HashSet<int>();
        foreach (var p in s_gunPairs) { int b = BulletItemForWeapon(me == Leon ? p.leon : p.claire); if (b != 0) mine.Add(b); }
        var map = new Dictionary<int, (int, float)>();
        foreach (var p in s_gunPairs) {
            int leonAmmo = BulletItemForWeapon(p.leon), claireAmmo = BulletItemForWeapon(p.claire);
            if (leonAmmo == 0 || claireAmmo == 0 || leonAmmo == claireAmmo) continue;
            int theirs = me == Leon ? claireAmmo : leonAmmo, ours = me == Leon ? leonAmmo : claireAmmo;
            float ratio = me == Leon ? 1f / p.ratio : p.ratio;
            if (mine.Contains(theirs) || map.ContainsKey(theirs)) continue; // one of my guns uses it, keep it
            map[theirs] = (ours, ratio);
        }
        s_convMap = map; s_convMapFor = me;
        return map;
    }

    static void ScanPickups(long now) {
        if (!s_convertAmmo || s_role == Role.None) { s_ammoSeen.Clear(); return; }
        if (now - s_lastPickupScan < 250) return;
        s_lastPickupScan = now;
        var inv = GetInventory();
        if (inv == null) { s_ammoSeen.Clear(); return; }
        try {
            var map = ConvertMap();
            foreach (var kv in map) {
                int item = kv.Key;
                int count = CountItem(inv, item);
                int last = s_ammoSeen.TryGetValue(item, out var l) ? l : 0;
                if (count > last) {
                    int picked = count - last;
                    API.LogInfo($"[CoopNet] got {picked} {(app.ropeway.gamemastering.Item.ID)item} ({CharName(1 - MyCharacter())}'s ammo), converting");
                    inv.reduceSlot((app.ropeway.gamemastering.Item.ID)item, picked);
                    ConvertAmmo(item, picked, inv);
                    s_pickupsConverted++;
                    count = CountItem(inv, item);
                }
                s_ammoSeen[item] = count;
            }
            var parts = new List<string>();
            foreach (var kv in map) parts.Add($"{(app.ropeway.gamemastering.Item.ID)kv.Key} -> {(app.ropeway.gamemastering.Item.ID)kv.Value.to}");
            s_pickupStatus = parts.Count == 0 ? "No ammo to convert (weapon table not read yet?)" : "Converting: " + string.Join(", ", parts);
        } catch (Exception e) { s_pickupStatus = "Ammo convert failed: " + e.Message; }
    }

    // Same answer on both PCs for the same placed pickup.
    static uint PickupKey(app.ropeway.item.ItemPositions ip) {
        uint key;
        try { key = ip.MyGuid.mData1; }
        catch { key = 0; }
        if (key == 0) {
            var pos = (ip as IObject).As<via.Component>().GameObject.Transform.Position;
            key = (uint)((int)MathF.Round(pos.x * 10) * 73856093 ^ (int)MathF.Round(pos.y * 10) * 19349663 ^ (int)MathF.Round(pos.z * 10) * 83492791);
        }
        return key;
    }

    // ---------------- world item sync (step 7) ----------------
    // Every item spot in the loaded scene is tracked by its GUID key (same on both PCs). When one
    // player picks something up, the other player's copy disappears too, so loot isn't doubled.
    // Key items (ids from 67 up: sm72+, keys, jewels, parts) are needed in BOTH worlds to progress,
    // so the partner also gets a copy in their inventory. Pickups in areas the partner hasn't loaded
    // yet are remembered and removed when that area loads.
    static bool s_syncPickups = true;
    class WorldItem { public app.ropeway.item.ItemPositions Ip; public int Item, Weapon; public bool HadChild; }
    static readonly Dictionary<uint, WorldItem> s_world = new();
    static readonly HashSet<uint> s_takenByPartner = new();   // remove these when seen
    static readonly HashSet<uint> s_removedForPartner = new(); // I removed it, don't report it back
    static long s_lastWorldScan, s_lastWorldFull;
    static int s_sentTaken, s_gotTaken;
    static string s_worldStatus = "";
    const int FirstKeyItemId = 67;

    static void ScanWorldItems(long now) {
        if (!s_syncPickups || s_role == Role.None) { s_world.Clear(); return; }
        if (now - s_lastWorldScan < 500) return;
        s_lastWorldScan = now;
        try {
            if (now - s_lastWorldFull > 3000) {
                s_lastWorldFull = now;
                s_itemPosType ??= app.ropeway.item.ItemPositions.REFType.GetRuntimeType().As<_System.Type>();
                var found = via.SceneManager.CurrentScene.findComponents(s_itemPosType);
                var alive = new HashSet<uint>();
                foreach (var c in found) {
                    if (c == null) continue;
                    var ip = (c as IObject).As<app.ropeway.item.ItemPositions>();
                    uint key = PickupKey(ip);
                    alive.Add(key);
                    if (!s_world.ContainsKey(key)) {
                        if (BadSpot(key)) continue;
                        bool hc; try { hc = ip.hasChild(); } catch { MarkBadSpot(key); continue; }
                        s_world[key] = new WorldItem { Ip = ip, Item = (int)ip.InitializeItemId, Weapon = (int)ip.InitializeWeaponId, HadChild = hc };
                    }
                    if (s_takenByPartner.Contains(key) && s_world[key].HadChild) RemoveForPartner(key, s_world[key]);
                }
                foreach (var k in new List<uint>(s_world.Keys)) if (!alive.Contains(k)) s_world.Remove(k);
                int on = 0; foreach (var w in s_world.Values) if (w.HadChild) on++;
                s_worldStatus = $"{on} items on the ground in loaded areas";
            }
            var deadWorld = new List<uint>();
            foreach (var kv in s_world) {
                bool has;
                try { has = kv.Value.Ip.hasChild(); } catch { deadWorld.Add(kv.Key); MarkBadSpot(kv.Key); continue; }
                if (kv.Value.HadChild && !has) {
                    if (s_removedForPartner.Remove(kv.Key)) { }               // my own removal for P2
                    else {
                        var w = kv.Value; uint key = kv.Key;
                        SendEvent(EvPickupTaken, bw => { bw.Write(key); bw.Write(w.Item); bw.Write(w.Weapon); });
                        s_sentTaken++;
                        API.LogInfo($"[CoopNet] I picked up {DescribeItem(w.Item, w.Weapon)} (key {key:x8}), told P2");
                    }
                }
                kv.Value.HadChild = has;
            }
            foreach (var k in deadWorld) s_world.Remove(k);
        } catch (Exception e) { s_worldStatus = "World scan failed: " + e.Message; }
    }

    static string DescribeItem(int item, int weapon) =>
        weapon > 0 ? WeaponName(weapon) : ((app.ropeway.gamemastering.Item.ID)item).ToString();

    static void RemoveForPartner(uint key, WorldItem w) {
        s_takenByPartner.Remove(key);
        s_removedForPartner.Add(key);
        try { w.Ip.vanishItemAndSave(); }
        catch { try { w.Ip.requestKillChildren(); } catch (Exception e) { API.LogError("[CoopNet] remove pickup failed: " + e.Message); } }
    }

    static void PartnerTookPickup(uint key, int item, int weapon) {
        s_gotTaken++;
        if (s_world.TryGetValue(key, out var w) && w.HadChild) RemoveForPartner(key, w);
        else s_takenByPartner.Add(key); // not loaded here yet: remove when it appears
        if (weapon <= 0 && item >= FirstKeyItemId) {
            // Key items stay single: P2 holds it, and can pass it over with Give when I need it.
            NotePartnerKey(item, 1);
            Toast($"P2 picked up {DescribeItem(item, weapon)}. Ask them to Give it when you need it");
        } else {
            Toast($"P2 picked up {DescribeItem(item, weapon)}; it's gone from your world too");
        }
    }

    // Key items the partner is holding (as far as I know), so I'm never stranded if they leave.
    static readonly Dictionary<int, int> s_partnerKeys = new();
    static void NotePartnerKey(int item, int delta) {
        int n = (s_partnerKeys.TryGetValue(item, out var c) ? c : 0) + delta;
        if (n <= 0) s_partnerKeys.Remove(item); else s_partnerKeys[item] = n;
    }
    // ---- disconnect fallback: the partner's key items land in my item box ----
    // When P2 leaves (timeout, Bye, or I disconnect), every key item they held is added to my item
    // box so I can carry on solo. The list is kept on disk; when P2 comes back I send it, and their
    // game removes those items from their inventory, so each key item still exists only once.
    static volatile bool s_boxKeysRequested;
    static readonly Dictionary<int, int> s_boxedForPartner = new();
    static string BoxedFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RE2Coop", "boxed_keys.txt");

    static void LoadBoxed() {
        try {
            if (!File.Exists(BoxedFile)) return;
            foreach (var line in File.ReadAllLines(BoxedFile)) {
                var parts = line.Split(' ');
                if (parts.Length == 2 && int.TryParse(parts[0], out int id) && int.TryParse(parts[1], out int n)) s_boxedForPartner[id] = n;
            }
        } catch { }
    }
    static void SaveBoxed() {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(BoxedFile));
            var lines = new List<string>();
            foreach (var kv in s_boxedForPartner) lines.Add($"{kv.Key} {kv.Value}");
            File.WriteAllLines(BoxedFile, lines);
        } catch (Exception e) { API.LogError("[CoopNet] couldn't save boxed key list: " + e.Message); }
    }

    // The item box is ItemLockerManager's save data: a fixed list of ItemData slots (blank = empty).
    // (InventoryManager.addStock, tried first, turned out to add to the *inventory*.)
    static REFrameworkNET.Collections.IList<app.ropeway.gamemastering.InventoryManager.ItemData> ItemBoxList() {
        try {
            var lm = API.GetManagedSingletonT<app.ropeway.gamemastering.ItemLockerManager>();
            var items = lm?.gameSaveData?.SaveData?.Items;
            if (items != null && items.Count > 0) return items;
        } catch { }
        try { // fallback: a box in the scene
            var t = app.ropeway.gimmick.action.GimmickItemLockerControl.REFType.GetRuntimeType().As<_System.Type>();
            foreach (var c in via.SceneManager.CurrentScene.findComponents(t)) {
                var box = (c as IObject).As<app.ropeway.gimmick.action.GimmickItemLockerControl>();
                var items = box?.StorageItems;
                if (items != null && items.Count > 0) return items;
            }
        } catch { }
        return null;
    }

    static int ItemBoxCount(int item) {
        var items = ItemBoxList();
        if (items == null) return 0;
        int n = 0;
        for (int i = 0; i < items.Count; i++) {
            var d = items[i];
            if (d == null || d.isBlank()) continue;
            var di = d.DefaultItem;
            if (di != null && (int)di.ItemId == item) n += di.Count;
        }
        return n;
    }

    static bool PutInItemBox(int item, int count) {
        var items = ItemBoxList();
        if (items == null) { API.LogError("[CoopNet] item box list not found"); return false; }
        int before = ItemBoxCount(item);
        for (int i = 0; i < items.Count; i++) {
            var d = items[i];
            if (d == null || !d.isBlank()) continue;
            d.setItem((app.ropeway.gamemastering.Item.ID)item, count);
            bool ok = ItemBoxCount(item) > before;
            API.LogInfo($"[CoopNet] item box slot {i}: {DescribeItem(item, 0)} x{count} {(ok ? "added" : "NOT added")}");
            return ok;
        }
        API.LogError("[CoopNet] item box is full");
        return false;
    }

    static int TakeFromItemBox(int item, int count) {
        var items = ItemBoxList();
        if (items == null) return 0;
        int taken = 0;
        for (int i = 0; i < items.Count && taken < count; i++) {
            var d = items[i];
            if (d == null || d.isBlank()) continue;
            var di = d.DefaultItem;
            if (di == null || (int)di.ItemId != item) continue;
            int here = di.Count, use = Math.Min(here, count - taken);
            if (use >= here) d.setBlank(); else di.Count = here - use;
            taken += use;
        }
        return taken;
    }

    static void BoxPartnerKeys() {
        if (s_partnerKeys.Count == 0) return;
        var names = new List<string>();
        foreach (var kv in new Dictionary<int, int>(s_partnerKeys)) {
            if (PutInItemBox(kv.Key, kv.Value)) {
                s_boxedForPartner[kv.Key] = (s_boxedForPartner.TryGetValue(kv.Key, out var c) ? c : 0) + kv.Value;
                s_partnerKeys.Remove(kv.Key);
                names.Add(DescribeItem(kv.Key, 0));
            } else if (AddItem(kv.Key, kv.Value) > 0) { // last resort: straight into my inventory
                s_boxedForPartner[kv.Key] = (s_boxedForPartner.TryGetValue(kv.Key, out var c2) ? c2 : 0) + kv.Value;
                s_partnerKeys.Remove(kv.Key);
                names.Add(DescribeItem(kv.Key, 0) + " (inventory)");
            }
        }
        SaveBoxed();
        if (names.Count > 0) Toast("P2 left. Their key items are in your item box: " + string.Join(", ", names));
    }

    // P2 is back: hand their key items back to them, taken from wherever they are now (my
    // inventory first, then my item box). Key items only; healing items, guns and ammo stay with me.
    static void SendBoxedKeys() {
        if (s_boxedForPartner.Count == 0) return;
        var inv = GetInventory();
        var im = API.GetManagedSingletonT<app.ropeway.gamemastering.InventoryManager>();
        var back = new Dictionary<int, int>();
        foreach (var kv in new Dictionary<int, int>(s_boxedForPartner)) {
            int left = kv.Value, taken = 0;
            try {
                int inInv = inv == null ? 0 : CountItem(inv, kv.Key);
                int fromInv = Math.Min(inInv, left);
                if (fromInv > 0) { inv.reduceSlot((app.ropeway.gamemastering.Item.ID)kv.Key, fromInv); taken += fromInv; left -= fromInv; }
                if (left > 0 && im != null) {
                    int fromBox = TakeFromItemBox(kv.Key, left);
                    if (fromBox > 0) { taken += Math.Min(fromBox, left); left -= Math.Min(fromBox, left); }
                }
            } catch (Exception e) { API.LogError("[CoopNet] taking back key item failed: " + e.Message); }
            if (taken > 0) back[kv.Key] = taken;
            else API.LogInfo($"[CoopNet] {DescribeItem(kv.Key, 0)} for P2 wasn't found (used up?)");
        }
        s_boxedForPartner.Clear();
        SaveBoxed();
        if (back.Count == 0) return;
        SendEvent(EvKeysBoxed, w => { w.Write(back.Count); foreach (var kv in back) { w.Write(kv.Key); w.Write(kv.Value); } },
                  () => s_failed.Enqueue(() => { foreach (var kv in back) AddItem(kv.Key, kv.Value); Toast("Couldn't hand P2's key items back, kept them"); }));
        foreach (var kv in back) NotePartnerKey(kv.Key, kv.Value);
        var names = new List<string>(); foreach (var kv in back) names.Add(DescribeItem(kv.Key, 0));
        Toast("P2 is back. Handed their key items back: " + string.Join(", ", names));
    }

    // My key items come back after I was away. If my game still has its own copy (e.g. I only
    // timed out and never lost them), I keep just one.
    static void TakeBackMyKeys(Dictionary<int, int> list) {
        var inv = GetInventory();
        var names = new List<string>();
        foreach (var kv in list) {
            int have = inv == null ? 0 : CountItem(inv, kv.Key);
            int add = Math.Max(0, kv.Value - have);
            if (add > 0) AddItem(kv.Key, add);
            NotePartnerKey(kv.Key, -kv.Value);
            names.Add(DescribeItem(kv.Key, 0));
        }
        Toast("Welcome back. P2 handed back your key items: " + string.Join(", ", names));
    }

    // Solo test: act as if P2 picked up the item spot nearest to me.
    static volatile bool s_fakeTakeRequested;
    static void FakePartnerTakeNearest() {
        uint best = 0; float bestD = float.MaxValue; WorldItem bw = null;
        foreach (var kv in s_world) {
            if (!kv.Value.HadChild) continue;
            try {
                var p = (kv.Value.Ip as IObject).As<via.Component>().GameObject.Transform.Position;
                float dx = p.x - s_localX, dz = p.z - s_localZ, d = dx * dx + dz * dz;
                if (d < bestD) { bestD = d; best = kv.Key; bw = kv.Value; }
            } catch { }
        }
        if (bw == null) { Toast("No item on the ground nearby (connect first so items are tracked)"); return; }
        API.LogInfo($"[CoopNet] test: pretending P2 took {DescribeItem(bw.Item, bw.Weapon)} {MathF.Sqrt(bestD):F1} m away");
        PartnerTookPickup(best, bw.Item, bw.Weapon);
    }

    static void DrawWorldUI() {
        if (!ImGui.TreeNode("World items (step 7)")) return;
        ImGui.Checkbox("Sync pickups: what one player takes disappears for the other (key items too: share them with Give)", ref s_syncPickups);
        ImGui.Text($"{s_worldStatus}.  Told P2 about {s_sentTaken} pickups, P2 told me about {s_gotTaken}.  Waiting to remove: {s_takenByPartner.Count}");
        if (ImGui.Button("Test: pretend P2 took the nearest item")) s_fakeTakeRequested = true;
        ImGui.Text(s_partnerKeys.Count == 0 ? "P2 holds no key items." :
            "P2 holds: " + string.Join(", ", System.Linq.Enumerable.Select(s_partnerKeys, kv => $"{DescribeItem(kv.Key, 0)} x{kv.Value}")));
        ImGui.Text("If P2 leaves, their key items go to your item box automatically.");
        if (s_boxedForPartner.Count > 0) ImGui.Text($"Boxed for P2 while they were away: {s_boxedForPartner.Count} kinds (handed back when they reconnect)");
        ImGui.TreePop();
    }

    // ---------------- story / trigger flags (step 8) ----------------
    // RE2's event triggers (enemies bursting in, lickers, window zombies, Mr. X, doors and cutscenes)
    // are driven by flags in GlobalUserDataManager: a trigger sets a flag, and spawners such as
    // EnemySpawnController wait for flags (their On/Off CheckFlag). So whoever trips a trigger, host
    // or guest, the flag change is sent to the other game and set there too, and the same trigger
    // fires in both worlds. Flags are idempotent, so a trigger both players trip is still one event.
    static bool s_syncFlags = true;
    static bool s_flagHookOk;
    static volatile bool s_unloaded;
    static MethodHook s_flagHook;
    [ThreadStatic] static bool s_applyingRemoteFlag;
    static readonly Dictionary<Guid, bool> s_flagsSent = new();
    static readonly List<string> s_flagLog = new();
    static readonly List<(Guid g, bool v)> s_recentFlags = new(); // my own recent flag changes, newest last
    static volatile int s_replayFlagIndex = -1;
    static string s_flagTestStatus = "";
    static readonly object s_flagLogLock = new();
    static int s_flagsOut, s_flagsIn;

    static MethodHook.PreHookDelegate s_flagDelegate;
    static void InstallFlagHook() {
        try {
            foreach (var m in app.ropeway.gamemastering.GlobalUserDataManager.REFType.GetMethods()) {
                if (m.Name != "setFlag") continue;
                var ps = m.GetParameters();
                if (ps.Count != 2 || !ps[0].Type.FullName.Contains("Guid")) continue;
                s_flagHook = m.AddHook(false);
                s_flagDelegate = OnSetFlag;
                s_flagHook.AddPre(s_flagDelegate);
                s_flagHookOk = true;
                API.LogInfo("[CoopNet] flag hook installed on setFlag(Guid, bool)");
                return;
            }
            API.LogError("[CoopNet] setFlag(Guid, bool) not found; story flag sync is off");
        } catch (Exception e) { API.LogError("[CoopNet] flag hook failed: " + e.Message); }
    }

    static PreHookResult OnSetFlag(Span<ulong> args) {
        try {
            if (s_unloaded || !s_syncFlags || s_applyingRemoteFlag || s_role == Role.None || args.Length < 4) return PreHookResult.Continue;
            if (!ManagedObject.IsManagedObject(args[1])) return PreHookResult.Continue; // unexpected layout: don't touch memory
            if (args[2] == 0) return PreHookResult.Continue;
            var bytes = new byte[16];
            System.Runtime.InteropServices.Marshal.Copy(new IntPtr((long)args[2]), bytes, 0, 16);
            var g = new Guid(bytes);
            bool v = (args[3] & 0xFF) != 0;
            lock (s_flagsSent) {
                if (s_flagsSent.TryGetValue(g, out var last) && last == v) return PreHookResult.Continue;
                s_flagsSent[g] = v;
            }
            s_flagsOut++;
            LogFlag($"me   {g} = {v}");
            lock (s_flagLogLock) { s_recentFlags.Add((g, v)); if (s_recentFlags.Count > 8) s_recentFlags.RemoveAt(0); }
            SendEvent(EvFlag, w => { w.Write(g.ToByteArray()); w.Write(v); });
        } catch { }
        return PreHookResult.Continue;
    }

    static void ApplyRemoteFlag(Guid g, bool v) {
        s_flagsIn++;
        LogFlag($"P2   {g} = {v}");
        if (!s_syncFlags) return;
        try {
            var gm = API.GetManagedSingletonT<app.ropeway.gamemastering.GlobalUserDataManager>();
            if (gm == null) return;
            lock (s_flagsSent) s_flagsSent[g] = v; // don't echo it back
            s_applyingRemoteFlag = true;
            gm.setFlag(_System.Guid.Parse(g.ToString()), v);
        } catch (Exception e) { API.LogError("[CoopNet] set remote flag failed: " + e.Message); }
        finally { s_applyingRemoteFlag = false; }
    }

    static void LogFlag(string line) {
        API.LogInfo("[CoopNet] flag " + line);
        lock (s_flagLogLock) { s_flagLog.Add(line); if (s_flagLog.Count > 8) s_flagLog.RemoveAt(0); }
    }

    static bool? ReadFlag(Guid g) {
        try {
            var gm = API.GetManagedSingletonT<app.ropeway.gamemastering.GlobalUserDataManager>();
            return gm?.isOnBoolFlag(_System.Guid.Parse(g.ToString()));
        } catch { return null; }
    }

    // One-click test of the receiving side: undo one of my recent flags locally (without telling
    // anyone), then run it through exactly the code a partner's flag goes through, and read it back.
    static void ReplayFlagAsPartner() {
        int i = s_replayFlagIndex; s_replayFlagIndex = -1;
        (Guid g, bool v) f;
        lock (s_flagLogLock) { if (i < 0 || i >= s_recentFlags.Count) return; f = s_recentFlags[i]; }
        try {
            var gm = API.GetManagedSingletonT<app.ropeway.gamemastering.GlobalUserDataManager>();
            s_applyingRemoteFlag = true;
            gm.setFlag(_System.Guid.Parse(f.g.ToString()), !f.v);
        } catch (Exception e) { s_flagTestStatus = "Undo failed: " + e.Message; return; }
        finally { s_applyingRemoteFlag = false; }
        bool? undone = ReadFlag(f.g);
        ApplyRemoteFlag(f.g, f.v);
        bool? after = ReadFlag(f.g);
        bool pass = after == f.v;
        s_flagTestStatus = $"{(pass ? "PASS" : "FAIL")}: undone to {Show(undone)}, after P2's flag {Show(after)} (expected {f.v})";
        API.LogInfo("[CoopNet] flag test " + s_flagTestStatus);
        static string Show(bool? b) => b == null ? "?" : b.Value.ToString();
    }

    static void DrawFlagUI() {
        if (!ImGui.TreeNode("Story triggers (step 8)")) return;
        ImGui.Checkbox("Sync story/trigger flags (enemy spawns, events) both ways", ref s_syncFlags);
        ImGui.Text(s_flagHookOk ? $"Hook OK.  Sent {s_flagsOut}, received {s_flagsIn}" : "Hook not installed (see log)");
        lock (s_flagLogLock) foreach (var l in s_flagLog) ImGui.Text(l);
        ImGui.Separator();
        ImGui.TextWrapped("Test: do anything that changes the story (open a door, pick up a key item, read a file). "
                        + "Your flag shows below. Press Replay on it: the mod undoes it on your side, then applies it the way a partner's flag arrives, and reads it back.");
        lock (s_flagLogLock) {
            for (int i = s_recentFlags.Count - 1; i >= 0; i--) {
                var (g, v) = s_recentFlags[i];
                if (ImGui.Button($"Replay as P2##fl{i}")) s_replayFlagIndex = i;
                ImGui.SameLine(); ImGui.Text($"{g.ToString().Substring(0, 8)}... = {v}");
            }
        }
        if (s_flagTestStatus.Length > 0) ImGui.TextWrapped(s_flagTestStatus);
        ImGui.TreePop();
    }

    // ---------------- test tools (debug) ----------------
    // For solo testing where nothing is lying around: put items in the inventory or item box,
    // drop a pickup in front of me, or pretend P2 picked something up.
    static bool s_showTestTools;
    static int s_testItemId = 0, s_testCount = 10;
    static volatile int s_testAction; // 1 inventory, 2 box, 3 spawn, 4 shells, 5 P2 holds
    static string s_testStatus = "";

    static void RunTestAction() {
        int act = s_testAction; s_testAction = 0;
        try {
            switch (act) {
                case 1: { int got = AddItem(s_testItemId, s_testCount); s_testStatus = $"Added {got} x {DescribeItem(s_testItemId, 0)} to inventory"; break; }
                case 2: s_testStatus = PutInItemBox(s_testItemId, s_testCount) ? $"Put {DescribeItem(s_testItemId, 0)} x{s_testCount} in the item box" : "Item box add failed (see log)"; break;
                case 3: s_testStatus = SpawnPickup(s_testItemId, s_testCount); break;
                case 4: { int shells = BulletItemForWeapon(11); s_testStatus = shells == 0 ? "Couldn't find the shotgun shell item" : SpawnPickup(shells, 5); break; }
                case 6: ScanItemNames(); break;
                case 7: { // what picking up the other character's ammo does, without a world object
                    int shells = BulletItemForWeapon(MyCharacter() == Claire ? 11 : 21);
                    var inv = GetInventory();
                    if (shells == 0 || inv == null) { s_testStatus = "No shotgun shell item or no inventory"; break; }
                    int got = AddItem(shells, 5);
                    if (got <= 0) { s_testStatus = "No room for shells"; break; }
                    inv.reduceSlot((app.ropeway.gamemastering.Item.ID)shells, got);
                    ConvertAmmo(shells, got, inv);
                    s_pickupsConverted++;
                    s_testStatus = $"Simulated picking up {got} of {CharName(1 - MyCharacter())}'s ammo";
                    break;
                }
                case 5: NotePartnerKey(s_testItemId, 1); s_testStatus = $"P2 now 'holds' {DescribeItem(s_testItemId, 0)} (for the disconnect test)"; break;
            }
        } catch (Exception e) { s_testStatus = "Test action failed: " + e.Message; }
        API.LogInfo("[CoopNet] test: " + s_testStatus);
    }

    // Put a pickup in front of me. First choice: an existing pickup of that item somewhere in the
    // loaded areas, moved here (always works). Otherwise: re-use an empty item spot with a fresh
    // GUID (the game skips spots it remembers as already picked up) and ask it to create the item.
    static string SpawnPickup(int item, int count) {
        s_itemPosType ??= app.ropeway.item.ItemPositions.REFType.GetRuntimeType().As<_System.Type>();
        var found = via.SceneManager.CurrentScene.findComponents(s_itemPosType);
        app.ropeway.item.ItemPositions same = null, empty = null;
        float bestD = float.MaxValue;
        foreach (var c in found) {
            if (c == null) continue;
            var ip = (c as IObject).As<app.ropeway.item.ItemPositions>();
            bool has; try { has = ip.hasChild(); } catch { continue; }
            if (has && (int)ip.InitializeItemId == item && (int)ip.InitializeWeaponId <= 0) {
                var p = (c as IObject).As<via.Component>().GameObject.Transform.Position;
                float dx = p.x - s_localX, dz = p.z - s_localZ, d = dx * dx + dz * dz;
                if (d > 4f && d < bestD) { bestD = d; same = ip; } // skip ones already at my feet
            } else if (!has && empty == null) empty = ip;
        }
        float fx = MathF.Sin(s_localYaw), fz = MathF.Cos(s_localYaw);
        var here = Vec(s_localX + fx, s_localY + 0.05f, s_localZ + fz);
        s_lastWorldFull = 0; s_lastPickupFullScan = 0; // let the trackers see it straight away
        if (same != null) {
            // The visible box is a separate child object created at load: move it too.
            var go = (same as IObject).As<via.Component>().GameObject;
            var child = same.getChild();
            go.Transform.Position = here;
            if (child != null) child.Transform.Position = here;
            try { same.updateLocation(); } catch { }
            API.LogInfo($"[CoopNet] moved pickup spot{(child != null ? " and its item object" : " (no item object found)")}");
            return $"Brought a {DescribeItem(item, 0)} pickup from {MathF.Sqrt(bestD):F0} m away to you";
        }
        if (empty == null) return "No pickup of that item and no empty item spot in the loaded areas";
        (empty as IObject).As<via.Component>().GameObject.Transform.Position = here;
        try { empty.getNewGuid(); } catch { }
        empty.InitializeWeaponId = (app.ropeway.EquipmentDefine.WeaponType)0;
        empty.InitializeItemId = (app.ropeway.gamemastering.Item.ID)item;
        empty.InitializeCount = count;
        empty.createInitializeItem();
        return empty.hasChild() ? $"Created {DescribeItem(item, 0)} x{count} in front of you" : $"No {DescribeItem(item, 0)} pickup nearby to bring, and the game wouldn't create one (see log)";
    }

    // Real item names, read from the game: write each id into an empty item box slot, ask for its
    // name, then blank the slot again. Cut items ("#Rejected#") and empty names are skipped.
    static readonly List<(int id, string name)> s_itemNames = new();
    static int s_itemPick = -1;
    static void ScanItemNames() {
        s_itemNames.Clear();
        var items = ItemBoxList();
        if (items == null) { s_testStatus = "Item box not found"; return; }
        app.ropeway.gamemastering.InventoryManager.ItemData scratch = null;
        for (int i = 0; i < items.Count; i++) if (items[i] != null && items[i].isBlank()) { scratch = items[i]; break; }
        if (scratch == null) { s_testStatus = "Needs one empty item box slot"; return; }
        try {
            for (int id = 1; id < 297; id++) {
                string name;
                try { scratch.setItem((app.ropeway.gamemastering.Item.ID)id, 1); name = scratch.getName(); } catch { continue; }
                if (string.IsNullOrWhiteSpace(name) || name.Contains("Rejected") || name.StartsWith("ITEM_NAME")) continue;
                s_itemNames.Add((id, name));
            }
        } finally { scratch.setBlank(); }
        s_testStatus = $"Found {s_itemNames.Count} real items";
    }

    static void DrawTestToolsUI() {
        ImGui.Checkbox("Show test tools (debug)", ref s_showTestTools);
        if (!s_showTestTools) return;
        ImGui.Indent();
        if (ImGui.Button("Load item names")) s_testAction = 6;
        if (s_itemNames.Count > 0) {
            ImGui.SameLine();
            string cur = s_itemPick >= 0 && s_itemPick < s_itemNames.Count ? $"{s_itemNames[s_itemPick].name} ({s_itemNames[s_itemPick].id})" : "pick an item";
            if (ImGui.BeginCombo("##items", cur)) {
                for (int i = 0; i < s_itemNames.Count; i++) {
                    var (id, name) = s_itemNames[i];
                    if (ImGui.Selectable($"{name}  ({id}{(id >= FirstKeyItemId ? ", key" : "")})##it{i}", i == s_itemPick)) { s_itemPick = i; s_testItemId = id; }
                }
                ImGui.EndCombo();
            }
        }
        ImGui.InputInt("Item id", ref s_testItemId);
        ImGui.SameLine(); ImGui.Text(s_testItemId > 0 ? $"= {DescribeItem(s_testItemId, 0)}{(s_testItemId >= FirstKeyItemId ? " (key item range)" : "")}" : "");
        ImGui.InputInt("Count", ref s_testCount);
        if (ImGui.Button("Add to inventory")) s_testAction = 1;
        ImGui.SameLine(); if (ImGui.Button("Add to item box")) s_testAction = 2;
        // "Drop in front of me" (action 3) is hidden for the same reason.
        // "Drop shells in front of me" (action 4) is hidden: moved boxes ended up floating ~20 m away and couldn't be picked up.
        if (ImGui.Button("Simulate picking up the other character's ammo")) s_testAction = 7;
        if (ImGui.Button("Pretend P2 picked up this item (key item test)")) s_testAction = 5;
        ImGui.TextWrapped("Ids: 1-39 are ammo-type items, 40-66 healing and crafting, 67 and up key items (names show as the game's internal codes until added).");
        if (s_testStatus.Length > 0) ImGui.TextWrapped(s_testStatus);
        ImGui.Unindent();
    }

    // ---------------- enemy sync (step 9) ----------------
    // Both games run their own enemies; this keeps them in step:
    // - Identity: EnemyController.ContextGUID, which comes from the level data, so the same zombie has
    //   the same id on both PCs. Enemies without a match are left alone.
    // - Health: "lowest wins". Each side sends the HP it sees; if the partner's is lower, the
    //   difference is applied here as damage, so either player's shots count and deaths play normally.
    // - Position: the player nearer to an enemy owns it (ties go to the host). The owner sends where
    //   it is; the other side snaps it there when it drifts more than 1.5 m.
    // Known gap: each game's zombies still pick their targets from that game's own player.
    static bool s_syncEnemies = true;
    struct EnemyNet { public Guid Id; public bool Owned; public float X, Y, Z, Yaw; public int Hp, Kind; public LayerState Anim; }
    class LocalEnemy { public app.ropeway.EnemyController Ctrl; public via.GameObject Go; public app.ropeway.EnemyHitPointController Hp; public int Kind; public app.ropeway.EnemyHateController Hate; public long PartnerOwnsUntil; public bool ChasingGhost; public long NextTargetPush, LogTargetAt; public ulong SensorAddr; public bool Puppet, KilledByPartner, Mine; }
    static readonly Dictionary<Guid, LocalEnemy> s_enemies = new();
    static readonly object s_enemyInLock = new();
    static List<EnemyNet> s_enemyIn;
    static long s_lastEnemyScan, s_lastEnemySend;
    static int s_enemyDamageApplied, s_enemySnaps, s_enemyMatched, s_enemyPacketsIn;
    static _System.Type s_enemyType, s_hateType, s_sensorType;
    static bool s_puppetEnemies = true;
    static int s_puppetMotions, s_puppetCount;
    static readonly Dictionary<ulong, LocalEnemy> s_bySensor = new();
    static readonly object s_sensorLock = new();
    static int s_ghostSightings;
    static readonly Dictionary<Guid, Guid> s_enemyAlias = new(); // partner's id -> my id, for enemies spawned mid-game
    static bool s_enemiesTargetGhost = true;
    static int s_aliasMade, s_ghostTargets;
    static string s_enemyStatus = "";

    static Guid ToGuid(_System.Guid g) { try { return Guid.Parse(g.ToString()); } catch { return Guid.Empty; } }

    static void ScanEnemies() {
        s_enemyType ??= app.ropeway.EnemyController.REFType.GetRuntimeType().As<_System.Type>();
        var found = via.SceneManager.CurrentScene.findComponents(s_enemyType);
        var alive = new HashSet<Guid>();
        foreach (var c in found) {
            if (c == null) continue;
            try {
                var ec = (c as IObject).As<app.ropeway.EnemyController>();
                var id = ToGuid(ec.ContextGUID);
                if (id == Guid.Empty) continue;
                alive.Add(id);
                if (!s_enemies.ContainsKey(id)) {
                    int kind = -1; try { kind = (int)ec.KindID; } catch { }
                    app.ropeway.EnemyHateController hate = null;
                    try {
                        s_hateType ??= app.ropeway.EnemyHateController.REFType.GetRuntimeType().As<_System.Type>();
                        var hc = c.GameObject.getComponent(s_hateType);
                        if (hc != null) hate = (hc as IObject).As<app.ropeway.EnemyHateController>();
                    } catch { }
                    ulong sensorAddr = 0;
                    try {
                        s_sensorType ??= app.ropeway.enemy.sensor.EnemySensor.REFType.GetRuntimeType().As<_System.Type>();
                        var sc = c.GameObject.getComponent(s_sensorType);
                        if (sc != null) sensorAddr = (sc as IObject).GetAddress();
                    } catch { }
                    var nle = new LocalEnemy { Ctrl = ec, Go = c.GameObject, Hp = ec.HitPoint, Kind = kind, Hate = hate, SensorAddr = sensorAddr };
                    s_enemies[id] = nle;
                    if (sensorAddr != 0) lock (s_sensorLock) s_bySensor[sensorAddr] = nle;
                }
            } catch { }
        }
        foreach (var k in new List<Guid>(s_enemies.Keys)) if (!alive.Contains(k)) s_enemies.Remove(k);
        foreach (var kv in new Dictionary<Guid, Guid>(s_enemyAlias)) if (!alive.Contains(kv.Value)) s_enemyAlias.Remove(kv.Key);
        lock (s_sensorLock) { s_bySensor.Clear(); foreach (var le in s_enemies.Values) if (le.SensorAddr != 0) s_bySensor[le.SensorAddr] = le; }
    }

    static bool IOwn(float ex, float ez) {
        if (!s_remoteHasPlayer) return true;
        if ((s_downed || s_out) && !s_partnerDowned) return false; // a downed player isn't a target; the partner's game runs the fight
        if ((s_partnerDowned || s_partnerOut) && !s_downed) return true;
        float dm = (ex - s_localX) * (ex - s_localX) + (ez - s_localZ) * (ez - s_localZ);
        float dp = (ex - s_remoteX) * (ex - s_remoteX) + (ez - s_remoteZ) * (ez - s_remoteZ);
        return dm < dp || (dm == dp && s_role == Role.Host);
    }

    // Ownership that doesn't flip back and forth: the owner keeps a zombie until the other player is
    // clearly (1.5 m) nearer, and if both games claim one, the host keeps it. A zombie that changed
    // hands mid-attack ran a different attack on each screen.
    static bool IOwnSticky(LocalEnemy le, float ex, float ez) {
        if (!s_remoteHasPlayer) { le.Mine = true; return true; }
        if ((s_downed || s_out) && !s_partnerDowned) { le.Mine = false; return false; }
        if ((s_partnerDowned || s_partnerOut) && !s_downed) { le.Mine = true; return true; }
        float dm = MathF.Sqrt((ex - s_localX) * (ex - s_localX) + (ez - s_localZ) * (ez - s_localZ));
        float dp = MathF.Sqrt((ex - s_remoteX) * (ex - s_remoteX) + (ez - s_remoteZ) * (ez - s_remoteZ));
        bool partnerClaims = s_clock.ElapsedMilliseconds < le.PartnerOwnsUntil;
        const float margin = 1.5f;
        if (le.Mine) {
            if (dp + margin < dm) le.Mine = false;                       // P2 is clearly nearer now
            else if (partnerClaims && s_role == Role.Guest) le.Mine = false; // both claim: the host keeps it
        } else {
            if (!partnerClaims) le.Mine = dm <= dp;                      // nobody has it: nearest takes it
            else if (dm + margin < dp && s_role == Role.Host) le.Mine = true;
        }
        return le.Mine;
    }

    static void UpdateEnemies(long now) {
        if (!s_syncEnemies || s_role == Role.None) {
            foreach (var le in s_enemies.Values) if (le.Puppet) ReleasePuppet(le);
            s_enemies.Clear(); return;
        }
        try {
            if (now - s_lastEnemyScan > 1000) { s_lastEnemyScan = now; ScanEnemies(); }
            List<EnemyNet> incoming;
            lock (s_enemyInLock) { incoming = s_enemyIn; s_enemyIn = null; }
            if (incoming != null) ApplyEnemies(incoming);
            if (now - s_lastEnemySend >= 200) { s_lastEnemySend = now; SendEnemies(); }
            CheckStuckKills(now);
            foreach (var le in s_enemies.Values) if (le.Puppet && now >= le.PartnerOwnsUntil) ReleasePuppet(le);
            if (s_downed || s_out) ForgetMe(now);
            UpdateTargets(now);
            s_enemyStatus = $"{s_enemies.Count} enemies tracked here, {s_enemyMatched} matched with P2's ({s_aliasMade} paired by position).  Damage applied from P2: {s_enemyDamageApplied}, position fixes: {s_enemySnaps}, set to hunt P2's body: {s_ghostTargets}, sightings of P2's body: {s_ghostSightings}, run by P2's game: {s_puppetCount} (motions copied {s_puppetMotions})";
        } catch (Exception e) { s_enemyStatus = "Enemy sync error: " + e.Message; }
    }

    static void SendEnemies() {
        var list = new List<EnemyNet>();
        foreach (var kv in s_enemies) {
            try {
                var p = kv.Value.Go.Transform.Position;
                float dx = p.x - s_localX, dz = p.z - s_localZ;
                if (dx * dx + dz * dz > 40f * 40f) continue; // only what's around me
                var q = kv.Value.Go.Transform.Rotation;
                int hp = kv.Value.Hp?.CurrentHitPoint ?? 0;
                // a zombie can be dead (down for good, or until it gets back up) with hit points left;
                // send 0 for any enemy the game says isn't alive, so the other game kills its copy too
                bool live = true; try { live = kv.Value.Ctrl.IsLive && (kv.Value.Hp?.IsLive ?? true); } catch { }
                hp = live ? Math.Max(hp, 1) : 0;
                var anim = new LayerState();
                try {
                    var layer = GetMotion(kv.Value.Go)?.getLayer(0);
                    if (layer != null) anim = new LayerState { Bank = layer.MotionBankID, Motion = layer.MotionID, Frame = layer.Frame, Speed = layer.Speed };
                } catch { }
                list.Add(new EnemyNet { Id = kv.Key, Owned = IOwnSticky(kv.Value, p.x, p.z), X = p.x, Y = p.y, Z = p.z, Yaw = YawFromQuat(q.x, q.y, q.z, q.w), Hp = hp, Kind = kv.Value.Kind, Anim = anim });
                if (list.Count >= 32) break;
            } catch { }
        }
        if (list.Count == 0) return;
        IPEndPoint peer; lock (s_lock) peer = s_peer;
        if (peer == null) return;
        Send(peer, w => {
            w.Write(MsgEnemies); w.Write((byte)list.Count);
            foreach (var e in list) { w.Write(e.Id.ToByteArray()); w.Write(e.Owned); w.Write(e.X); w.Write(e.Y); w.Write(e.Z); w.Write(e.Yaw); w.Write(e.Hp); w.Write(e.Kind); w.Write(e.Anim.Bank); w.Write(e.Anim.Motion); w.Write(e.Anim.Frame); w.Write(e.Anim.Speed); }
        });
    }

    static void ReadEnemyPacket(BinaryReader r) { // network thread
        int n = r.ReadByte();
        var list = new List<EnemyNet>(n);
        for (int i = 0; i < n; i++)
            list.Add(new EnemyNet { Id = new Guid(r.ReadBytes(16)), Owned = r.ReadBoolean(), X = r.ReadSingle(), Y = r.ReadSingle(), Z = r.ReadSingle(), Yaw = r.ReadSingle(), Hp = r.ReadInt32(), Kind = r.ReadInt32(),
                Anim = new LayerState { Bank = r.ReadUInt32(), Motion = r.ReadUInt32(), Frame = r.ReadSingle(), Speed = r.ReadSingle() } });
        lock (s_enemyInLock) s_enemyIn = list; // only the newest packet matters
        s_enemyPacketsIn++;
    }

    static void ApplyEnemies(List<EnemyNet> list) {
        int matched = 0;
        var claimed = new HashSet<Guid>(s_enemyAlias.Values);
        foreach (var e in list) if (s_enemies.ContainsKey(e.Id)) claimed.Add(e.Id);
        foreach (var e in list) {
            if (!s_enemies.TryGetValue(e.Id, out var le)) {
                // Spawned mid-game: the two games gave it different ids. Pair it with my unclaimed
                // enemy of the same kind closest to where the partner says it is (within 4 m).
                if (s_enemyAlias.TryGetValue(e.Id, out var mine) && s_enemies.TryGetValue(mine, out le)) { }
                else {
                    Guid best = Guid.Empty; float bestD = 16f;
                    foreach (var kv in s_enemies) {
                        if (claimed.Contains(kv.Key) || kv.Value.Kind != e.Kind) continue;
                        try {
                            var p = kv.Value.Go.Transform.Position;
                            float d = (p.x - e.X) * (p.x - e.X) + (p.y - e.Y) * (p.y - e.Y) + (p.z - e.Z) * (p.z - e.Z);
                            if (d < bestD) { bestD = d; best = kv.Key; }
                        } catch { }
                    }
                    if (best == Guid.Empty) continue;
                    s_enemyAlias[e.Id] = best; claimed.Add(best); s_aliasMade++;
                    le = s_enemies[best];
                    API.LogInfo($"[CoopNet] paired P2's enemy {e.Id.ToString().Substring(0, 8)} with mine {best.ToString().Substring(0, 8)} ({MathF.Sqrt(bestD):F1} m apart)");
                }
            }
            matched++;
            try {
                // health: lowest wins
                var hp = le.Hp;
                if (hp != null && hp.IsLive) {
                    int mine = hp.CurrentHitPoint;
                    if (e.Hp < mine) {
                        int dmg = mine - Math.Max(0, e.Hp);
                        if (e.Hp <= 0) KillEnemy(e.Id, le, mine);
                        else hp.addDamage(dmg);
                        s_enemyDamageApplied++;
                    }
                }
                // target: an enemy the partner owns (it's nearer them) hunts P2's body in my game,
                // one I own hunts me. Hate list supports several targets; find/lose switch between them.
                // (applied every frame in UpdateTargets; a packet only says who owns it, for the next 10 s)
                le.PartnerOwnsUntil = e.Owned ? s_clock.ElapsedMilliseconds + 1500 : 0; // partner resends 5x a second
                // puppet: an enemy P2 owns is driven by P2's game. Its AI is paused here and it plays
                // whatever P2's copy plays (grabs, bites, stagger, death), so both screens match.
                bool puppet = e.Owned && s_puppetEnemies && (e.Anim.Bank != 0 || e.Anim.Motion != 0) && !le.KilledByPartner;
                if (puppet) {
                    if (!le.Puppet) { try { le.Ctrl.ThinkEnable = false; } catch { } le.Puppet = true; s_puppetCount++; }
                    try {
                        var m = GetMotion(le.Go);
                        var layer = m?.getLayer(0);
                        if (layer != null) {
                            if (layer.MotionBankID != e.Anim.Bank || layer.MotionID != e.Anim.Motion) {
                                if (m.findMotionBank(e.Anim.Bank) != null) { layer.changeMotion(e.Anim.Bank, e.Anim.Motion, e.Anim.Frame); s_puppetMotions++; }
                            } else if (MathF.Abs(layer.Frame - e.Anim.Frame) > 6f) layer.Frame = e.Anim.Frame;
                            layer.Speed = e.Anim.Speed;
                        }
                    } catch { }
                } else if (le.Puppet && !e.Owned) ReleasePuppet(le);
                // position: follow the owner (a puppet follows closely; otherwise only fix big drift)
                if (e.Owned && hp != null && (hp.IsLive || puppet)) {
                    var t = le.Go.Transform;
                    var p = t.Position;
                    float dx = e.X - p.x, dy = e.Y - p.y, dz = e.Z - p.z;
                    float limit = puppet ? 0.25f : 1.5f;
                    // a puppet takes the owner's position and facing every packet (grabs and bites only line
                    // up with P2's body when the zombie faces exactly the same way)
                    if (puppet) {
                        float gx = e.X - s_remoteX, gz = e.Z - s_remoteZ;
                        if (gx * gx + gz * gz < 1.3f * 1.3f) s_grabSnapUntil = s_clock.ElapsedMilliseconds + 400; // close to P2: keep P2's body unsmoothed too
                    }
                    if (puppet || dx * dx + dy * dy + dz * dz > limit * limit) {
                        t.Position = Vec(e.X, e.Y, e.Z);
                        var rot = t.Rotation; float h = e.Yaw * 0.5f;
                        rot.x = 0f; rot.y = MathF.Sin(h); rot.z = 0f; rot.w = MathF.Cos(h);
                        t.Rotation = rot;
                        s_enemySnaps++;
                    }
                }
            } catch { }
        }
        s_enemyMatched = matched;
    }

    // Setting HP to 0 alone left zombies standing idle and harmless (the death animation never ran),
    // so a remote kill goes through the controller's own death path: damage to 0, dead(), applyDead().
    // If that still doesn't make them fall, an opt-in fallback hides them 4 s later.
    static readonly Dictionary<Guid, long> s_killCheck = new();
    static bool s_hideStuckKills = false; // fallback, off unless the death path doesn't work
    // dead() throws inside the game (log 2026-12-14), HP 0 alone leaves the zombie standing, and a
    // home-made DamageInfo passed straight to EnemyController.HitController_OnHitDamage did nothing
    // (HP unchanged, log 13:13). Next try: the enemy's own HitController.callbackDamageHit, which
    // fires every listener a real bullet fires (HP, flinch/death reaction), fed with a copy of a
    // real hit captured from your own shots (OnRealHit) so all the fields a bullet sets are filled.
    static ManagedObject s_hitTemplate;
    static int s_hitsSeen;
    static bool s_replayingHit;

    [MethodHook(typeof(app.ropeway.EnemyController), nameof(app.ropeway.EnemyController.HitController_OnHitDamage), MethodHookType.Pre, false)]
    static PreHookResult OnRealHit(Span<ulong> args) {
        try {
            if (s_unloaded || s_replayingHit || args.Length < 3 || args[2] == 0 || !ManagedObject.IsManagedObject(args[2])) return PreHookResult.Continue;
            var src = ManagedObject.ToManagedObject(args[2]);
            var info = src.As<app.Collision.HitController.DamageInfo>();
            // Only a player's real shot makes a good pattern. The friend's log kept a door's 0-damage
            // touch as the pattern, and a pattern minutes old points at objects that may be gone
            // (that kill threw inside callbackDamageHit). So keep the latest player hit.
            string owner = "?", weapon = "?";
            try { owner = info.AttackOwnerObject?.Name ?? "none"; } catch { }
            try { weapon = info.WeaponGameObject?.Name ?? "none"; } catch { }
            if (!owner.StartsWith("pl") || info.Damage <= 0) return PreHookResult.Continue;
            {
                var t = app.Collision.HitController.DamageInfo.REFType.CreateInstance(0).Globalize();
                t.As<app.Collision.HitController.DamageInfo>().copy(info);
                var old = s_hitTemplate; s_hitTemplate = t;
                try { (old as ManagedObject)?.ReleaseIfGlobalized(); } catch { }
            }
            if (s_hitsSeen++ < 3) {
                API.LogInfo($"[CoopNet] real hit seen: damage {info.Damage} (orig {info.OriginalDamage}), kill {info.IsKill}, wince {info.Wince}, owner {owner}, weapon {weapon}; kept as the pattern for P2's kills");
            }
        } catch (Exception e) { API.LogInfo("[CoopNet] real hit capture failed: " + e.Message); }
        return PreHookResult.Continue;
    }

    // Item spots that throw on hasChild (their area isn't active). Skipped by the scans, retried once a minute.
    static readonly HashSet<uint> s_badSpots = new();
    static long s_badSpotsClearedAt;
    static bool BadSpot(uint key) {
        long now = s_clock.ElapsedMilliseconds;
        if (now - s_badSpotsClearedAt > 60000) { s_badSpots.Clear(); s_badSpotsClearedAt = now; }
        return s_badSpots.Contains(key);
    }
    static void MarkBadSpot(uint key) => s_badSpots.Add(key);

    static void KillEnemy(Guid id, LocalEnemy le, int hpNow) {
        var steps = new List<string>();
        int before = -1; try { before = le.Hp.CurrentHitPoint; } catch { }
        if (le.Puppet) { ReleasePuppet(le); steps.Add("AI back on"); } // a paused AI can't play its own death
        le.KilledByPartner = true;
        try {
            var di = app.Collision.HitController.DamageInfo.REFType.CreateInstance(0).As<app.Collision.HitController.DamageInfo>();
            if (s_hitTemplate != null) di.copy(s_hitTemplate.As<app.Collision.HitController.DamageInfo>()); else di.clear();
            int dmg = Math.Max(hpNow, 1) + 1000;
            di.OriginalDamage = dmg; di.Damage = dmg; di.DamageRatio = 1f; di.IsKill = true;
            var me = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            var from = s_ghost ?? me;
            if (from != null) {
                var a = from.Transform.Position; var b = le.Go.Transform.Position;
                float dx = b.x - a.x, dz = b.z - a.z, l = MathF.Max(0.01f, MathF.Sqrt(dx * dx + dz * dz));
                di.DamageDir = Vec(dx / l, 0f, dz / l);
                if (me != null) di.AttackOwnerObject = me;
            }
            steps.Add(s_hitTemplate != null ? "using a real hit as pattern" : "no real hit seen yet (shoot any zombie once first)");
            s_replayingHit = true;
            try {
                var hc = le.Ctrl.HitController;
                if (hc != null) {
                    try { hc.callbackDamageHit(di); steps.Add("HitController.callbackDamageHit"); }
                    catch { // the pattern pointed at something gone: try again with a plain hit
                        s_hitTemplate = null;
                        di.clear(); di.OriginalDamage = dmg; di.Damage = dmg; di.DamageRatio = 1f; di.IsKill = true;
                        if (me != null) di.AttackOwnerObject = me;
                        try { hc.callbackDamageHit(di); steps.Add("callbackDamageHit (plain hit, pattern was stale)"); } catch { steps.Add("callbackDamageHit failed"); }
                    }
                }
                int mid = -1; try { mid = le.Hp.CurrentHitPoint; } catch { }
                steps.Add($"hp {before} -> {mid}");
                // In testing hp reached 0 this way but the zombie stood idle until one more real shot landed.
                // That shot goes through EnemyController.HitController_OnHitDamage, so send this one there too.
                le.Ctrl.HitController_OnHitDamage(di);
                int m2 = -1; try { m2 = le.Hp.CurrentHitPoint; } catch { }
                steps.Add($"OnHitDamage: hp -> {m2}");
            } finally { s_replayingHit = false; }
        } catch (Exception e) { steps.Add("fatal hit failed: " + e.Message); s_replayingHit = false; }
        int left = -1; try { left = le.Hp.CurrentHitPoint; } catch { }
        if (left > 0) { try { le.Hp.addDamage(left); steps.Add($"hp {left} -> 0 by addDamage"); } catch (Exception e) { steps.Add("addDamage failed: " + e.Message); } }
        bool live = true; try { live = le.Ctrl.IsLive; } catch { }
        API.LogInfo($"[CoopNet] P2 killed enemy {id.ToString().Substring(0, 8)}: {string.Join(", ", steps)}; game says alive={live}");
        s_killCheck[id] = s_clock.ElapsedMilliseconds + 4000;
    }

    // Enemies the partner owns (nearer them) go after the partner's body; the rest after me.
    // The game re-picks targets every frame from sight and hate, so push the hate and the
    // action target a few times a second, not once.
    static void UpdateTargets(long now) {
        if (!s_enemiesTargetGhost || s_ghost == null) return;
        var me = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
        foreach (var kv in s_enemies) {
            var le = kv.Value;
            if (le.Hate == null || now < le.NextTargetPush) continue;
            le.NextTargetPush = now + 250;
            try {
                if (le.Hp == null || !le.Hp.IsLive) continue;
                bool partner = now < le.PartnerOwnsUntil;
                // The switch itself: drop me, take P2's body. From then on the sight hook
                // (OnEnemySight) keeps it honest: it only keeps chasing P2's body while it can see it.
                if (partner && !le.ChasingGhost) {
                    le.Hate.find(s_ghost, app.ropeway.enemy.HateTargetInfo.FindSourceType.Sight);
                    if (me != null) le.Hate.lose(me);
                    try { le.Ctrl.ActionTarget?.setTargetObject(s_ghost); } catch { }
                } else if (!partner && le.ChasingGhost) {
                    le.Hate.lose(s_ghost);
                    if (me != null) le.Hate.find(me, app.ropeway.enemy.HateTargetInfo.FindSourceType.Touch);
                    try { if (me != null) le.Ctrl.ActionTarget?.setTargetObject(me); } catch { }
                }
                bool logNow = le.LogTargetAt != 0 && now >= le.LogTargetAt;
                if (logNow) le.LogTargetAt = 0;
                if (partner != le.ChasingGhost || logNow) {
                    if (partner != le.ChasingGhost) le.LogTargetAt = now + 1500; // look again once the game has had time to react
                    le.ChasingGhost = partner;
                    if (partner && !logNow) s_ghostTargets++;
                    string tgt = "?"; int n = -1;
                    try { tgt = le.Hate.CurrentTarget?.TargetGameObject?.Name ?? "none"; } catch { }
                    try { n = le.Hate.HateTargetList.Count; } catch { }
                    string act = "?"; try { act = le.Ctrl.ActionTarget?.TargetObject?.Name ?? "none"; } catch { }
                    API.LogInfo($"[CoopNet] enemy {kv.Key.ToString().Substring(0, 8)} {(logNow ? "1.5 s later" : "now")} {(partner ? "chases P2's body" : "back on me")}: hate target {tgt} ({n} in list), action target {act}");
                }
            } catch (Exception e) { API.LogInfo($"[CoopNet] target switch failed for {kv.Key.ToString().Substring(0, 8)}: {e.Message}"); le.NextTargetPush = now + 5000; }
        }
    }

    // Why zombies kept coming back to me: RE2 is single-player, and each enemy's EnemySensor
    // only ever looks for the one real player (EnemyManager.CurrentPlayerObject). Every frame it
    // sees me, it adds attention/hate for me; P2's body is never "seen", so its hate just decays.
    // Fix: for an enemy P2 owns (P2 is nearer), replace that sight check with one that looks for
    // P2's body instead, using the game's own line-of-sight test and hate/attention calls.
    // Hearing and touch still work normally, so shooting next to it or bumping into it still counts.
    [MethodHook(typeof(app.ropeway.enemy.sensor.EnemySensor), nameof(app.ropeway.enemy.sensor.EnemySensor.checkSightSensor), MethodHookType.Pre, false)]
    static PreHookResult OnEnemySight(Span<ulong> args) {
        try {
            if (s_unloaded || s_role == Role.None || args.Length < 2) return PreHookResult.Continue;
            if (!s_enemiesTargetGhost || s_ghost == null) {
                if (!s_downed && !s_out) return PreHookResult.Continue;
                lock (s_sensorLock) if (!s_bySensor.ContainsKey(args[1])) return PreHookResult.Continue;
                return PreHookResult.Skip;
            }
            LocalEnemy le;
            lock (s_sensorLock) if (!s_bySensor.TryGetValue(args[1], out le)) return PreHookResult.Continue;
            if (s_clock.ElapsedMilliseconds >= le.PartnerOwnsUntil || le.Hate == null)
                return (s_downed || s_out) ? PreHookResult.Skip : PreHookResult.Continue; // a downed or out player is invisible to them
            var sensor = ManagedObject.ToManagedObject(args[1]).As<app.ropeway.enemy.sensor.EnemySensor>();
            var g = s_ghost.Transform.Position; var e = le.Go.Transform.Position;
            float dx = g.x - e.x, dz = g.z - e.z;
            if (dx * dx + dz * dz < 25f * 25f) {
                var head = Vec(g.x, g.y + 1.5f, g.z);
                if (sensor.isThroughSight(head, Vec(e.x, e.y + 1.6f, e.z))) {
                    le.Hate.attention(s_ghost, s_ghost, head, app.ropeway.enemy.HateTargetInfo.ATTENTION_MAX, app.ropeway.enemy.HateTargetInfo.FindSourceType.Sight);
                    s_ghostSightings++;
                }
            }
            return PreHookResult.Skip; // don't let it see me while P2 is the nearer player
        } catch { return PreHookResult.Continue; }
    }

    // While I'm down, enemies drop me from their hate lists (sound or touch can re-add me, so
    // keep doing it) and turn to P2's body if they can see it.
    static long s_nextForget;
    static void ForgetMe(long now) {
        if (now < s_nextForget) return;
        s_nextForget = now + 250;
        var me = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
        if (me == null) return;
        foreach (var le in s_enemies.Values) {
            if (le.Hate == null) continue;
            try {
                le.Hate.lose(me);
                if (s_ghost != null) le.Ctrl.ActionTarget?.setTargetObject(s_ghost); else le.Ctrl.ActionTarget?.clearTarget();
            } catch { }
        }
    }

    static void ReleasePuppet(LocalEnemy le) {
        try { le.Ctrl.ThinkEnable = true; } catch { }
        le.Puppet = false;
    }

    static void CheckStuckKills(long now) {
        if (s_killCheck.Count == 0) return;
        foreach (var kv in new Dictionary<Guid, long>(s_killCheck)) {
            if (now < kv.Value) continue;
            s_killCheck.Remove(kv.Key);
            if (!s_hideStuckKills || !s_enemies.TryGetValue(kv.Key, out var le)) continue;
            try { le.Go.DrawSelf = false; le.Go.UpdateSelf = false; API.LogInfo($"[CoopNet] enemy {kv.Key.ToString().Substring(0, 8)} killed by P2 hidden (fallback option)"); } catch { }
        }
    }

    static void DrawEnemyUI() {
        if (!ImGui.TreeNode("Enemies (step 9)")) return;
        ImGui.Checkbox("Sync enemies (same zombies, health and positions on both PCs)", ref s_syncEnemies);
        ImGui.Checkbox("Zombies nearer P2 go after P2's body (not you)", ref s_enemiesTargetGhost);
        ImGui.Checkbox("Zombies nearer P2 copy P2's game exactly (grabs, bites, falls)", ref s_puppetEnemies);
        ImGui.Checkbox("Fallback: make zombies P2 kills disappear after 4 s (use if they don't fall over)", ref s_hideStuckKills);
        ImGui.TextWrapped(s_enemyStatus);
        ImGui.Text($"Enemy packets from P2: {s_enemyPacketsIn}");
        ImGui.TreePop();
    }

    // ---------------- cutscenes, boss fights and teleport (step 10) ----------------
    // A cutscene starts when TimelineEventManager.setCurrentEventID runs, and ends with
    // clearCurrentEventID. When mine starts, P2 gets a prompt: F7 teleports them next to me (in time
    // for the scene, or the boss fight that follows it), F8 lets them carry on. Story flags from the
    // cutscene sync on their own (step 8). While a cutscene plays on my screen, P2's body is hidden
    // so it doesn't stand in the middle of the scene. "Teleport to P2" also works any time.
    static bool s_cutsceneNotify = true;
    static volatile bool s_inCutscene;
    static bool s_cutscenePrompt, s_f7Down, s_f8Down;
    static string s_partnerCutsceneName = "";
    static float s_partnerCutX, s_partnerCutY, s_partnerCutZ;
    static long s_promptUntil;
    static volatile bool s_teleportRequested;
    static float s_tpX, s_tpY, s_tpZ;
    static bool s_ghostHiddenForCutscene;

    [MethodHook(typeof(app.ropeway.gamemastering.TimelineEventManager), nameof(app.ropeway.gamemastering.TimelineEventManager.setCurrentEventID), MethodHookType.Pre, false)]
    static PreHookResult OnCutsceneStart(Span<ulong> args) {
        try {
            if (s_unloaded || args.Length < 3) return PreHookResult.Continue;
            int id = (int)(uint)args[2];
            s_inCutscene = true;
            if (s_role == Role.None || !s_cutsceneNotify) return PreHookResult.Continue;
            string name = "";
            try { name = app.ropeway.gamemastering.TimelineEventManager.getEventName((app.ropeway.timeline.TimelineDefine.EventID)id); } catch { }
            if (string.IsNullOrEmpty(name)) name = ((app.ropeway.timeline.TimelineDefine.EventID)id).ToString();
            float x = s_localX, y = s_localY, z = s_localZ;
            SendEvent(EvCutscene, w => { w.Write(true); w.Write(id); w.Write(name); w.Write(x); w.Write(y); w.Write(z); });
            API.LogInfo($"[CoopNet] cutscene started: {name} ({id}); told P2");
        } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.gamemastering.TimelineEventManager), nameof(app.ropeway.gamemastering.TimelineEventManager.clearCurrentEventID), MethodHookType.Pre, false)]
    static PreHookResult OnCutsceneEnd(Span<ulong> args) {
        try {
            if (s_unloaded) return PreHookResult.Continue;
            s_inCutscene = false;
            if (s_role == Role.None || !s_cutsceneNotify) return PreHookResult.Continue;
            SendEvent(EvCutscene, w => { w.Write(false); w.Write(0); w.Write(""); w.Write(0f); w.Write(0f); w.Write(0f); });
        } catch { }
        return PreHookResult.Continue;
    }

    static void PartnerCutscene(bool start, int id, string name, float x, float y, float z) {
        if (!start) {
            if (s_cutscenePrompt) Toast("P2's cutscene ended");
            s_cutscenePrompt = false;
            return;
        }
        s_partnerCutsceneName = name; s_partnerCutX = x; s_partnerCutY = y; s_partnerCutZ = z;
        s_cutscenePrompt = true;
        s_promptUntil = s_clock.ElapsedMilliseconds + 60000;
        Toast($"P2 started a cutscene ({name}). F7: join them   F8: stay here");
    }

    static void AnswerCutscenePrompt(bool join) {
        s_cutscenePrompt = false;
        if (join) RequestTeleport(s_partnerCutX, s_partnerCutY, s_partnerCutZ);
        else Toast("Staying here");
    }

    static void RequestTeleport(float x, float y, float z) {
        s_tpX = x; s_tpY = y; s_tpZ = z; s_teleportRequested = true;
    }

    static void DoTeleport() {
        s_teleportRequested = false;
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) { Toast("No player to teleport"); return; }
            var t = app.ropeway.CharacterHandler.REFType.GetRuntimeType().As<_System.Type>();
            var c = player.getComponent(t);
            var pos = Vec(s_tpX + 1f, s_tpY, s_tpZ); // land a step beside them
            if (c != null) {
                var ch = (c as IObject).As<app.ropeway.CharacterHandler>();
                ch.warp(pos, player.Transform.Rotation);
            } else {
                player.Transform.Position = pos;
            }
            Toast("Teleported to P2");
            API.LogInfo($"[CoopNet] teleported to ({s_tpX:F1}, {s_tpY:F1}, {s_tpZ:F1})");
        } catch (Exception e) { Toast("Teleport failed: " + e.Message); }
    }

    static bool s_hideGhostInScenes = true, s_leadInScenes = true, s_dressedLeadForScene;
    static void UpdateCutscenes(long now) {
        // In my game the cutscenes are the campaign lead's: as the partner, look like the lead while one plays
        bool scene = InAnyScene();
        if (s_playAsPartner && s_leadInScenes && scene && !s_dressedLeadForScene) {
            try {
                var ch = GetChanger(API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer);
                if (ch != null) { ch.change((app.ropeway.SurvivorDefine.SurvivorType)ScenarioCharacter(), ch.CurrentCostume); API.LogInfo("[CoopNet] cutscene: dressed you as " + CharName(ScenarioCharacter()) + " for it"); }
            } catch { }
            s_dressedLeadForScene = true;
        } else if (s_dressedLeadForScene && !scene) {
            s_dressedLeadForScene = false; s_selfDressedAddr = 0; s_lastSelfDress = 0; // KeepSelfDressed puts the partner look back
        }
        if (s_teleportRequested) DoTeleport();
        if (s_cutscenePrompt && now > s_promptUntil) s_cutscenePrompt = false;
        if (s_giftAnswer != 0) { AnswerGift(s_giftAnswer == 1); s_giftAnswer = 0; }
        ExpireGiftOffers(now);
        // hide P2's body while a cutscene plays on my screen
        if (s_ghost != null) {
            bool hide = s_hideGhostInScenes && InAnyScene();
            if (hide != s_ghostHiddenForCutscene) {
                try { s_ghost.DrawSelf = !hide; } catch { }
                s_ghostHiddenForCutscene = hide;
            }
        } else s_ghostHiddenForCutscene = false;
    }


    // ---------------- doors (both games) ----------------
    // Push-open: GimmickDoorBase.setPeeked(enable, side, opener, fullOpened) runs when someone pushes a
    // door open or lets it close. Mine is sent; P2's is replayed on my copy of the door, as if an enemy
    // pushed it, so it swings open here too. Unlock with a key: GimmickDoorBase.onUnlock runs; it is sent
    // and replayed. Doors are matched by object name and position. An unlock for a door that isn't
    // loaded here yet waits until it is. Fallback: "Unlock the nearest locked door" in the menu.
    static bool s_syncDoors = true, s_replayingDoor;
    static readonly Dictionary<string, (bool en, int side, bool full)> s_doorSent = new();
    static readonly Dictionary<string, (float x, float y, float z)> s_pendingUnlocks = new();
    static readonly List<(byte kind, string name, float x, float y, float z, bool en, int side, bool full)> s_doorIn = new();
    static string s_doorStatus = "";
    static int s_doorsOut, s_doorsIn;
    static volatile bool s_unlockNearestRequested;
    static long s_nextPendingDoorCheck;

    static string DoorKey(via.GameObject go, out float x, out float y, out float z) {
        var p = go.Transform.Position; x = p.x; y = p.y; z = p.z;
        return go.Name ?? "";
    }

    [MethodHook(typeof(app.ropeway.gimmick.action.GimmickDoorBase), nameof(app.ropeway.gimmick.action.GimmickDoorBase.setPeeked), MethodHookType.Pre, false)]
    static PreHookResult OnDoorPeeked(Span<ulong> args) {
        try {
            if (s_unloaded || s_replayingDoor || !s_syncDoors || s_role == Role.None || !s_remoteHasPlayer || args.Length < 6) return PreHookResult.Continue;
            if (!ManagedObject.IsManagedObject(args[1])) return PreHookResult.Continue;
            var door = ManagedObject.ToManagedObject(args[1]).As<app.ropeway.gimmick.action.GimmickDoorBase>();
            var go = (door as IObject).As<via.Component>().GameObject;
            string key = DoorKey(go, out float x, out float y, out float z);
            float dx = x - s_localX, dz = z - s_localZ;
            if (dx * dx + dz * dz > 6f * 6f) return PreHookResult.Continue; // only doors I'm at
            bool en = (args[2] & 1) != 0; int side = (int)(args[3] & 0xFFFFFFFF); int opener = (int)(args[4] & 0xFFFFFFFF); bool full = (args[5] & 1) != 0;
            if (opener != 1) return PreHookResult.Continue; // only my own pushes (enemies are synced on their own)
            var st = (en, side, full);
            if (s_doorSent.TryGetValue(key, out var last) && last == st) return PreHookResult.Continue;
            s_doorSent[key] = st;
            SendEvent(EvDoor, w => { w.Write((byte)1); w.Write(key); w.Write(x); w.Write(y); w.Write(z); w.Write(en); w.Write(side); w.Write(full); });
            s_doorsOut++;
            API.LogInfo($"[CoopNet] door {key}: pushed {(en ? "open" : "shut")} (side {side}, full {full}); told P2");
        } catch { }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.gimmick.action.GimmickDoorBase), nameof(app.ropeway.gimmick.action.GimmickDoorBase.onUnlock), MethodHookType.Pre, false)]
    static PreHookResult OnDoorUnlock(Span<ulong> args) {
        try {
            if (s_unloaded || s_replayingDoor || !s_syncDoors || s_role == Role.None || args.Length < 2) return PreHookResult.Continue;
            if (!ManagedObject.IsManagedObject(args[1])) return PreHookResult.Continue;
            var door = ManagedObject.ToManagedObject(args[1]).As<app.ropeway.gimmick.action.GimmickDoorBase>();
            var go = (door as IObject).As<via.Component>().GameObject;
            string key = DoorKey(go, out float x, out float y, out float z);
            float dx = x - s_localX, dz = z - s_localZ;
            if (dx * dx + dz * dz > 6f * 6f) return PreHookResult.Continue; // not me at this door (area load restoring state)
            SendEvent(EvDoor, w => { w.Write((byte)0); w.Write(key); w.Write(x); w.Write(y); w.Write(z); w.Write(true); w.Write(0); w.Write(false); });
            s_doorsOut++;
            API.LogInfo($"[CoopNet] door {key}: unlocked here; told P2");
        } catch { }
        return PreHookResult.Continue;
    }

    static void PartnerDoor(byte kind, string name, float x, float y, float z, bool en, int side, bool full) {
        lock (s_doorIn) s_doorIn.Add((kind, name, x, y, z, en, side, full)); // applied on the game thread in UpdateDoors
    }

    static List<app.ropeway.gimmick.action.GimmickDoorBase> FindDoors() {
        var found = new List<app.ropeway.gimmick.action.GimmickDoorBase>();
        var seen = new HashSet<ulong>();
        foreach (var td in new[] { app.ropeway.gimmick.action.GimmickDoor.REFType, app.ropeway.gimmick.action.GimmickDoubleDoor.REFType, app.ropeway.gimmick.action.GimmickDoorBase.REFType }) {
            try {
                var arr = via.SceneManager.CurrentScene.findComponents(td.GetRuntimeType().As<_System.Type>());
                foreach (var c in arr) {
                    if (c == null) continue;
                    var io = c as IObject; if (!seen.Add(io.GetAddress())) continue;
                    found.Add(io.As<app.ropeway.gimmick.action.GimmickDoorBase>());
                }
            } catch { }
        }
        return found;
    }

    static app.ropeway.gimmick.action.GimmickDoorBase FindDoor(string name, float x, float y, float z) {
        app.ropeway.gimmick.action.GimmickDoorBase best = null; float bestD = 2.5f * 2.5f;
        foreach (var d in FindDoors()) {
            try {
                var go = (d as IObject).As<via.Component>().GameObject;
                if ((go.Name ?? "") != name) continue;
                var p = go.Transform.Position; float dx = p.x - x, dy = p.y - y, dz = p.z - z, dd = dx * dx + dy * dy + dz * dz;
                if (dd < bestD) { bestD = dd; best = d; }
            } catch { }
        }
        return best;
    }

    static bool TryUnlock(app.ropeway.gimmick.action.GimmickDoorBase door, string label) {
        bool before = true, after = true;
        try { before = door.checkLocked(); } catch { }
        s_replayingDoor = true;
        try { door.onUnlock(); } catch (Exception e) { API.LogInfo($"[CoopNet] door {label}: unlock failed: {e.Message}"); }
        finally { s_replayingDoor = false; }
        try { after = door.checkLocked(); } catch { }
        API.LogInfo($"[CoopNet] door {label}: unlock replayed, locked {before} -> {after}");
        return !after;
    }

    static void UpdateDoors(long now) {
        List<(byte kind, string name, float x, float y, float z, bool en, int side, bool full)> batch = null;
        lock (s_doorIn) { if (s_doorIn.Count > 0) { batch = new(s_doorIn); s_doorIn.Clear(); } }
        if (batch != null) {
            foreach (var e in batch) {
                s_doorsIn++;
                var door = FindDoor(e.name, e.x, e.y, e.z);
                if (e.kind == 0) {
                    if (door == null) { s_pendingUnlocks[e.name] = (e.x, e.y, e.z); s_doorStatus = $"P2 unlocked {e.name}; it unlocks here when you get there"; continue; }
                    bool ok = TryUnlock(door, e.name);
                    s_doorStatus = ok ? $"P2 unlocked {e.name}: unlocked here too" : $"P2 unlocked {e.name}, but it still reads locked here: try 'Unlock the nearest locked door' there";
                    if (!ok) Toast("P2 unlocked a door. If it's still locked for you, use 'Unlock the nearest locked door' in the mod menu");
                } else if (door != null) {
                    s_replayingDoor = true;
                    try { door.setPeeked(e.en, (app.ropeway.gimmick.action.GimmickDoorBase.SideType)e.side, app.ropeway.gimmick.action.GimmickDoorBase.OpenerType.ENEMY, e.full); s_doorStatus = $"P2 pushed {e.name} {(e.en ? "open" : "shut")}"; }
                    catch (Exception ex) { s_doorStatus = "Door push replay failed: " + ex.Message; API.LogInfo("[CoopNet] " + s_doorStatus); }
                    finally { s_replayingDoor = false; }
                }
            }
        }
        if (s_pendingUnlocks.Count > 0 && now >= s_nextPendingDoorCheck) {
            s_nextPendingDoorCheck = now + 2000;
            foreach (var kv in new List<KeyValuePair<string, (float x, float y, float z)>>(s_pendingUnlocks)) {
                var door = FindDoor(kv.Key, kv.Value.x, kv.Value.y, kv.Value.z);
                if (door == null) continue;
                s_pendingUnlocks.Remove(kv.Key);
                TryUnlock(door, kv.Key);
            }
        }
        if (s_unlockNearestRequested) {
            s_unlockNearestRequested = false;
            app.ropeway.gimmick.action.GimmickDoorBase best = null; float bestD = 4f * 4f; string bn = "";
            foreach (var d in FindDoors()) {
                try {
                    var go = (d as IObject).As<via.Component>().GameObject; var p = go.Transform.Position;
                    float dx = p.x - s_localX, dz = p.z - s_localZ, dd = dx * dx + dz * dz;
                    bool locked = true; try { locked = d.checkLocked(); } catch { }
                    if (locked && dd < bestD) { bestD = dd; best = d; bn = go.Name; }
                } catch { }
            }
            if (best == null) Toast("No locked door within 4 m");
            else Toast(TryUnlock(best, bn) ? "Door unlocked" : "Tried, but the door still reads locked (see log)");
        }
    }


    // ---------------- shared world: levers, key item uses, files, maps ----------------
    // Lever: GimmickLever.OnChangeLever(turnedUp) runs when someone pulls one; replayed on the other
    // side with applyTurnedOn(turnedUp, true), which also moves what the lever drives (a shutter).
    // Key items stay one copy, but using one counts for both: TriggerUseItem.setHasUsed (a medallion
    // placed in a statue) is replayed with forceSetHasUsed, and if that completes the gimmick, onDoneAll.
    // Files and maps: UIFileManager.getFile / UIMapManager.getMap are replayed, so both players have them.
    // Anything aimed at a gimmick that isn't loaded on the other side waits until it is.
    const byte WLever = 1, WUseItem = 2, WFile = 3, WMap = 4;
    static bool s_shareWorld = true, s_replayingWorld;
    static readonly List<(byte kind, string name, float x, float y, float z, int a, int b)> s_worldIn = new();
    static readonly List<(byte kind, string name, float x, float y, float z, int a, int b)> s_worldPending = new();
    static readonly Dictionary<string, ManagedObject> s_useItemTriggers = new();
    static string s_worldShareStatus = "";
    static int s_worldOut, s_worldIn2;
    static long s_nextWorldPending;

    static void SendWorld(byte kind, string name, float x, float y, float z, int a, int b) {
        if (s_role == Role.None || !s_remoteHasPlayer) return;
        SendEvent(EvWorld, w => { w.Write(kind); w.Write(name ?? ""); w.Write(x); w.Write(y); w.Write(z); w.Write(a); w.Write(b); });
        s_worldOut++;
    }
    static bool NearMe(float x, float z, float r) { float dx = x - s_localX, dz = z - s_localZ; return dx * dx + dz * dz <= r * r; }

    [MethodHook(typeof(app.ropeway.gimmick.action.GimmickLever), nameof(app.ropeway.gimmick.action.GimmickLever.OnChangeLever), MethodHookType.Pre, false)]
    static PreHookResult OnLeverChanged(Span<ulong> args) {
        try {
            if (s_unloaded || s_replayingWorld || !s_shareWorld || args.Length < 3 || !ManagedObject.IsManagedObject(args[1])) return PreHookResult.Continue;
            var go = ManagedObject.ToManagedObject(args[1]).As<via.Component>().GameObject;
            var p = go.Transform.Position;
            if (!NearMe(p.x, p.z, 6f)) return PreHookResult.Continue;
            bool up = (args[2] & 1) != 0;
            SendWorld(WLever, go.Name, p.x, p.y, p.z, up ? 1 : 0, 0);
            API.LogInfo($"[CoopNet] lever {go.Name} {(up ? "up" : "down")}; told P2");
        } catch { }
        return PreHookResult.Continue;
    }

    static string TriggerKey(app.ropeway.gimmick.action.Trigger t, out float x, out float y, out float z) {
        var owner = t.Owner; var p = owner.Transform.Position; x = p.x; y = p.y; z = p.z;
        return owner.Name + "#" + t.Index;
    }

    static readonly HashSet<ulong> s_useItemSeen = new();
    static void RememberUseItem(ulong addr) {
        if (!s_useItemSeen.Add(addr)) return; // checkValid runs every frame near a gimmick: only look once
        try {
            if (!ManagedObject.IsManagedObject(addr)) return;
            var mo = ManagedObject.ToManagedObject(addr);
            var t = mo.As<app.ropeway.gimmick.action.Trigger>();
            string key = TriggerKey(t, out float _x, out float _y, out float _z);
            if (!s_useItemTriggers.TryGetValue(key, out var old) || old.GetAddress() != addr) {
                if (old != null) try { old.ReleaseIfGlobalized(); } catch { }
                s_useItemTriggers[key] = mo.Globalize(); // newest copy (an area reload makes new trigger objects)
            }
        } catch { }
    }

    [MethodHook(typeof(app.ropeway.gimmick.action.TriggerUseItem), nameof(app.ropeway.gimmick.action.TriggerUseItem.checkValid), MethodHookType.Pre, false)]
    static PreHookResult OnUseItemSeen(Span<ulong> args) {
        if (!s_unloaded && args.Length >= 2 && s_role != Role.None) RememberUseItem(args[1]);
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.gimmick.action.TriggerUseItem), nameof(app.ropeway.gimmick.action.TriggerUseItem.setHasUsed), MethodHookType.Pre, false)]
    static PreHookResult OnItemUsedOnGimmick(Span<ulong> args) {
        try {
            if (s_unloaded || s_replayingWorld || !s_shareWorld || args.Length < 3) return PreHookResult.Continue;
            if (!ManagedObject.IsManagedObject(args[1]) || !ManagedObject.IsManagedObject(args[2])) return PreHookResult.Continue;
            RememberUseItem(args[1]);
            var t = ManagedObject.ToManagedObject(args[1]).As<app.ropeway.gimmick.action.Trigger>();
            var wk = ManagedObject.ToManagedObject(args[2]).As<app.ropeway.gimmick.action.TriggerUseItem.ItemWork>();
            int item = (int)wk.ItData.ItemId;
            string key = TriggerKey(t, out float x, out float y, out float z);
            SendWorld(WUseItem, key, x, y, z, item, 0);
            API.LogInfo($"[CoopNet] used {(app.ropeway.gamemastering.Item.ID)item} on {key}; told P2");
        } catch (Exception e) { API.LogInfo("[CoopNet] item use share failed: " + e.Message); }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.gamemastering.UIFileManager), nameof(app.ropeway.gamemastering.UIFileManager.getFile), MethodHookType.Pre, false)]
    static PreHookResult OnGotFile(Span<ulong> args) {
        if (!s_unloaded && !s_replayingWorld && s_shareWorld && args.Length >= 3) {
            int id = (int)(args[2] & 0xFFFFFFFF);
            SendWorld(WFile, "", 0, 0, 0, id, 0);
            API.LogInfo($"[CoopNet] got file {id}; shared with P2");
        }
        return PreHookResult.Continue;
    }

    [MethodHook(typeof(app.ropeway.gamemastering.UIMapManager), nameof(app.ropeway.gamemastering.UIMapManager.getMap), MethodHookType.Pre, false)]
    static PreHookResult OnGotMap(Span<ulong> args) {
        if (!s_unloaded && !s_replayingWorld && s_shareWorld && args.Length >= 3) {
            int id = (int)(args[2] & 0xFFFFFFFF);
            SendWorld(WMap, "", 0, 0, 0, id, 0);
            API.LogInfo($"[CoopNet] got map {(app.ropeway.gamemastering.Item.ID)id}; shared with P2");
        }
        return PreHookResult.Continue;
    }

    // true when done (or impossible), false to keep it waiting
    static bool ApplyWorld((byte kind, string name, float x, float y, float z, int a, int b) e) {
        s_replayingWorld = true;
        try {
            switch (e.kind) {
                case WFile:
                    API.GetManagedSingletonT<app.ropeway.gamemastering.UIFileManager>()?.getFile((app.ropeway.File.ID)e.a);
                    s_worldShareStatus = $"P2 found file {e.a}: you have it too"; Toast("P2 found a file: it's in your files too");
                    return true;
                case WMap:
                    API.GetManagedSingletonT<app.ropeway.gamemastering.UIMapManager>()?.getMap((app.ropeway.gamemastering.Item.ID)e.a);
                    s_worldShareStatus = $"P2 found map {(app.ropeway.gamemastering.Item.ID)e.a}: you have it too"; Toast("P2 found a map: it's on your map too");
                    return true;
                case WLever: {
                    s_leverType ??= app.ropeway.gimmick.action.GimmickLever.REFType.GetRuntimeType().As<_System.Type>();
                    foreach (var c in via.SceneManager.CurrentScene.findComponents(s_leverType)) {
                        if (c == null) continue;
                        var go = (c as IObject).As<via.Component>().GameObject;
                        if ((go.Name ?? "") != e.name) continue;
                        var p = go.Transform.Position; float dx = p.x - e.x, dz = p.z - e.z;
                        if (dx * dx + dz * dz > 2.5f * 2.5f) continue;
                        (c as IObject).As<app.ropeway.gimmick.action.GimmickLever>().applyTurnedOn(e.a != 0, true);
                        s_worldShareStatus = $"P2 pulled lever {e.name}: pulled here too";
                        API.LogInfo("[CoopNet] " + s_worldShareStatus);
                        return true;
                    }
                    return false;
                }
                case WUseItem: {
                    if (!s_useItemTriggers.TryGetValue(e.name, out var mo)) return false;
                    var tu = mo.As<app.ropeway.gimmick.action.TriggerUseItem>();
                    tu.forceSetHasUsed((app.ropeway.gamemastering.Item.ID)e.a);
                    bool all = false; try { all = tu.hasDoneAll(); } catch { }
                    if (all) { try { tu.onDoneAll(); } catch (Exception ex) { API.LogInfo("[CoopNet] onDoneAll failed: " + ex.Message); } }
                    s_worldShareStatus = $"P2 used {(app.ropeway.gamemastering.Item.ID)e.a} on {e.name}: counted here too{(all ? " (that completed it)" : "")}";
                    API.LogInfo("[CoopNet] " + s_worldShareStatus);
                    return true;
                }
            }
        } catch (Exception ex) { s_worldShareStatus = "World share failed: " + ex.Message; API.LogInfo("[CoopNet] " + s_worldShareStatus); return true; }
        finally { s_replayingWorld = false; }
        return true;
    }
    static _System.Type s_leverType;

    static void UpdateWorldShare(long now) {
        List<(byte kind, string name, float x, float y, float z, int a, int b)> batch = null;
        lock (s_worldIn) { if (s_worldIn.Count > 0) { batch = new(s_worldIn); s_worldIn.Clear(); } }
        if (batch != null) foreach (var e in batch) { s_worldIn2++; if (!ApplyWorld(e)) { s_worldPending.Add(e); s_worldShareStatus = $"P2 changed {e.name}; it changes here when you get there"; } }
        if (s_worldPending.Count > 0 && now >= s_nextWorldPending) {
            s_nextWorldPending = now + 2000;
            for (int i = s_worldPending.Count - 1; i >= 0; i--) if (ApplyWorld(s_worldPending[i])) s_worldPending.RemoveAt(i);
        }
    }

    static void DrawWorldShareUI() {
        if (!ImGui.TreeNode("Shared world: levers, key item uses, files, maps")) return;
        ImGui.Checkbox("Share levers, key item uses, files and maps", ref s_shareWorld);
        ImGui.Text($"Sent {s_worldOut}, received {s_worldIn2}, waiting {s_worldPending.Count}, item slots known {s_useItemTriggers.Count}");
        if (s_worldShareStatus.Length > 0) ImGui.TextWrapped(s_worldShareStatus);
        ImGui.TreePop();
    }

    static void DrawDoorUI() {
        if (!ImGui.TreeNode("Doors")) return;
        ImGui.Checkbox("Sync doors (push-open and key unlocks)", ref s_syncDoors);
        ImGui.Text($"Door events sent {s_doorsOut}, received {s_doorsIn}, unlocks waiting {s_pendingUnlocks.Count}");
        if (s_doorStatus.Length > 0) ImGui.TextWrapped(s_doorStatus);
        if (ImGui.Button("Unlock the nearest locked door (fallback)")) s_unlockNearestRequested = true;
        ImGui.TreePop();
    }

    static void DrawBodyExtrasUI() {
        if (!ImGui.TreeNode("P2's body: gun, flashlight, colliders, smoothing")) return;
        ImGui.Checkbox("Show P2's gun", ref s_showPartnerGun);
        ImGui.Checkbox("Give P2's body a flashlight (copy of yours)", ref s_ghostFlashOn);
        ImGui.Checkbox("Switch off colliders on P2's body (stops it blocking your aim)", ref s_ghostNoColliders);
        ImGui.SliderFloat("Blend between motions (frames)", ref s_blendFrames, 0f, 20f);
        ImGui.SliderFloat("Resync when this many frames off", ref s_resyncFrames, 2f, 30f);
        ImGui.Text($"P2's weapon: {(app.ropeway.EquipmentDefine.WeaponType)s_remoteWeaponType}, mine: {(app.ropeway.EquipmentDefine.WeaponType)s_localWeaponType}");
        if (s_weaponStatus.Length > 0) ImGui.TextWrapped(s_weaponStatus);
        if (s_flashStatus.Length > 0) ImGui.TextWrapped(s_flashStatus);
        if (s_extrasStatus.Length > 0) ImGui.TextWrapped(s_extrasStatus);
        if (ImGui.Button("Write object trees to RE2Coop\\hierarchy.txt")) s_hierarchyDumped = false;
        ImGui.TreePop();
    }

    static void DrawCutsceneUI() {
        if (!ImGui.TreeNode("Cutscenes and teleport (step 10)")) return;
        ImGui.Checkbox("Tell P2 when a cutscene starts (they can press F7 to join)", ref s_cutsceneNotify);
        ImGui.Checkbox("Hide P2's body during cutscenes", ref s_hideGhostInScenes);
        ImGui.Checkbox("As the partner, look like the campaign lead during cutscenes", ref s_leadInScenes);
        ImGui.Text(s_inCutscene ? "A cutscene is playing here" : "No cutscene playing here");
        if (s_cutscenePrompt) {
            ImGui.Text($"P2 is in a cutscene: {s_partnerCutsceneName}");
            if (ImGui.Button("Join them (F7)")) AnswerCutscenePrompt(true);
            ImGui.SameLine(); if (ImGui.Button("Stay here (F8)")) AnswerCutscenePrompt(false);
        }
        ImGui.Checkbox("Guest: jump to the host when joining", ref s_joinTeleport);
        if (s_remoteHasPlayer && ImGui.Button("Teleport to P2 (F10)")) RequestTeleport(s_remoteX, s_remoteY, s_remoteZ);
        if (s_remoteHasPlayer) { ImGui.SameLine(); if (ImGui.Button("Bring P2 to me (F11)")) SummonPartner(); }
        ImGui.TreePop();
    }

    static void DrawCharacterUI() {
        if (!ImGui.TreeNode("Characters (step 6)")) return;
        int scen = ScenarioCharacter();
        ImGui.Text($"Campaign: {CharName(scen)}.  You play: {CharName(MyCharacter())}.  Partner looks like: {CharName(s_remoteAppearanceType)}");
        ImGui.Checkbox("I play the partner character (on automatically when you Join)", ref s_playAsPartner);
        ImGui.Checkbox("Ammo for the other character's guns turns into ammo for yours", ref s_convertAmmo);
        ImGui.Text($"Ammo pickups converted: {s_pickupsConverted}");
        if (s_pickupStatus.Length > 0) ImGui.Text(s_pickupStatus);
        if (s_charStatus.Length > 0) ImGui.Text(s_charStatus);
        ImGui.Text("Counterpart guns:");
        foreach (var p in s_gunPairs) ImGui.BulletText($"{p.label}  ammo x{p.ratio}");
        ImGui.TreePop();
    }

    static void UpdateCharacters(long now) {
        KeepSelfDressed(now);
        KeepGhostDressed();
        ScanPickups(now);
        ScanWorldItems(now);
        UpdateEnemies(now);
        UpdateCutscenes(now);
        UpdateDoors(now);
        UpdateWorldShare(now);
        UpdateSaves(now);
        if (s_menuPauseLog != null) { API.LogInfo("[CoopNet] " + s_menuPauseLog); s_menuPauseLog = null; }
        if (s_openTradeBoxRequested) { s_openTradeBoxRequested = false; OpenTradeBox(); }
        UpdateTradeBox(now);
        if (s_testGetUp) { s_testGetUp = false; if (s_out) LeaveOut(true); else GetUp("test button", true); }
        if (s_testOut) { s_testOut = false; if (!s_out) { if (s_downed) { s_downed = false; UndoDownPose(); } GoOut("Test"); } }
        UpdateDowned(now);
        if (s_fakeTakeRequested) { s_fakeTakeRequested = false; FakePartnerTakeNearest(); }
        if (s_testAction != 0) RunTestAction();
        if (s_replayFlagIndex >= 0) ReplayFlagAsPartner();
    }
}
