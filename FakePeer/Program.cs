// FakePeer: pretends to be the other player so CoopNet.cs can be tested on one PC.
// Speaks the same protocol as CoopNet.cs (keep ProtocolVersion and message ids in sync).
//
//   dotnet run --project FakePeer                 -> join a game hosting on 127.0.0.1:39500
//   dotnet run --project FakePeer -- join 1.2.3.4 39500
//   dotnet run --project FakePeer -- host 39500   -> host, then press Join in the game
//   add "circle" at the end to walk in a circle instead of following you
//
// Default: the fake player copies you 1 second late, 2 m to the side, animation included,
// so its walk cycle matches its movement. "circle" mode moves it on its own.
//
// The fake player walks in a 3 m circle around the game's player (or a fixed point until it knows where you are).
// It echoes the game's own animation back, so the body copies whatever your character is doing.

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

static class FakePeer {
    const int ProtocolVersion = 3; // keep in sync with CoopNet.cs
    const byte MsgHello = 1, MsgPing = 2, MsgPong = 3, MsgState = 4, MsgBye = 5;

    static UdpClient udp;
    static IPEndPoint peer;
    static readonly object peerLock = new();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static volatile bool running = true;
    static volatile bool connected;
    static bool isHost;
    static double pingMs = -1;
    static float rx, ry, rz;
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
        bool circle = Array.Exists(args, a => a.Equals("circle", StringComparison.OrdinalIgnoreCase));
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
        Console.WriteLine("Ctrl+C to quit.\n");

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
                if (circle || !rHas) {
                    double t = now / 1000.0;
                    float ox = rHas ? rx : -30f, oy = rHas ? ry : 0f, oz = rHas ? rz : -10f;
                    x = ox + 3f * (float)Math.Cos(t * 0.8); y = oy; z = oz + 3f * (float)Math.Sin(t * 0.8);
                    yaw = (float)Math.Atan2(-Math.Sin(t * 0.8), Math.Cos(t * 0.8));
                    anim = echoAnim;
                } else {
                    // replay where you were 1 s ago, shifted 2 m to your right
                    (long t, float x, float y, float z, float yaw, byte[] anim) h;
                    lock (histLock) {
                        while (history.Count > 1 && now - history.Peek().t > 1000) history.Dequeue();
                        h = history.Count > 0 ? history.Peek() : (now, rx, ry, rz, ryaw, echoAnim);
                    }
                    x = h.x + 2f * (float)Math.Cos(h.yaw); y = h.y; z = h.z - 2f * (float)Math.Sin(h.yaw);
                    yaw = h.yaw; anim = h.anim;
                }
                Send(to, w => { w.Write(MsgState); w.Write(++seq); w.Write(true); w.Write(x); w.Write(y); w.Write(z); w.Write(yaw); w.Write(anim); });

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
