// FakePeer: pretends to be the other player so CoopNet.cs can be tested on one PC.
// Speaks the same protocol as CoopNet.cs (keep ProtocolVersion and message ids in sync).
//
//   dotnet run --project FakePeer                 -> join a game hosting on 127.0.0.1:39500
//   dotnet run --project FakePeer -- join 1.2.3.4 39500
//   dotnet run --project FakePeer -- host 39500   -> host, then press Join in the game
//   add "circle" at the end to walk in a circle instead of following you
//   add "leon" or "claire" to choose how FakePeer looks (default: the other lead from your game)
//
// Default: the fake player copies you 1 second late, 2 m to the side, animation included,
// so its walk cycle matches its movement. "circle" mode moves it on its own.
//
// The fake player walks in a 3 m circle around the game's player (or a fixed point until it knows where you are).
// It echoes the game's own animation back, so the body copies whatever your character is doing.
//
// Keys while it runs (items, step 5):
//   a  ask the game for ammo (like pressing F5 on the other PC)
//   g  give the game 10 rounds for its equipped gun
//   w  pretend FakePeer (Claire) found the MQ 11 SMG, so a Leon game gets the W-870
//   e  pretend FakePeer found the GM 79, so a Leon game gets the Lightning Hawk
//   r  toggle refusing gifts (sends them back, to test the refund path)
//   f / s / o  follow you, stand still, walk in a circle
//   p  play back every story flag recorded in flags.txt (pretend the partner tripped those triggers)
//   x  clear flags.txt
//   h  print the command list
// FakePeer also answers the game's F5 ammo requests by sending what was asked for.
// Every story flag the game sends is printed and appended to flags.txt (next to where you run it).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

static class FakePeer {
    const int ProtocolVersion = 19; // keep in sync with CoopNet.cs
    const byte MsgHello = 1, MsgPing = 2, MsgPong = 3, MsgState = 4, MsgBye = 5, MsgReliable = 6, MsgAck = 7, MsgEnemies = 8;
    const byte EvNotice = 1, EvItemGift = 2, EvGiftRefused = 3, EvAmmoRequest = 4, EvWeaponFound = 5, EvPickupTaken = 6, EvKeysBoxed = 7, EvFlag = 8, EvCutscene = 9, EvDowned = 10, EvRevive = 11, EvSave = 12, EvDoor = 13, EvSummon = 14, EvWorld = 15;
    static uint nextEventId = 1;
    static readonly System.Collections.Generic.HashSet<uint> seenEvents = new();
    static int gameBullet;
    static int gameLooksLike = -1, gameCostume = 1, gameWeapon = 0;
    static int fakeLooksLike = -1;  // -1: the other lead from the game (Claire if the game is Leon); "leon"/"claire" args force it          // ammo item id of the game player's equipped gun
    static int moveMode;  // 0 follow, 1 circle, 2 stand still ('m' cycles)
    static bool standSet; static float standX, standY, standZ, standYaw; static byte[] standAnim;
    static bool refuseGifts;        // 'r' toggles: send every gift straight back, to test refunds

    static UdpClient udp;
    static IPEndPoint peer;
    static readonly object peerLock = new();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static volatile bool running = true;
    static volatile bool connected;
    static bool isHost;
    static double pingMs = -1;
    static float rx, ry, rz;
    static float lastSentX, lastSentY, lastSentZ;
    static readonly object enemyLock = new();
    static List<(Guid id, float x, float y, float z, float yaw, int hp, int kind, uint bank, uint motion, float frame, float speed)> gameEnemies = new();

    // Pretend our copy of the enemy nearest the game's player changed: hp < 0 keeps the game's hp.
    static void SendEnemyChange(IPEndPoint to, string what, Func<int, int> hpChange, float moveBy, bool owned = false, bool newId = false) {
        (Guid id, float x, float y, float z, float yaw, int hp, int kind, uint bank, uint motion, float frame, float speed) best = default; float bestD = float.MaxValue;
        lock (enemyLock) foreach (var e in gameEnemies) {
            float d = (e.x - rx) * (e.x - rx) + (e.z - rz) * (e.z - rz);
            if (e.hp > 0 && d < bestD) { bestD = d; best = e; }
        }
        if (bestD == float.MaxValue) { Console.WriteLine("The game hasn't reported any living enemies near it"); return; }
        int hp = hpChange(best.hp);
        float x = best.x + moveBy, z = best.z;
        // newId: pretend our game gave this enemy a different id (spawned mid-game), so the game must pair it by kind and position
        var id = newId ? new Guid(MD5.HashData(best.id.ToByteArray())) : best.id;
        Send(to, w => { w.Write(MsgEnemies); w.Write((byte)1); w.Write(id.ToByteArray()); w.Write(owned || moveBy != 0); w.Write(x); w.Write(best.y); w.Write(z); w.Write(best.yaw); w.Write(hp); w.Write(best.kind); w.Write(best.bank); w.Write(best.motion); w.Write(best.frame); w.Write(best.speed); });
        Console.WriteLine($"{what}: enemy {best.id.ToString().Substring(0, 8)} {MathF.Sqrt(bestD):F1} m from you, hp {best.hp} -> {hp}{(moveBy != 0 ? $", moved {moveBy} m" : "")}");
    }
    // t: keep telling the game we own this enemy (as a real partner does 5x a second while nearer it)
    static bool fakeDowned, fakeOut;
    static bool followSet; static float followX, followY, followZ, followYaw;
    static int fakeAmmo = 60;
    static Guid chaseId, mimicId; static int chaseTick;
    // y: the claimed enemy copies the animation of another enemy, standing in for "what P2's copy is doing"
    static void ToggleMimic() {
        if (mimicId != Guid.Empty) { mimicId = Guid.Empty; Console.WriteLine("Claimed enemy plays its own animation again"); return; }
        if (chaseId == Guid.Empty) { Console.WriteLine("Press t first to claim an enemy"); return; }
        float bestD = float.MaxValue; (float x, float z) c0 = default;
        lock (enemyLock) {
            foreach (var c in gameEnemies) if (c.id == chaseId) c0 = (c.x, c.z);
            foreach (var c in gameEnemies) {
                if (c.id == chaseId) continue;
                float d = (c.x - c0.x) * (c.x - c0.x) + (c.z - c0.z) * (c.z - c0.z);
                if (d < bestD) { bestD = d; mimicId = c.id; }
            }
        }
        Console.WriteLine(mimicId == Guid.Empty ? "No second enemy nearby to copy" : $"Claimed enemy now copies enemy {mimicId.ToString().Substring(0, 8)}'s animation ({MathF.Sqrt(bestD):F1} m from it)");
    }
    static void ToggleChase() {
        if (chaseId != Guid.Empty) { chaseId = Guid.Empty; mimicId = Guid.Empty; Console.WriteLine("Let go of the enemy; it's the game's again"); return; }
        float bestD = float.MaxValue;
        lock (enemyLock) foreach (var e in gameEnemies) {
            float d = (e.x - rx) * (e.x - rx) + (e.z - rz) * (e.z - rz);
            if (e.hp > 0 && d < bestD) { bestD = d; chaseId = e.id; }
        }
        Console.WriteLine(chaseId == Guid.Empty ? "The game hasn't reported any living enemies near it" : $"Claimed enemy {chaseId.ToString().Substring(0, 8)} ({MathF.Sqrt(bestD):F1} m from you); it should go after FakePeer's body when it can see it");
    }
    static void SendChaseClaim(IPEndPoint to) {
        if (chaseId == Guid.Empty || ++chaseTick % 4 != 0) return;
        (Guid id, float x, float y, float z, float yaw, int hp, int kind, uint bank, uint motion, float frame, float speed) e = default; bool found = false;
        lock (enemyLock) foreach (var c in gameEnemies) if (c.id == chaseId) { e = c; found = true; }
        if (!found || e.hp <= 0) return;
        uint bank = e.bank, motion = e.motion; float frame = e.frame, speed = e.speed;
        if (mimicId != Guid.Empty) lock (enemyLock) foreach (var c in gameEnemies) if (c.id == mimicId) { bank = c.bank; motion = c.motion; frame = c.frame; speed = c.speed; }
        Send(to, w => { w.Write(MsgEnemies); w.Write((byte)1); w.Write(e.id.ToByteArray()); w.Write(true); w.Write(e.x); w.Write(e.y); w.Write(e.z); w.Write(e.yaw); w.Write(e.hp); w.Write(e.kind);
            w.Write(bank); w.Write(motion); w.Write(frame); w.Write(speed); });
    }
    static bool rHas;
    static uint rSeq;
    static int packetsIn;
    static readonly System.Collections.Generic.Queue<(long t, float x, float y, float z, float yaw, byte[] anim)> history = new();
    static readonly object histLock = new();
    static float ryaw;
    static byte[] echoAnim = new byte[] { 0 }; // game's animation layers, sent back so the body copies you

    static int Main(string[] args) {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "join";
        bool host = mode == "host";
        if (Array.Exists(args, a => a.Equals("leon", StringComparison.OrdinalIgnoreCase))) fakeLooksLike = 0;
        if (Array.Exists(args, a => a.Equals("claire", StringComparison.OrdinalIgnoreCase))) fakeLooksLike = 1;
        args = Array.FindAll(args, a => !a.Equals("leon", StringComparison.OrdinalIgnoreCase) && !a.Equals("claire", StringComparison.OrdinalIgnoreCase));
        bool circle = Array.Exists(args, a => a.Equals("circle", StringComparison.OrdinalIgnoreCase));
        moveMode = circle ? 1 : 0;
        if (circle) args = Array.FindAll(args, a => !a.Equals("circle", StringComparison.OrdinalIgnoreCase));
        isHost = host;
        int port = 39500;
        string ip = "127.0.0.1";
        if (host && args.Length > 1) port = int.Parse(args[1]);
        if (!host) {
            if (args.Length > 1) ip = args[1];
            if (args.Length > 2) port = int.Parse(args[2]);
        }

        if (host) {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            Console.WriteLine($"FakePeer hosting on UDP {port}. Press Join in the game with IP 127.0.0.1.");
        } else {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            peer = new IPEndPoint(IPAddress.Parse(ip), port);
            Console.WriteLine($"FakePeer joining {peer}. Press Host in the game first.");
        }
        PrintHelp();

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; running = false; };
        new Thread(ReceiveLoop) { IsBackground = true }.Start();

        uint seq = 0, pingSeq = 0;
        long lastPing = -1000, lastPrint = 0;
        while (running) {
            long now = clock.ElapsedMilliseconds;
            IPEndPoint to;
            lock (peerLock) to = peer;

            if (to != null) {
                float x, y, z, yaw;
                byte[] anim;
                if ((moveMode == 2 || fakeDowned || fakeOut) && standSet) { // standing still, or lying where it went down
                    x = standX; y = standY; z = standZ; yaw = standYaw; anim = standAnim;
                } else if (moveMode == 1 || !rHas) {
                    double t = now / 1000.0;
                    float ox = rHas ? rx : -30f, oy = rHas ? ry : 0f, oz = rHas ? rz : -10f;
                    x = ox + 3f * (float)Math.Cos(t * 0.8); y = oy; z = oz + 3f * (float)Math.Sin(t * 0.8);
                    yaw = (float)Math.Atan2(-Math.Sin(t * 0.8), Math.Cos(t * 0.8));
                    anim = echoAnim;
                } else {
                    // follow like a companion: stay put until you're more than 2.5 m away, then walk after you
                    if (!followSet) { followX = rx + 2f; followY = ry; followZ = rz; followSet = true; }
                    float fdx = rx - followX, fdz = rz - followZ, fd = MathF.Sqrt(fdx * fdx + fdz * fdz);
                    bool moving = fd > 2.5f;
                    if (moving) {
                        float step = MathF.Min(fd - 2.5f, 6f * 0.05f * (fd > 6f ? 3f : 1f)); // walk, or hurry to catch up
                        followX += fdx / fd * step; followZ += fdz / fd * step;
                    }
                    followY += (ry - followY) * 0.3f;
                    if (fd > 15f) { followX = rx - fdx / fd * 2f; followZ = rz - fdz / fd * 2f; followY = ry; } // left far behind: catch up at once
                    x = followX; y = followY; z = followZ;
                    if (fd > 0.01f) followYaw = MathF.Atan2(fdx, fdz); // face you
                    yaw = followYaw;
                    anim = echoAnim; // copies your animation
                }
                if (moveMode != 2) { standX = x; standY = y; standZ = z; standYaw = yaw; standAnim = anim; standSet = true; }
                lastSentX = x; lastSentY = y; lastSentZ = z;
                Send(to, w => { w.Write(MsgState); w.Write(++seq); w.Write(true); w.Write(x); w.Write(y); w.Write(z); w.Write(yaw); w.Write(anim); w.Write(gameBullet);
                    int look = fakeLooksLike >= 0 ? fakeLooksLike : (gameLooksLike == 1 ? 0 : 1);
                    w.Write(look); w.Write(gameCostume);
                    w.Write(gameWeapon); }); // holds the same gun as you, so the body's gun can be checked solo
                SendChaseClaim(to);

                if (now - lastPing >= 1000) {
                    lastPing = now;
                    Send(to, w => { w.Write(MsgPing); w.Write(++pingSeq); w.Write(clock.ElapsedTicks); });
                    if (!host && !connected) Send(to, w => { w.Write(MsgHello); w.Write(ProtocolVersion); });
                }

                if (now - lastPrint >= 1000) {
                    lastPrint = now;
                    string game = rHas ? $"({rx:F2}, {ry:F2}, {rz:F2})" : "no player";
                    string ping = pingMs >= 0 ? $"{pingMs:F1} ms" : "-";
                    Console.WriteLine($"[{(connected ? "connected" : "waiting  ")}] ping {ping,-8} in {packetsIn,-6} game player {game}   me ({x:F2}, {y:F2}, {z:F2})");
                }
            } else if (now - lastPrint >= 2000) {
                lastPrint = now;
                Console.WriteLine("[waiting  ] no game has joined yet");
            }
            if (!Console.IsInputRedirected) {
                while (Console.KeyAvailable) {
                    var key = Console.ReadKey(true).KeyChar;
                    char k = char.ToLowerInvariant(key);
                    if (k == 'h' || k == '?') { PrintHelp(); continue; }
                    if (k == 'f' || k == 's' || k == 'o') {
                        moveMode = k == 'f' ? 0 : k == 'o' ? 1 : 2;
                        Console.WriteLine("Movement: " + (moveMode == 0 ? "follow you" : moveMode == 1 ? "walk in a circle" : "stand still (walk up and look)"));
                        continue;
                    }
                    IPEndPoint p2; lock (peerLock) p2 = peer;
                    if (p2 == null) { Console.WriteLine("Not connected yet"); continue; }
                    switch (k) {
                        case 'a': SendEvent(p2, EvAmmoRequest, w => { w.Write(gameBullet); w.Write(15); }); Console.WriteLine($"Asked the game for ammo item {gameBullet}"); break;
                        case 'g': if (gameBullet == 0) { Console.WriteLine("Game has no gun equipped"); break; }
                                  SendEvent(p2, EvItemGift, w => { w.Write((byte)0); w.Write(gameBullet); w.Write(10); w.Write(0); w.Write("ammo"); }); Console.WriteLine("Gave the game 10 rounds"); break;
                        case 'w': SendEvent(p2, EvWeaponFound, w => { w.Write(21); w.Write("MQ 11 SMG"); }); Console.WriteLine("Told the game we found the MQ 11 SMG (Leon should get the W-870)"); break;
                        case 'e': SendEvent(p2, EvWeaponFound, w => { w.Write(42); w.Write("GM 79 grenade launcher"); }); Console.WriteLine("Told the game we found the GM 79 (Leon should get the Lightning Hawk)"); break;
                        case 'r': refuseGifts = !refuseGifts; Console.WriteLine("Refuse gifts: " + refuseGifts); break;
                        case 'p': {
                            if (!File.Exists("flags.txt")) { Console.WriteLine("No flags.txt yet"); break; }
                            int n = 0;
                            foreach (var line in File.ReadAllLines("flags.txt")) {
                                var parts = line.Split(' ');
                                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var g)) continue;
                                bool v = parts[1] == "True";
                                SendEvent(p2, EvFlag, w => { w.Write(g.ToByteArray()); w.Write(v); });
                                n++;
                            }
                            Console.WriteLine($"Played back {n} flags, as if the partner tripped them");
                            break;
                        }
                        case 'v': {
                            float cx = lastSentX, cy = lastSentY, cz = lastSentZ;
                            SendEvent(p2, EvCutscene, w => { w.Write(true); w.Write(10001); w.Write("FakePeer test cutscene"); w.Write(cx); w.Write(cy); w.Write(cz); });
                            Console.WriteLine($"Started a pretend cutscene at ({cx:F1}, {cy:F1}, {cz:F1}). The game should offer F7 / F8");
                            break;
                        }
                        case 'b': SendEvent(p2, EvCutscene, w => { w.Write(false); w.Write(0); w.Write(""); w.Write(0f); w.Write(0f); w.Write(0f); }); Console.WriteLine("Ended the pretend cutscene"); break;
                        case 'k': SendEnemyChange(p2, "Killed", hp => 0, 0); break;
                        case 'j': SendEnemyChange(p2, "Shot", hp => hp / 2, 0); break;
                        case 'n': SendEnemyChange(p2, "Moved", hp => hp, 3f); break;
                        case 't': ToggleChase(); break;
                        case 'y': ToggleMimic(); break;
                        case 'm': fakeAmmo = 60; Console.WriteLine("FakePeer's pretend ammo refilled to 60"); break;
                        case 'd': fakeDowned = !fakeDowned; { byte st = (byte)(fakeDowned ? 1 : 0); SendEvent(p2, EvDowned, w => w.Write(st)); }
                                  Console.WriteLine(fakeDowned ? "FakePeer is down: walk up to Claire, look at her and hold E (or A) for 3 s" : "FakePeer got up on its own"); break;
                        case 'c': SendEvent(p2, EvSave, w => w.Write((byte)0)); Console.WriteLine("Told the game FakePeer saved (as host): a guest game autosaves now"); break;
                        case 'z': fakeOut = !fakeOut; fakeDowned = false; { byte st = (byte)(fakeOut ? 3 : 0); SendEvent(p2, EvDowned, w => w.Write(st)); }
                                  Console.WriteLine(fakeOut ? "FakePeer is OUT: Claire vanishes; press F9 in game to bring her back (costs a healing item)" : "FakePeer came back on its own"); break;
                        case 'l': SendEvent(p2, EvRevive, w => { w.Write(lastSentX); w.Write(lastSentY); w.Write(lastSentZ); }); Console.WriteLine("Picked the game's player up / brought them back next to FakePeer"); break;
                        case 'u': SendEnemyChange(p2, "Halved under a different id", hp => hp / 2, 0, newId: true); break;
                        case 'x': File.WriteAllText("flags.txt", ""); Console.WriteLine("Cleared flags.txt"); break;
                    }
                }
            }
            Thread.Sleep(50); // 20 updates a second, same as the plugin
        }

        IPEndPoint last;
        lock (peerLock) last = peer;
        if (last != null) Send(last, w => w.Write(MsgBye));
        udp.Close();
        return 0;
    }

    static void Send(IPEndPoint to, Action<BinaryWriter> build) {
        try {
            using var ms = new MemoryStream(64);
            using (var w = new BinaryWriter(ms)) build(w);
            var buf = ms.ToArray();
            udp.Send(buf, buf.Length, to);
        } catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    // Reliable events: no resend bookkeeping here, just send three copies; the game drops duplicates.
    static void SendEvent(IPEndPoint to, byte ev, Action<BinaryWriter> body) {
        uint id = nextEventId++;
        for (int i = 0; i < 3; i++) {
            Send(to, w => { w.Write(MsgReliable); w.Write(id); w.Write(ev); body(w); });
            Thread.Sleep(30);
        }
    }

    static void PrintHelp() {
        Console.WriteLine(@"
FakePeer debug commands (click this window, then press a key):
  Movement   f  follow you (default)     s  stand still     o  walk in a circle
  Items      w  'found' MQ 11 SMG -> game gets the W-870
             e  'found' GM 79     -> game gets the Lightning Hawk
             g  give the game 10 rounds for its gun
             a  ask the game for ammo (like F5)
             r  refuse gifts on/off (tests items coming back)
  Enemies    k  kill the enemy nearest you      j  halve its health
             n  move it 3 m (as if P2 owned it and it walked)
             t  claim the enemy nearest you, like a real P2 who is nearer it (press again to let go)
             y  the claimed enemy copies another zombie's animation (tests grab/attack sync)
  Ammo       m  refill FakePeer's pretend ammo (it starts with 60 and answers F5 with up to half)
  Downed     d  FakePeer goes down (press again to get up)     l  pick the game's player back up (or bring them back when out)
             z  FakePeer is out (bled out); the game brings it back with F9
  Saves      c  pretend FakePeer (as host) saved: a guest game autosaves too  (start FakePeer with host so the game joins as guest)
             u  halve its health using a different id (tests pairing of mid-game spawns)
  Cutscenes  v  start a pretend cutscene where FakePeer stands (game gets the F7/F8 prompt)
             b  end it
  Story      p  play back the flags saved in flags.txt
             x  clear flags.txt
  Other      h  show this list again     Ctrl+C  quit
");
    }

    static void HandleEvent(BinaryReader r, IPEndPoint src) {
        byte ev = r.ReadByte();
        switch (ev) {
            case EvNotice: Console.WriteLine("Game says: " + r.ReadString()); break;
            case EvSummon: Console.WriteLine($"The game asked FakePeer to come to ({r.ReadSingle():F1}, {r.ReadSingle():F1}, {r.ReadSingle():F1})"); break;
            case EvWorld: {
                byte kind = r.ReadByte(); string name = r.ReadString(); r.ReadSingle(); r.ReadSingle(); r.ReadSingle(); int a = r.ReadInt32(); r.ReadInt32();
                string what = kind switch { 1 => $"pulled lever {name} {(a != 0 ? "up" : "down")}", 2 => $"used item {a} on {name}", 3 => $"found file {a}", 4 => $"found map {a}", _ => "did something" };
                Console.WriteLine("The game " + what);
                break;
            }
            case EvDoor: {
                byte kind = r.ReadByte(); string name = r.ReadString(); r.ReadSingle(); r.ReadSingle(); r.ReadSingle();
                bool en = r.ReadBoolean(); int side = r.ReadInt32(); bool full = r.ReadBoolean();
                Console.WriteLine(kind == 0 ? $"The game unlocked door {name}" : $"The game pushed door {name} {(en ? "open" : "shut")} (side {side}{(full ? ", all the way" : "")})");
                break;
            }
            case EvSave: Console.WriteLine(r.ReadByte() == 0 ? "The game (host) saved; a real guest would autosave now" : "The game (guest) tried to save and asks the host to save (press c)"); break;
            case EvDowned: {
                byte st = r.ReadByte();
                Console.WriteLine(st == 1 ? "The game's player is DOWN (press l to pick them up)" : st == 0 ? "The game's player is back up"
                    : st == 3 ? "The game's player is OUT and watching FakePeer (press l to bring them back)" : "The game's player died for real");
                break;
            }
            case EvRevive:
                r.ReadSingle(); r.ReadSingle(); r.ReadSingle();
                Console.WriteLine(fakeOut ? "The game brought FakePeer back (used a healing item)" : "The game picked FakePeer back up");
                if (fakeOut) followSet = false; // brought back: appear right next to the game's player, no walking over
                fakeDowned = false; fakeOut = false;
                break;
            case EvItemGift: {
                byte kind = r.ReadByte(); int id = r.ReadInt32(); int n = r.ReadInt32(); int bullet = r.ReadInt32(); string name = r.ReadString();
                Console.WriteLine($"Game gave us {(kind == 1 ? "weapon" : "item")} {name} (id {id}) x{n}");
                if (refuseGifts) {
                    SendEvent(src, EvGiftRefused, w => { w.Write(kind); w.Write(id); w.Write(n); w.Write(bullet); w.Write(name); });
                    Console.WriteLine("  ...and sent it back (refuse mode)");
                }
                break;
            }
            case EvGiftRefused: {
                r.ReadByte(); r.ReadInt32(); int n = r.ReadInt32(); r.ReadInt32(); string name = r.ReadString();
                Console.WriteLine($"Game had no room and returned {name} x{n}");
                break;
            }
            case EvAmmoRequest: {
                int bullet = r.ReadInt32(); int want = r.ReadInt32();
                // FakePeer has no real inventory; it pretends to carry 60 rounds and gives up to half, like the game does
                int give = Math.Min(want, Math.Max(fakeAmmo / 2, Math.Min(fakeAmmo, 1)));
                if (give <= 0) {
                    Console.WriteLine($"Game asked for {want} of ammo item {bullet}; FakePeer is out (press m to refill)");
                    SendEvent(src, EvNotice, w => w.Write("P2 has no ammo for that gun"));
                    break;
                }
                fakeAmmo -= give;
                Console.WriteLine($"Game asked for {want} of ammo item {bullet}; sending {give} ({fakeAmmo} left)");
                SendEvent(src, EvItemGift, w => { w.Write((byte)0); w.Write(bullet); w.Write(give); w.Write(0); w.Write("ammo"); });
                break;
            }
            case EvWeaponFound: {
                int wt = r.ReadInt32(); string name = r.ReadString();
                Console.WriteLine($"Game found weapon {name} ({wt})");
                break;
            }
            case EvPickupTaken: {
                uint key = r.ReadUInt32(); int item = r.ReadInt32(); int wt = r.ReadInt32();
                Console.WriteLine($"Game picked up item {item}{(wt > 0 ? $" / weapon {wt}" : "")} (spot {key:x8}); a real partner's copy would vanish now");
                if (item >= 67 && wt <= 0) Console.WriteLine("  (key item: the game now holds it; if FakePeer quits, it would land in our item box)");
                break;
            }
            case EvCutscene: {
                bool start = r.ReadBoolean(); int id = r.ReadInt32(); string name = r.ReadString(); r.ReadSingle(); r.ReadSingle(); r.ReadSingle();
                Console.WriteLine(start ? $"Game started cutscene {name} ({id}); a real partner would get the F7 join prompt" : "Game's cutscene ended");
                break;
            }
            case EvFlag: {
                var g = new Guid(r.ReadBytes(16)); bool v = r.ReadBoolean();
                Console.WriteLine($"Game set story flag {g} = {v}");
                File.AppendAllText("flags.txt", $"{g} {v}{Environment.NewLine}");
                break;
            }
            case EvKeysBoxed: {
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) { int id = r.ReadInt32(); int c = r.ReadInt32(); Console.WriteLine($"Game handed back our key item {id} x{c} (it kept it safe while we were away)"); }
                break;
            }
        }
    }

    static void ReceiveLoop() {
        var from = new IPEndPoint(IPAddress.Any, 0);
        while (running) {
            byte[] data;
            try { data = udp.Receive(ref from); }
            catch (SocketException) { continue; }
            catch { break; }

            try {
                using var r = new BinaryReader(new MemoryStream(data));
                byte type = r.ReadByte();
                lock (peerLock) {
                    if (peer == null) {
                        if (type != MsgHello) continue;
                        peer = new IPEndPoint(from.Address, from.Port);
                    }
                }
                Interlocked.Increment(ref packetsIn);
                var src = new IPEndPoint(from.Address, from.Port);
                switch (type) {
                    case MsgHello: {
                        int v = r.ReadInt32();
                        if (v != ProtocolVersion) { Console.WriteLine($"Version mismatch: game {v}, FakePeer {ProtocolVersion}"); break; }
                        if (!connected) Console.WriteLine($"Connected to game at {src}");
                        connected = true;
                        if (isHost) Send(src, w => { w.Write(MsgHello); w.Write(ProtocolVersion); }); // only the host answers, or two hellos bounce forever
                        break;
                    }
                    case MsgPing: {
                        uint s = r.ReadUInt32(); long ticks = r.ReadInt64();
                        Send(src, w => { w.Write(MsgPong); w.Write(s); w.Write(ticks); });
                        break;
                    }
                    case MsgPong: {
                        r.ReadUInt32();
                        pingMs = (clock.ElapsedTicks - r.ReadInt64()) * 1000.0 / Stopwatch.Frequency;
                        break;
                    }
                    case MsgState: {
                        uint s = r.ReadUInt32();
                        if (s <= rSeq && rSeq - s < 1000) break;
                        rSeq = s;
                        rHas = r.ReadBoolean();
                        rx = r.ReadSingle(); ry = r.ReadSingle(); rz = r.ReadSingle();
                        ryaw = r.ReadSingle();
                        int nl = Math.Min((int)r.ReadByte(), 4);
                        var anim = new byte[1 + nl * 16];
                        anim[0] = (byte)nl;
                        r.Read(anim, 1, nl * 16);
                        echoAnim = anim;
                        lock (histLock) history.Enqueue((clock.ElapsedMilliseconds, rx, ry, rz, ryaw, anim));
                        gameBullet = r.ReadInt32();
                        gameLooksLike = r.ReadInt32(); int gc = r.ReadInt32(); if (gc >= 0) gameCostume = gc;
                        if (r.BaseStream.Length - r.BaseStream.Position >= 4) gameWeapon = r.ReadInt32();
                        break;
                    }
                    case MsgReliable: {
                        uint id = r.ReadUInt32();
                        Send(src, w => { w.Write(MsgAck); w.Write(id); });
                        if (!seenEvents.Add(id)) break;
                        HandleEvent(r, src);
                        break;
                    }
                    case MsgAck: r.ReadUInt32(); break;
                    case MsgEnemies: {
                        int n = r.ReadByte();
                        var list = new List<(Guid id, float x, float y, float z, float yaw, int hp, int kind, uint bank, uint motion, float frame, float speed)>();
                        for (int i = 0; i < n; i++) {
                            var id = new Guid(r.ReadBytes(16)); r.ReadBoolean();
                            float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle(), yaw = r.ReadSingle(); int hp = r.ReadInt32(); int kind = r.ReadInt32();
                            uint bank = r.ReadUInt32(), motion = r.ReadUInt32(); float frame = r.ReadSingle(), speed = r.ReadSingle();
                            list.Add((id, x, y, z, yaw, hp, kind, bank, motion, frame, speed));
                        }
                        lock (enemyLock) gameEnemies = list;
                        break;
                    }
                    case MsgBye:
                        Console.WriteLine("Game disconnected");
                        connected = false; rHas = false;
                        lock (peerLock) peer = null;
                        break;
                }
            } catch { }
        }
    }
}
