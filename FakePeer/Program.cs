// FakePeer: pretends to be the other player so CoopNet.cs can be tested on one PC.
// Speaks the same protocol as CoopNet.cs (keep ProtocolVersion and message ids in sync).
//
//   dotnet run --project FakePeer                 -> join a game hosting on 127.0.0.1:39500
//   dotnet run --project FakePeer -- join 1.2.3.4 39500
//   dotnet run --project FakePeer -- host 39500   -> host, then press Join in the game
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
    static byte[] echoAnim = new byte[] { 0 }; // game's animation layers, sent back so the body copies you

    static int Main(string[] args) {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "join";
        bool host = mode == "host";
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
                // walk in a circle
                double t = now / 1000.0;
                float ox = rHas ? rx : -30f, oy = rHas ? ry : 0f, oz = rHas ? rz : -10f;
                float x = ox + 3f * (float)Math.Cos(t * 0.8), y = oy, z = oz + 3f * (float)Math.Sin(t * 0.8);
                float yaw = (float)Math.Atan2(-Math.Sin(t * 0.8), Math.Cos(t * 0.8)); // face along the circle (+Z forward)
                Send(to, w => { w.Write(MsgState); w.Write(++seq); w.Write(true); w.Write(x); w.Write(y); w.Write(z); w.Write(yaw); w.Write(echoAnim); });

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
                        r.ReadSingle(); // yaw
                        int nl = Math.Min((int)r.ReadByte(), 4);
                        var anim = new byte[1 + nl * 16];
                        anim[0] = (byte)nl;
                        r.Read(anim, 1, nl * 16);
                        echoAnim = anim;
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
