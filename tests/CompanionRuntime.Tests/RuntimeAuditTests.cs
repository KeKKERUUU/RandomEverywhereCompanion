using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HPGMissionCompanion;
using RandomEverywhereInstaller.Diagnostics;

// Regression tests for the pre-stable audit findings RT-01 (issue 126), RT-02 (127), RT-03 (128) and RT-04 (129).
internal static class RuntimeAuditTests
{
    sealed class ThrowingWriter : TextWriter
    {
        public override Encoding Encoding { get { return Encoding.UTF8; } }
        public override void WriteLine(string value) { throw new IOException("host pipe closed"); }
        public override void Write(char value) { throw new IOException("host pipe closed"); }
        public override void Flush() { throw new IOException("host pipe closed"); }
    }

    // The test executable doubles as the fake piper.exe: one wav per input line, named by order, holding the received text.
    internal static int FakePiper(string[] args)
    {
        string dir = "";
        for (int i = 0; i + 1 < args.Length; i++) if (args[i] == "--output_dir") dir = args[i + 1];
        int n = 0; string line;
        // Process.Start writes a UTF-8 BOM (EF BB BF) into the redirected stdin when the console code page is UTF-8 (AutoFlush writes the preamble):
        // read raw bytes and drop it, so the check does not depend on the shell that runs the tests (it failed from PowerShell, passed from Git Bash).
        var stdin = Console.OpenStandardInput(); var pending = new List<byte>(); bool first = true;
        while (true)
        {
            int b = stdin.ReadByte(); if (b < 0) break;
            if (b != 10) { pending.Add((byte)b); continue; }
            var bytes = pending.ToArray(); pending.Clear();
            if (first && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes.Skip(3).ToArray();
            first = false; line = Encoding.UTF8.GetString(bytes).TrimEnd('\r');
            Thread.Sleep(120);
            string path = Path.Combine(dir, (++n).ToString() + ".wav");
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(line));
            Console.Out.WriteLine(path);
            Console.Out.Flush();
        }
        return 0;
    }

    public static void Run(string root, Action<bool, string> check)
    {
        var baseDir = Ctx.BaseDir; var settings = Ctx.Settings;
        try
        {
            Pools(check);
            Removal(root, check);
            Transport(check);
            PiperHosts(root, check);
        }
        finally { Ctx.BaseDir = baseDir; Ctx.Settings = settings; }
    }

    static VoiceInfo Voice(string id, string engine, string family) { return new VoiceInfo { Id = id, Engine = engine, Family = family, Keys = new string[0] }; }

    static void Pools(Action<bool, string> check)
    {
        var li = LangInfo.All.First(l => l.Family == "de");
        var local = Voice("win:de", "windows", "de"); var online = Voice("stt4sg:Bern", "stt4sg", "de");
        var s = new Settings();
        for (int a = 1; a <= Actors.Count; a++) if (a != 8) s.Get(li.Code, a).Voice = "win:de";
        var both = new List<VoiceInfo> { local, online };
        s.Get(li.Code, 8).Random = true; s.Get(li.Code, 8).Pool = null;
        check(VoiceDraw.Pick(s, li, 8, both) == "win:de", "127 C01: a null random pool never draws the online voice even when the offline voice is taken by others");
        s.Get(li.Code, 9).Random = true; s.Get(li.Code, 9).Pool = new List<string>();
        check(VoiceDraw.Pick(s, li, 9, both) == "win:de", "127 C01: an empty random pool never draws the online voice");
        s.Get(li.Code, 10).Random = true; s.Get(li.Code, 10).Pool = null;
        check(VoiceDraw.Pick(s, li, 10, new List<VoiceInfo> { online }) == null, "127 C02: with only online voices an automatic pool yields no local voice");
        s.Get(li.Code, 11).Random = true; s.Get(li.Code, 11).Pool = new List<string> { "stt4sg:Bern" };
        check(VoiceDraw.Pick(s, li, 11, both) == "stt4sg:Bern", "127 C03: an explicit pool containing the online voice still selects it");
        s.Get(li.Code, 11).Pool = new List<string>();
        check(VoiceDraw.Pick(s, li, 11, both) == "win:de", "127 C04: a cached online choice is invalidated once the explicit pool is cleared");
    }

    static LangSetting Slots(Action<ActorSetting[]> fill)
    {
        var actors = Enumerable.Range(0, Actors.Count).Select(_ => new ActorSetting()).ToArray();
        fill(actors);
        return new LangSetting { Actors = actors.ToList() };
    }

    static void Removal(string root, Action<bool, string> check)
    {
        Ctx.BaseDir = Path.Combine(root, "removal"); Ctx.Settings = new Settings();
        Directory.CreateDirectory(Ctx.PiperVoicesDir);
        Func<string, string[]> files = key => new[] { ".onnx", ".onnx.json" }.Select(x => Path.Combine(Ctx.PiperVoicesDir, key + x)).ToArray();
        foreach (var key in new[] { "fixture", "pooled", "unused" }) foreach (var f in files(key)) File.WriteAllText(f, "x");
        Ctx.Settings.Get("DE", 1);
        Ctx.Settings.ActiveCrewProfile = 1;
        Ctx.Settings.CrewProfiles = Enumerable.Range(0, Settings.CrewProfileCount).Select(_ => new CrewProfile()).ToList();
        Ctx.Settings.CrewProfiles[1].Languages["DE"] = Slots(a => a[1].Voice = "piper:fixture:3");
        Ctx.Settings.CrewProfiles[3].Languages["DE"] = Slots(a => a[2].Pool = new List<string> { "win:de", "piper:pooled" });
        var before = Ctx.Settings.CrewProfiles[1].Languages["DE"].Actors[1].Voice;
        string message = "";
        try { PiperVoiceRemoval.Remove("fixture"); } catch (InvalidOperationException ex) { message = ex.Message; }
        check(message.Contains("crew 2") && files("fixture").All(File.Exists) && Ctx.Settings.CrewProfiles[1].Languages["DE"].Actors[1].Voice == before,
            "128 C01/C02: a voice used by an inactive crew, with a speaker suffix, is refused and nothing is changed");
        message = "";
        try { PiperVoiceRemoval.Remove("pooled"); } catch (InvalidOperationException ex) { message = ex.Message; }
        check(message.Contains("crew 4") && files("pooled").All(File.Exists), "128 C01: a voice in the random pool of an inactive crew is refused");
        PiperVoiceRemoval.Remove("unused");
        check(files("unused").All(f => !File.Exists(f)) && files("fixture").All(File.Exists), "128 C03: a truly unused voice is removed");
        var voices = new List<VoiceInfo> { new VoiceInfo { Id = "piper:fixture:3", Engine = "piper", Family = "de", Keys = new string[0], ModelPath = files("fixture")[0], ConfigPath = files("fixture")[1] } };
        try { CrewProfileValidation.RequireAvailable(Ctx.Settings, 2, voices); message = "ok"; } catch (Exception ex) { message = ex.Message; }
        check(message == "ok", "128 C04: every stored crew stays selectable after the permitted removal");
    }

    static void Transport(Action<bool, string> check)
    {
        try
        {
            var transport = new WorkerDiagnosticTransport(new StringReader(""), new ThrowingWriter());
            SessionDiagnostics.Transcript.Append("test", "first");
            for (int i = 0; i < 200 && SessionDiagnostics.Transcript.Observer != null; i++) Thread.Sleep(10);
            check(SessionDiagnostics.Transcript.Observer == null, "129 C01: after a writer fault the producer is detached");
            Exception failure = null;
            try { for (int i = 0; i < 2000; i++) SessionDiagnostics.Transcript.Append("test", "after " + i); transport.Finish(); }
            catch (Exception ex) { failure = ex; }
            check(failure == null, "129 C02: later appends and the shutdown never throw once the transport has failed");
            check(SessionDiagnostics.Transcript.LastError.IndexOf("transport", StringComparison.OrdinalIgnoreCase) < 0, "129 C02: no error is reported through the failed transport");
        }
        finally { SessionDiagnostics.Transcript.Observer = null; }
        try
        {
            var sink = new StringWriter();
            var normal = new WorkerDiagnosticTransport(new StringReader(""), sink);
            SessionDiagnostics.Transcript.Append("test", "ordinary line");
            normal.Finish();
            string written; lock (sink) written = sink.ToString();
            check(written.Contains("L|"), "129 C04: ordinary shutdown still drains the queued entries to the writer");
        }
        finally { SessionDiagnostics.Transcript.Observer = null; }
    }

    static void PiperHosts(string root, Action<bool, string> check)
    {
        Ctx.BaseDir = Path.Combine(root, "piper126");
        Directory.CreateDirectory(Ctx.PiperDir);
        var source = AppDomain.CurrentDomain.BaseDirectory;
        foreach (var f in Directory.GetFiles(source).Where(f => f.EndsWith(".dll") || f.EndsWith(".config") || f.EndsWith(".exe")))
            if (!f.EndsWith("piper.exe")) File.Copy(f, Path.Combine(Ctx.PiperDir, Path.GetFileName(f)), true);
        File.Copy(Path.Combine(Ctx.PiperDir, Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly().Location)), Ctx.PiperExe, true);
        if (File.Exists(Path.Combine(Ctx.PiperDir, Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly().Location) + ".config")))
            File.Copy(Path.Combine(Ctx.PiperDir, Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly().Location) + ".config"), Ctx.PiperExe + ".config", true);
        var a = new VoiceInfo { Id = "piper:a", Engine = "piper", Family = "en", Keys = new string[0], ModelPath = "a.onnx", ConfigPath = "a.json", LengthScale = 1.0 };
        var b = new VoiceInfo { Id = "piper:b", Engine = "piper", Family = "en", Keys = new string[0], ModelPath = "b.onnx", ConfigPath = "b.json", LengthScale = 1.0 };
        try
        {
            string one = Encoding.UTF8.GetString(PiperEngine.Render(a, 1.0, "alpha")), two = Encoding.UTF8.GetString(PiperEngine.Render(b, 1.0, "beta"));
            check(one == "alpha" && two == "beta", "126 C02: sequential requests pass and hosts of different voices work independently");
            int wrong = 0, failed = 0;
            using (var gate = new Barrier(3))
            {
            var tasks = Enumerable.Range(0, 3).Select(lane => Task.Run(() =>
            {
                for (int round = 0; round < 4; round++)
                {
                    gate.SignalAndWait();
                    var text = "batch" + round + "-lane" + lane;
                    try { if (Encoding.UTF8.GetString(PiperEngine.Render(a, 1.0, text)) != text) Interlocked.Increment(ref wrong); }
                    catch (Exception) { Interlocked.Increment(ref failed); }
                }
            })).ToArray();
            Task.WaitAll(tasks);
            }
            check(wrong == 0 && failed == 0, "126 C01/C03: three concurrent lanes on the same voice each receive their own text (wrong=" + wrong + ", failed=" + failed + ")");
            var more = Enumerable.Range(0, 6).Select(n => new VoiceInfo { Id = "piper:m" + n, Engine = "piper", Family = "en", Keys = new string[0], ModelPath = "m" + n + ".onnx", ConfigPath = "m.json", LengthScale = 1.0, Speaker = n }).ToList();
            wrong = 0; failed = 0;
            Task.WaitAll(more.Select(v => Task.Run(() =>
            {
                try { if (Encoding.UTF8.GetString(PiperEngine.Render(v, 1.0, "voice" + v.Speaker)) != "voice" + v.Speaker) Interlocked.Increment(ref wrong); }
                catch (Exception) { Interlocked.Increment(ref failed); }
            })).ToArray());
            check(wrong == 0 && failed == 0, "126 C03: more simultaneous voices than pool slots never evict a host in use");
        }
        finally { PiperEngine.StopAll(); }
    }
}
