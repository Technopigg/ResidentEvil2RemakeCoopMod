// CoopNet.cs - step 3 of the RE2 co-op mod: the network link.
// One PC hosts, the other joins by IP. They exchange a hello, measure ping, and send
// each other's player position 20 times a second. Nothing is drawn in the world yet:
// the remote position is shown in the REFramework menu (Insert) under "Co-op Net".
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
        if (s_role == Role.None) return;

        long now = s_clock.ElapsedMilliseconds;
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
