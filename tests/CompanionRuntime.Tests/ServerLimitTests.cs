using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using HPGMissionCompanion;

// Issues 130 (aggregate message size) and 131 (handshake/frame deadlines, client cap) of the pre-stable audit, on a real loopback socket.
internal static class ServerLimitTests
{
    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    static TcpClient Connect(int port, bool handshake)
    {
        var c = new TcpClient(); c.Connect(IPAddress.Loopback, port);
        if (!handshake) return c;
        var s = c.GetStream();
        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        s.Write(request, 0, request.Length);
        var buffer = new byte[512]; var total = 0;
        s.ReadTimeout = 3000;
        while (total < 4 || Encoding.ASCII.GetString(buffer, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0) total += s.Read(buffer, total, buffer.Length - total);
        return c;
    }

    static byte[] Frame(bool fin, int opcode, byte[] payload)
    {
        var frame = new List<byte> { (byte)((fin ? 0x80 : 0) | opcode) };
        if (payload.Length < 126) frame.Add((byte)(0x80 | payload.Length));
        else if (payload.Length < 65536) { frame.Add(0x80 | 126); frame.Add((byte)(payload.Length >> 8)); frame.Add((byte)payload.Length); }
        else { frame.Add(0x80 | 127); for (int i = 7; i >= 0; i--) frame.Add((byte)((long)payload.Length >> (8 * i))); }
        frame.AddRange(new byte[4]);
        frame.AddRange(payload);
        return frame.ToArray();
    }

    static bool ClosedWithin(TcpClient c, int ms)
    {
        var s = c.GetStream(); s.ReadTimeout = ms;
        try { var b = new byte[16]; return s.Read(b, 0, b.Length) <= 0; }
        catch (IOException ex) { return !(ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.TimedOut); }
    }

    public static void Run(Action<bool, string> check)
    {
        var oldLog = Ctx.Log; var logs = new List<string>();
        Ctx.Log = line => { lock (logs) logs.Add(line); };
        var server = new Server { MaxClients = 3, HandshakeTimeoutMs = 500, FrameStallTimeoutMs = 500 };
        var received = new List<int>();
        server.OnMessage = text => { lock (received) received.Add(text.Length); };
        int port = FreePort();
        server.Start(port, false);
        try
        {
            // 130 C02: fragments below the cap still dispatch once, as one message.
            using (var ok = Connect(port, true))
            {
                var half = new string('a', 300 * 1024);
                var s = ok.GetStream();
                var f1 = Frame(false, 1, Encoding.ASCII.GetBytes(half)); s.Write(f1, 0, f1.Length);
                var f2 = Frame(true, 0, Encoding.ASCII.GetBytes(half)); s.Write(f2, 0, f2.Length);
                for (int i = 0; i < 100 && received.Count == 0; i++) Thread.Sleep(20);
                lock (received) check(received.Count == 1 && received[0] == 600 * 1024, "130 C02: a fragmented message below the cap is dispatched once");
            }
            // 130 C01/C03: every frame is under the frame cap, the sum is not: the connection is closed with one diagnostic.
            using (var big = Connect(port, true))
            {
                var s = big.GetStream();
                var chunk = new byte[600 * 1024];
                try { var f = Frame(false, 1, chunk); s.Write(f, 0, f.Length); f = Frame(false, 0, chunk); s.Write(f, 0, f.Length); } catch (IOException) { }
                check(ClosedWithin(big, 3000), "130 C01: fragments whose sum exceeds the message cap close the connection");
                Thread.Sleep(100);
                lock (logs) check(logs.Count(l => l.Contains("message too large")) == 1, "130 C03: one diagnostic names the limit");
                lock (received) check(received.Count == 1, "130 C01: the oversized message is never dispatched");
            }
            // 131 C01: a peer that never completes the handshake is cut.
            using (var idle = Connect(port, false))
                check(ClosedWithin(idle, 3000), "131 C01: a stalled handshake is closed after the deadline");
            // 131 C03: a frame header that never completes is cut.
            using (var partial = Connect(port, true))
            {
                partial.GetStream().Write(new byte[] { 0x81 }, 0, 1);
                check(ClosedWithin(partial, 3000), "131 C03: a partial frame cannot hold the connection");
            }
            // 131 C04: a healthy connection that is silent between messages stays open and still works.
            using (var quiet = Connect(port, true))
            {
                Thread.Sleep(1200);
                var s = quiet.GetStream(); var f = Frame(true, 1, Encoding.ASCII.GetBytes("late"));
                s.Write(f, 0, f.Length);
                for (int i = 0; i < 100; i++) { lock (received) if (received.Count == 2) break; Thread.Sleep(20); }
                lock (received) check(received.Count == 2 && received[1] == 4, "131 C04: an idle healthy connection stays open past the handshake deadline");
            }
            // 131 C02: the client cap is enforced before a thread is made for the new peer.
            var held = new List<TcpClient>();
            try
            {
                for (int i = 0; i < 3; i++) held.Add(Connect(port, true));
                using (var extra = Connect(port, false))
                    check(ClosedWithin(extra, 3000), "131 C02: a connection above the cap is refused");
                lock (logs) check(logs.Any(l => l.Contains("Too many connections")), "131 C02: the refusal is logged");
                held[0].Close();
                Thread.Sleep(300);
                using (var again = Connect(port, true))
                    check(again.Connected, "131 C04: after a client leaves a new one is accepted");
            }
            finally { foreach (var c in held) c.Close(); }
        }
        finally { server.Stop(); Ctx.Log = oldLog; }
    }
}
