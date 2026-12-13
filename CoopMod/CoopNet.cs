// CoopNet.cs - step 3 of the RE2 co-op mod: the network link.
// One PC hosts, the other joins by IP. They exchange a hello, measure ping, and send
// each other's player position 20 times a second. The other player is drawn as a marker
// over the game (step 4a); a real body comes next. Settings and stats are in the
// REFramework menu (Insert) under "REFramework.NET Script Generated UI" > "Co-op Net".
//
// Pure System.Net.Sockets UDP, no extra DLLs, so it works as a single runtime-compiled file.
// Use a ZeroTier or Tailscale IP for "Host IP" when playing over the internet.

using System;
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
    const int ProtocolVersion = 1;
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
    static float s_remoteX, s_remoteY, s_remoteZ;
    static bool s_remoteHasPlayer;
    static uint s_remoteSeq;
    static double s_pingMs = -1;
    static int s_packetsIn, s_packetsOut;

    // --- local ---
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static long s_lastSendMs, s_lastPingMs;
    static uint s_sendSeq, s_pingSeq;
    static float s_localX, s_localY, s_localZ;
    static bool s_localHasPlayer;

    // --- marker (step 4a) ---
    const float MarkerHeight = 1.7f;      // draw at head height above the feet position
    static bool s_showMarker = true;
    static bool s_columnMajor;            // flip if the marker appears in the wrong place
    static float s_smX, s_smY, s_smZ;     // smoothed remote position
    static bool s_smValid;
    static long s_lastUpdateMs;
    static bool s_markerOnScreen;
    static float s_markerNdcX, s_markerNdcY, s_markerDist;

    [PluginEntryPoint]
    public static void Main() => API.LogInfo("[CoopNet] loaded");

    [PluginExitPoint]
    public static void Unload() {
        Stop();
        API.LogInfo("[CoopNet] unloaded");
    }

    // ---------------- game thread ----------------

    [Callback(typeof(UpdateBehavior), CallbackType.Post)]
    public static void OnUpdate() {
        ReadLocalPlayer();
        long now = s_clock.ElapsedMilliseconds;
        SmoothRemote(now);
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
        if (!s_smValid || dx * dx + dy * dy + dz * dz > 25f) { // first sample or a jump over 5 m: snap
            s_smX = tx; s_smY = ty; s_smZ = tz; s_smValid = true; return;
        }
        float a = 1f - MathF.Exp(-dt * 15f);
        s_smX += dx * a; s_smY += dy * a; s_smZ += dz * a;
    }

    // Project the remote player into screen space on the game thread, after the camera has moved.
    [Callback(typeof(BeginRendering), CallbackType.Pre)]
    public static void OnBeginRendering() {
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

    static void ReadLocalPlayer() {
        try {
            var player = API.GetManagedSingletonT<app.ropeway.PlayerManager>()?.CurrentPlayer;
            if (player == null) { s_localHasPlayer = false; return; }
            var p = player.Transform.Position;
            s_localX = p.x; s_localY = p.y; s_localZ = p.z;
            s_localHasPlayer = true;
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
        ImGui.Checkbox("Show P2 marker", ref s_showMarker);
        ImGui.Checkbox("Marker: other matrix order (try if it's in the wrong place)", ref s_columnMajor);
        ImGui.Text(s_markerOnScreen ? "Marker: on screen" : "Marker: off screen / behind you");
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
        s_lastHeardMs = -1;
        s_pingMs = -1;
        s_remoteHasPlayer = false;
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
        w.Write(s_localX); w.Write(s_localY); w.Write(s_localZ);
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
            case MsgState: {
                uint seq = r.ReadUInt32();
                if (seq <= s_remoteSeq && s_remoteSeq - seq < 1000) return; // old or duplicate
                s_remoteSeq = seq;
                s_remoteHasPlayer = r.ReadBoolean();
                s_remoteX = r.ReadSingle(); s_remoteY = r.ReadSingle(); s_remoteZ = r.ReadSingle();
                break;
            }
            case MsgBye: {
                s_status = "Peer disconnected";
                s_remoteHasPlayer = false;
                if (s_role == Role.Host) lock (s_lock) s_peer = null; // free the slot for a rejoin
                break;
            }
        }
    }
}
