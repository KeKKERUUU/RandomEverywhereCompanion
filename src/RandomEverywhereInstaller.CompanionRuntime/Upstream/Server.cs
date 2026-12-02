// HPG Mission Companion - WebSocket server compatible with the HPG voice server protocol (localhost:5997).
//   {"Text":"...", "Interrupt":true}   speak (tags allowed), Interrupt cancels what is playing and queued
//   {"FileName":"x.wav"}               play audio\x.wav
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    internal sealed class Server
    {
        readonly List<TcpClient> clients = new List<TcpClient>();
        TcpListener listener;
        volatile bool stopping;
        public bool AllowFileMessages = true;

        // Resource limits of the loopback endpoint. A healthy simulator connection may stay silent for hours between messages, so only a connection that
        // starts something (the handshake, a frame) and does not finish it is cut; the number of connections is bounded before a thread is created.
        internal const int MaxMessageBytes = 1024 * 1024;          // one frame and also the sum of the fragments of one message
        internal Action<string> OnMessage;                         // tests: receives each complete message instead of the player
        internal int MaxClients = 8;
        internal int HandshakeTimeoutMs = 10000;
        internal int FrameStallTimeoutMs = 15000;

        // A socket of .NET Framework can be inherited by the programs this one starts (Process.Start with UseShellExecute false: the setup of an update, Piper, the
        // index tool). The child then keeps the port after this program has stopped the service and ended (the update of 0.30: the owner of the port was the old
        // program, already gone, and the new program held the inherited copy until it was closed). Both the listening socket and the accepted ones are made
        // not inheritable.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        const uint HandleFlagInherit = 1;

        static void NoInherit(Socket s)
        {
            try { if (s != null) SetHandleInformation(s.Handle, HandleFlagInherit, 0); } catch (Exception) { }
        }

        static bool PortFree(int port)
        {
            try { TcpListener t = new TcpListener(IPAddress.Loopback, port); t.Start(); t.Stop(); return true; }
            catch (SocketException) { return false; }
        }

        static int AnyFreePort()
        {
            TcpListener t = new TcpListener(IPAddress.Loopback, 0); t.Start();
            int p = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); return p;
        }

        // --port-leak-test <report>: a program that the service starts must not keep the port after the service stopped (the update of 0.30 left the port busy)
        public static int LeakTest(string report)
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;
            Ctx.Log = delegate (string s) { };
            // 1. an ordinary listener is inherited by a child that outlives it: the port stays busy (what happened)
            int pa = AnyFreePort();
            TcpListener plain = new TcpListener(IPAddress.Loopback, pa); plain.Start();
            System.Diagnostics.Process childA = StartChild();
            plain.Stop();
            bool leaked = !PortFree(pa);
            sb.AppendLine((leaked ? "INFO" : "INFO") + " ordinary listener, child alive, listener stopped: port " + (leaked ? "BUSY (the leak this test guards against)" : "free (the system did not leak it)"));
            try { childA.Kill(); } catch (Exception) { }
            // 2. the Server of the program: the same, the port must be free right after Stop
            int pb = AnyFreePort();
            Server srv = new Server(); srv.Start(pb, false);
            System.Diagnostics.Process childB = StartChild();
            try { srv.listener.Stop(); } catch (Exception) { }
            bool freeB = PortFree(pb);
            sb.AppendLine((freeB ? "PASS" : "FAIL") + " Server: a child that outlives the service does not keep the port");
            if (!freeB) ok = false;
            try { childB.Kill(); } catch (Exception) { }
            // 3. a connection that the Server accepted is not inherited either
            int pc = AnyFreePort();
            Server srv2 = new Server(); srv2.Start(pc, false);
            TcpClient cli = new TcpClient(); cli.Connect(IPAddress.Loopback, pc);
            Thread.Sleep(400);
            System.Diagnostics.Process childC = StartChild();
            try { srv2.listener.Stop(); } catch (Exception) { }
            lock (srv2.clients) { foreach (TcpClient c in srv2.clients) { try { c.Close(); } catch (Exception) { } } }
            cli.Close();
            Thread.Sleep(300);
            bool freeC = PortFree(pc);
            sb.AppendLine((freeC ? "PASS" : "FAIL") + " Server: a connection accepted before the child started is not kept by the child");
            if (!freeC) ok = false;
            try { childC.Kill(); } catch (Exception) { }
            sb.AppendLine(ok ? "ALL PASS" : "FAILED");
            File.WriteAllText(report, sb.ToString());
            return ok ? 0 : 1;
        }

        static System.Diagnostics.Process StartChild()
        {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            return System.Diagnostics.Process.Start(psi);
        }

        // listenAll false: 127.0.0.1 only. The mission connects to localhost, and a program that listens on the loopback address only does not make
        // Windows Firewall ask to open the port (the question that came at every start with 0.0.0.0, even though the mission works without the answer)
        public void Start(int port, bool listenAll)
        {
            stopping = false;
            listener = new TcpListener(listenAll ? IPAddress.Any : IPAddress.Loopback, port);
            listener.Start();
            NoInherit(listener.Server);
            Ctx.Log("[SERVER] Started on " + (listenAll ? "0.0.0.0" : "127.0.0.1") + ":" + port);
            Thread accept = new Thread(AcceptLoop);
            accept.IsBackground = true;
            accept.Start();
        }

        public void Stop()
        {
            stopping = true;
            try { listener.Stop(); } catch (Exception) { }
            lock (clients)
            {
                foreach (TcpClient c in clients) { try { c.Close(); } catch (Exception) { } }
                clients.Clear();
            }
            if (Ctx.Player != null) Ctx.Player.CancelAll();
            Ctx.Log("[SERVER] Stopped");
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    NoInherit(client.Client);
                    bool full;
                    lock (clients) { full = clients.Count >= MaxClients; if (!full) clients.Add(client); }
                    if (full)
                    {
                        Ctx.Log("[ERROR] Too many connections (limit " + MaxClients + "): the new client was refused");
                        try { client.Close(); } catch (Exception) { }
                        continue;
                    }
                    Ctx.Log("[ACCEPT] client " + client.Client.RemoteEndPoint);
                    Thread t = new Thread(delegate () { ClientLoop(client); });
                    t.IsBackground = true;
                    t.Start();
                }
                catch (Exception)
                {
                    if (stopping) break;
                }
            }
        }

        void ClientLoop(TcpClient client)
        {
            string remote = "";
            try { remote = client.Client.RemoteEndPoint.ToString(); } catch (Exception) { }
            try
            {
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = HandshakeTimeoutMs;
                if (!Handshake(stream)) return;
                List<byte> fragments = new List<byte>();
                while (!stopping)
                {
                    stream.ReadTimeout = Timeout.Infinite;        // waiting for the next message may last as long as the flight
                    int b0 = stream.ReadByte();
                    if (b0 < 0) break;
                    stream.ReadTimeout = FrameStallTimeoutMs;     // a frame that has begun must arrive
                    int b1 = stream.ReadByte();
                    if (b0 < 0 || b1 < 0) break;
                    bool fin = (b0 & 0x80) != 0;
                    int opcode = b0 & 0x0f;
                    bool masked = (b1 & 0x80) != 0;
                    ulong length = (ulong)(b1 & 0x7f);
                    if (length == 126) { byte[] e = ReadExact(stream, 2); length = (ulong)((e[0] << 8) | e[1]); }
                    else if (length == 127) { byte[] e = ReadExact(stream, 8); length = 0; foreach (byte x in e) length = (length << 8) | x; }
                    if (length > MaxMessageBytes || (ulong)fragments.Count + length > MaxMessageBytes) { Ctx.Log("[ERROR] message too large (limit " + MaxMessageBytes + " bytes): connection closed"); fragments.Clear(); break; }
                    byte[] mask = masked ? ReadExact(stream, 4) : null;
                    byte[] payload = ReadExact(stream, (int)length);
                    if (mask != null) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];

                    if (opcode == 8) { SendFrame(stream, 8, payload); break; }
                    if (opcode == 9) { SendFrame(stream, 10, payload); continue; }
                    if (opcode == 10) continue;
                    if (opcode == 1 || opcode == 0)
                    {
                        fragments.AddRange(payload);
                        if (fin)
                        {
                            string text = Encoding.UTF8.GetString(fragments.ToArray());
                            fragments.Clear();
                            if (text.Length > 0) { if (OnMessage != null) OnMessage(text); else Handle(text); }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!stopping) ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] Client: " + ex.Message));
            }
            finally
            {
                Ctx.Log("[DISCONNECT] client " + remote);
                lock (clients) { clients.Remove(client); }
                try { client.Close(); } catch (Exception) { }
            }
        }

        bool Handshake(NetworkStream stream)
        {
            List<byte> head = new List<byte>();
            while (true)
            {
                int b = stream.ReadByte();
                if (b < 0) return false;
                head.Add((byte)b);
                int n = head.Count;
                if (n >= 4 && head[n - 4] == 13 && head[n - 3] == 10 && head[n - 2] == 13 && head[n - 1] == 10) break;
                if (n > 16384) return false;
            }
            string request = Encoding.UTF8.GetString(head.ToArray());
            if (!Regex.IsMatch(request, "^GET", RegexOptions.IgnoreCase)) return false;
            Match key = Regex.Match(request, "Sec-WebSocket-Key: (.*)", RegexOptions.IgnoreCase);
            if (!key.Success) return false;
            string accept = Convert.ToBase64String(SHA1.Create().ComputeHash(Encoding.UTF8.GetBytes(key.Groups[1].Value.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            byte[] response = Encoding.UTF8.GetBytes("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
            stream.Write(response, 0, response.Length);
            return true;
        }

        static byte[] ReadExact(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            int done = 0;
            while (done < count)
            {
                int n = stream.Read(buffer, done, count - done);
                if (n <= 0) throw new IOException("connection closed");
                done += n;
            }
            return buffer;
        }

        static void SendFrame(NetworkStream stream, int opcode, byte[] payload)
        {
            int n = Math.Min(payload.Length, 125);
            byte[] frame = new byte[2 + n];
            frame[0] = (byte)(0x80 | opcode);
            frame[1] = (byte)n;
            Array.Copy(payload, 0, frame, 2, n);
            stream.Write(frame, 0, frame.Length);
        }

        static string Field(Dictionary<string, object> map, string name)
        {
            foreach (KeyValuePair<string, object> kv in map)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && kv.Value != null) return Convert.ToString(kv.Value);
            return null;
        }

        static bool Flag(Dictionary<string, object> map, string name)
        {
            string v = Field(map, name);
            if (v == null) return false;
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        void Handle(string raw)
        {
            Handle(raw, (text, interrupt) => Ctx.Player.EnqueueText(text, interrupt),
                (path, interrupt) => Ctx.Player.EnqueueFile(path, interrupt), () => Ctx.Player.CancelAll());
        }

        // Exercise the production protocol dispatcher without starting a player or listener.
        internal void Handle(string raw, Action<string, bool> enqueueText,
            Action<string, bool> enqueueFile, Action cancel)
        {
            Ctx.Log("[RAW] " + raw);
            try
            {
                Dictionary<string, object> map = new JavaScriptSerializer().DeserializeObject(raw) as Dictionary<string, object>;
                if (map == null) { Ctx.Log("[ERROR] MSG NOT IMPLEMENTED: " + raw); return; }
                bool interrupt = Flag(map, "Interrupt");
                string speech = Field(map, "Text");
                string file = Field(map, "FileName");
                if (!AllowFileMessages && !string.IsNullOrEmpty(file))
                {
                    Ctx.Log("[MODE] A recorded-file request was ignored in synthetic mode.");
                    return;
                }
                if (interrupt) Ctx.Log("[INTERRUPT]");
                if (!string.IsNullOrWhiteSpace(speech))
                {
                    enqueueText(speech, interrupt);
                }
                else if (!string.IsNullOrWhiteSpace(file))
                {
                    string name = file.Replace("\\", "").Replace("..", "");
                    string path = Path.GetFullPath(Path.Combine(Ctx.AudioDir, name));
                    path = AppSounds.Locate(path);
                    if (path == null) { Ctx.Log("[ERROR] File does not exist: " + name); return; }
                    Ctx.Log("[PLAY] " + name);
                    enqueueFile(path, interrupt);
                }
                else if (interrupt)
                {
                    cancel();
                }
                else
                {
                    Ctx.Log("[ERROR] MSG NOT IMPLEMENTED: " + raw);
                }
            }
            catch (Exception ex)
            {
                ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] can't read message: " + ex.Message + "\n" + raw));
            }
        }
    }
}
