using System.Linq;
using System;
using System.IO;
using System.Reflection;
using HPGMissionCompanion;
using RandomEverywhereInstaller.Diagnostics;

internal static class MemoryLogTests
{
    internal static void Run(string root, Action<bool, string> require)
    {
        var moved = new System.Collections.Generic.List<string>();
        var full = new BoundedLogBuffer(100, 262144, 4096) { Spill = lines => { lock (moved) moved.AddRange(lines); } };
        for (var i = 0; i < 250; i++) full.Append("line " + i);
        var kept = full.Snapshot();
        require(moved.Count > 0 && moved[0] == "line 0", "A full buffer moves its oldest lines to the spill callback in order");
        require(moved.Count + kept.Length == 250 && kept[kept.Length - 1] == "line 249", "Nothing is lost between the spill and the memory tail: " + moved.Count + " + " + kept.Length);
        require(string.Join("|", moved.Concat(kept)) == string.Join("|", Enumerable.Range(0, 250).Select(i => "line " + i)), "Spill followed by the tail is the whole log in order");
        var plain = new BoundedLogBuffer(100, 262144, 4096);
        for (var i = 0; i < 250; i++) plain.Append("line " + i);
        require(plain.Snapshot().Length == 100, "Without a spill callback the buffer still keeps only its newest entries");
        var previous = Ctx.BaseDir;
        var folder = Path.Combine(root, "memory-logs");
        Directory.CreateDirectory(folder);
        var legacy = Path.Combine(folder, "voice-runtime.log");
        File.WriteAllText(legacy, "existing user log");
        File.SetAttributes(legacy, FileAttributes.ReadOnly);
        try
        {
            Ctx.BaseDir = folder;
            var legacyFailure = false;
            try
            {
                // Reproduce the old callback's unhandled failure before exercising its replacement.
                try { File.AppendAllText(legacy, "old disk logger"); }
                catch (IOException) { }
            }
            catch (UnauthorizedAccessException) { legacyFailure = true; }
            require(legacyFailure, "Old disk logger reproduces an unhandled access failure on a read-only log");
            using (var locked = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                for (var i = 0; i < 100000; i++) Worker.Log("[VOICE] " + i + "\a\0" + new string('x', 100));
                Worker.Log(new string('z', 2_000_000));
            }
            var buffer = (BoundedLogBuffer)typeof(Worker).GetField("logs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            require(buffer.Snapshot().Length <= 150 && buffer.ToString().Length <= 65536, "Worker logs remain bounded beyond 60,000 characters");
            require(!buffer.ToString().Contains("\a"), "Worker logs strip bell controls");
            require(File.ReadAllText(legacy) == "existing user log", "Read-only/locked existing log is untouched and cannot break speech logging");
            require(Directory.GetFiles(folder).Length == 1, "Worker does not create a log or rotation file");
            Ctx.BaseDir = Path.Combine(folder, "unavailable");
            Worker.Log("no folder needed");
            require(!Directory.Exists(Ctx.BaseDir), "Diagnostic callback does not create storage folders");
        }
        finally { Ctx.BaseDir = previous; File.SetAttributes(legacy, FileAttributes.Normal); }
    }
}
