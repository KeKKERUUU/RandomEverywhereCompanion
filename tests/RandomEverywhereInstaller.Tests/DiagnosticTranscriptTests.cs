using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunTranscriptTests()
    {
        RunWindows("Error artifacts retain exact full history beyond every display and entry limit", CompleteErrorHistory);
        RunWindows("Blocked error IO cannot block producers and concurrent errors preserve later history", ErrorCaptureDoesNotBlockProducers);
        RunWindows("Error report failures retain previous artifacts and retry without recursive logging", ErrorCaptureFailures);
        RunWindows("Worker barrier joins complete history and failures never claim completeness", ErrorCaptureBarrier);
        RunWindows("Error publication survives process exit and interrupted publication preserves old reports", ErrorCaptureProcessLifecycle);
        RunWindows("Early startup history survives capture configuration and corrupted reports are not certified", ErrorCaptureStartupAndCorruption);
        RunWindows("Full installer exceptions precede optional detail limits and final capture cannot await a dead worker", ErrorCaptureInstallerAndFinalDeadline);
    }

    private static void CompleteErrorHistory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var history = new DiagnosticTranscript(root); var expected = new StringBuilder(); var sequence = 0;
            var time = new DateTime(2026, 10, 30, 10, 0, 0, DateTimeKind.Utc);
            void Add(string source, string text, bool error = false)
            {
                history.Append(source, text, error, time);
                expected.AppendLine(CultureInfo.InvariantCulture, $"[{++sequence}] {time.ToString("O", CultureInfo.InvariantCulture)} [{source}]"); expected.AppendLine(text);
            }
            Add("Host", "EARLIEST-SENTINEL");
            for (var i = 0; i < 6000; i++) Add(i % 2 == 0 ? "Installer" : "Worker/fixture", "line-" + i + new string('x', 40));
            Add("Worker/fixture", new string('z', 2_000_000) + "-END-LONG-ENTRY");
            Equal(0, Directory.GetFiles(root).Length); // No normal-message disk stream.
            Exception failure;
            try { throw new IOException("outer failure", new InvalidOperationException("inner failure")); }
            catch (Exception error) { failure = error; }
            Add("Host", failure.ToString(), true);
            history.FlushAsync().GetAwaiter().GetResult();
            Equal("", history.LastError);
            var file = history.LastPath; var saved = File.ReadAllText(file);
            var start = saved.IndexOf("[1] ", StringComparison.Ordinal);
            Equal(expected.ToString(), saved[start..]);
            True(saved.Contains(nameof(CompleteErrorHistory), StringComparison.Ordinal), "Full exception stack lost.");
            var old = File.ReadAllBytes(file);
            Add("Installer", "LATER-ERROR", true); history.FlushAsync().GetAwaiter().GetResult();
            True(File.ReadAllBytes(file).SequenceEqual(old), "Earlier saved report was overwritten.");
            True(File.ReadAllText(history.LastPath).Contains("LATER-ERROR", StringComparison.Ordinal), "Later error lost.");
            Equal(2, DiagnosticTranscript.Discover(root).Length);
            File.WriteAllText(Path.Combine(root, "manual-export.log"), "manual export");
            File.WriteAllText(Path.Combine(root, "unpublished.partial"), "incomplete");
            Equal(2, DiagnosticTranscript.Discover(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void ErrorCaptureDoesNotBlockProducers()
    {
        var root = CreateTemporaryDirectory(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        try
        {
            var producerThread = Environment.CurrentManagedThreadId; var writerThread = producerThread;
            var history = new DiagnosticTranscript(root, point =>
            {
                if (point != "BeforeWrite") return;
                writerThread = Environment.CurrentManagedThreadId; entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test IO release missing.");
            });
            history.Append("Host", "FIRST-ERROR", true); True(entered.Wait(TimeSpan.FromSeconds(5)), "Background writer did not start.");
            var clock = Stopwatch.StartNew();
            Parallel.For(0, 100000, i => history.Append("Worker", "message-" + i));
            for (var i = 0; i < 1000; i++) history.Append("Installer", "error-" + i, true);
            True(clock.Elapsed < TimeSpan.FromSeconds(10) && writerThread != producerThread, "Disk IO stalled normal producers.");
            Equal(0L, history.WriteCount); True(history.IsPending, "Blocked write claimed complete.");
            release.Set(); history.FlushAsync().GetAwaiter().GetResult();
            var text = File.ReadAllText(history.LastPath);
            True(text.Contains("message-0", StringComparison.Ordinal) && text.Contains("message-99999", StringComparison.Ordinal) &&
                text.Contains("error-999", StringComparison.Ordinal), "Coalesced errors dropped history.");
            True(history.WriteCount <= 2, "Burst errors caused one disk snapshot per message.");
            Console.WriteLine($"MEASURE full transcript: 100000 normal +1000 errors while writer blocked={clock.ElapsedMilliseconds}ms; snapshots={history.WriteCount}");
        }
        finally { release.Set(); Directory.Delete(root, true); }
    }

    private static void ErrorCaptureFailures()
    {
        foreach (var phase in new[] { "BeforeWrite", "BeforeFlush", "BeforePublish", "Denied", "DiskFull" })
        {
            var root = CreateTemporaryDirectory(); var fail = true;
            try
            {
                var sentinels = new[] { "manual-export.log", "transaction.json", "backup.dat", "prior.log" };
                foreach (var name in sentinels) File.WriteAllText(Path.Combine(root, name), name);
                var history = new DiagnosticTranscript(root, point =>
                {
                    if (!fail) return;
                    if (point == phase) throw new IOException("full/denied fixture");
                    if (point == "BeforeWrite" && phase == "Denied") throw new UnauthorizedAccessException("full/denied fixture");
                    if (point == "BeforeWrite" && phase == "DiskFull") throw new IOException("full/denied fixture", unchecked((int)0x80070070));
                });
                history.Append("Host", "EARLY", true); history.FlushAsync().GetAwaiter().GetResult();
                True(history.LastError.Contains("full/denied", StringComparison.Ordinal) && history.LastPath.Length == 0, "Failed publication claimed saved.");
                Equal(0, DiagnosticTranscript.Discover(root).Length);
                foreach (var name in sentinels) Equal(name, File.ReadAllText(Path.Combine(root, name)));
                fail = false; history.Append("Installer", "RETRY", true); history.FlushAsync().GetAwaiter().GetResult();
                Equal("", history.LastError); True(File.ReadAllText(history.LastPath).Contains("EARLY", StringComparison.Ordinal), "Failure discarded RAM history.");
                using var locked = new FileStream(history.LastPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                history.Append("Worker", "LOCKED-OLD-REPORT", true); history.FlushAsync().GetAwaiter().GetResult();
                Equal("", history.LastError); Equal(2, DiagnosticTranscript.Discover(root).Length);
            }
            finally { Directory.Delete(root, true); }
        }
        var occupied = CreateTemporaryDirectory();
        try
        {
            var file = Path.Combine(occupied, "foreign"); File.WriteAllText(file, "keep");
            var history = new DiagnosticTranscript(file); history.Append("Host", "cannot save", true); history.FlushAsync().GetAwaiter().GetResult();
            True(history.LastError.Length > 0 && history.LastPath.Length == 0, "Occupied root was accepted."); Equal("keep", File.ReadAllText(file));
            history = new DiagnosticTranscript(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "RE-Forbidden-Test"));
            history.Append("Host", "unsafe root", true); history.FlushAsync().GetAwaiter().GetResult(); True(history.LastError.Length > 0, "Windows root accepted.");
        }
        finally { Directory.Delete(occupied, true); }
    }

    private static void ErrorCaptureBarrier()
    {
        var root = CreateTemporaryDirectory(); var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var history = new DiagnosticTranscript(root) { BeforeCaptureAsync = () => barrier.Task };
            history.Append("Host", "host error", true);
            history.Append("Worker", "in-flight before boundary"); barrier.SetResult(); history.FlushAsync().GetAwaiter().GetResult();
            True(File.ReadAllText(history.LastPath).Contains("in-flight before boundary", StringComparison.Ordinal), "Capture raced worker history.");
            history.BeforeCaptureAsync = () => Task.FromException(new IOException("missing worker"));
            history.Append("Host", "next error", true); history.FlushAsync().GetAwaiter().GetResult();
            True(history.LastError.Contains("missing worker", StringComparison.Ordinal) && File.ReadAllText(history.LastPath).Contains("INCOMPLETE:", StringComparison.Ordinal), "Missing worker history silently claimed complete.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static int ErrorTranscriptChild(string root, string mode)
    {
        var history = new DiagnosticTranscript(root, point =>
        {
            if (mode == "interrupt" && point == "BeforePublish") { File.WriteAllText(Path.Combine(root, "ready"), "ready"); Thread.Sleep(Timeout.Infinite); }
        });
        history.Append("Host", "child first");
        history.Append("Installer", "child error", true); history.FlushAsync().GetAwaiter().GetResult();
        return history.LastPath.Length > 0 ? 0 : 7;
    }

    private static void ErrorCaptureStartupAndCorruption()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var history = new DiagnosticTranscript();
            history.Append("Host", "BEFORE-IDENTITY"); history.Append("Host", "STARTUP-ERROR", true);
            history.FlushAsync().GetAwaiter().GetResult(); Equal(0, Directory.GetFiles(root).Length);
            history.Configure(root); history.FlushAsync().GetAwaiter().GetResult();
            var saved = File.ReadAllText(history.LastPath);
            True(saved.Contains("BEFORE-IDENTITY", StringComparison.Ordinal) && saved.Contains("STARTUP-ERROR", StringComparison.Ordinal), "Configuration lost early diagnostics.");
            Equal(1, DiagnosticTranscript.Discover(root).Length);
            File.AppendAllText(history.LastPath, "corruption"); Equal(0, DiagnosticTranscript.Discover(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void ErrorCaptureInstallerAndFinalDeadline()
    {
        var root = CreateTemporaryDirectory(); var previous = SessionDiagnostics.Transcript.Observer;
        try
        {
            var history = new DiagnosticTranscript(root);
            SessionDiagnostics.Transcript.Observer = entry => history.Append(entry.Source, entry.Text, entry.IsError, entry.Utc);
            var log = new RandomEverywhereInstaller.Infrastructure.Installer.InstallerLog("fixture");
            var complete = new string('x', 100000) + "INNER-AND-STACK-END";
            log.Error("FAIL", "installer failure", complete); history.FlushAsync().GetAwaiter().GetResult();
            True(File.ReadAllText(history.LastPath).Contains(complete, StringComparison.Ordinal), "Optional JSON budget clipped actual installer exception text.");
            history.BeforeCaptureAsync = () => new TaskCompletionSource().Task;
            history.Append("Host", "FINAL-ERROR", true); var clock = Stopwatch.StartNew();
            history.FlushFinalAsync().GetAwaiter().GetResult();
            True(clock.Elapsed < TimeSpan.FromSeconds(1), "Dead worker extended final capture beyond safety budget.");
            history.FlushAsync().GetAwaiter().GetResult();
            True(history.LastError.Length > 0 && File.ReadAllText(history.LastPath).Contains("INCOMPLETE:", StringComparison.Ordinal), "Final missing-worker history claimed complete.");
        }
        finally { SessionDiagnostics.Transcript.Observer = previous; Directory.Delete(root, true); }
    }

    private static void ErrorCaptureProcessLifecycle()
    {
        var root = CreateTemporaryDirectory();
        Process Start(string mode)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            foreach (var arg in new[] { "--error-transcript-child", root, mode }) start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }
        try
        {
            using (var child = Start("normal")) { True(child.WaitForExit(15000), "Child error report hung."); Equal(0, child.ExitCode); }
            var previous = DiagnosticTranscript.Discover(root).Single(); var old = File.ReadAllBytes(previous);
            using var interrupted = Start("interrupt");
            try
            {
                True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "ready")), TimeSpan.FromSeconds(10)), "Child publication point missing.");
                interrupted.Kill(entireProcessTree: true); True(interrupted.WaitForExit(5000), "Interrupted writer leaked.");
                Equal(1, DiagnosticTranscript.Discover(root).Length); True(old.SequenceEqual(File.ReadAllBytes(previous)), "Interrupted new report damaged previous evidence.");
            }
            finally { if (!interrupted.HasExited) { interrupted.Kill(entireProcessTree: true); interrupted.WaitForExit(); } }
        }
        finally { Directory.Delete(root, true); }
    }
}
