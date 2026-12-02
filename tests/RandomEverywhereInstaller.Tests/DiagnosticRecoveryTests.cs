using System.Diagnostics;
using System.Reflection;
using RandomEverywhereInstaller.Diagnostics;
using DiagnosticSource = RandomEverywhereInstaller.Diagnostics.DiagnosticSource;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunDiagnosticRecoveryTests()
    {
        RunWindows("Diagnostic checkpoints are dirty-only bounded and preserve two verified copies", RecoveryDirtyBoundsAndCorruption);
        RunWindows("Recovery faults locks and foreign files preserve valid snapshots", RecoveryFaultsAndOwnership);
        RunWindows("Recovery retention protects active sessions and exports", RecoveryRetentionAndActiveLeases);
        RunWindows("Abrupt host termination retains published diagnostic state", RecoveryHostKill);
        RunWindows("Background checkpoint cannot extend bounded final flush indefinitely", RecoveryFinalDeadline);
        RunWindows("High-volume concurrent logging causes only coalesced background writes", RecoveryConcurrentPerformance);
        RunWindows("Unsafe unavailable and occupied recovery roots fail without data loss", RecoveryRootGuards);
        RunWindows("Terminating during publication retains the previous verified copy", RecoveryInterruptedPublication);
    }

    private static void RecoveryDirtyBoundsAndCorruption()
    {
        var root = CreateTemporaryDirectory(); var time = DateTime.UtcNow; var text = "first marker";
        try
        {
            using var writer = new DiagnosticRecovery(root, DiagnosticSource.Host, () => text, () => time);
            True(writer.Checkpoint(), writer.LastError); Equal(1L, writer.WriteCount);
            text = "second marker";
            for (var index = 0; index < 10000; index++) False(writer.Checkpoint(), "Normal cadence permitted per-message checkpointing");
            Equal(1L, writer.WriteCount);
            time = time.AddMilliseconds(500); False(writer.Checkpoint(), "Checkpoint wrote before the one-second cadence");
            time = time.AddMilliseconds(500); True(writer.Checkpoint(), writer.LastError); Equal(2L, writer.WriteCount);
            time = time.AddSeconds(1); False(writer.Checkpoint(), "Unchanged buffer caused a disk write");
            var latest = DiagnosticRecovery.ReadAll(root, true).Single(); Equal("second marker", latest.Text); Equal(2L, latest.Sequence);
            var folder = Path.Combine(root, writer.SessionId.ToString("N"));
            File.WriteAllBytes(Path.Combine(folder, "b.bin"), [1, 2, 3]);
            Equal("first marker", DiagnosticRecovery.ReadAll(root, true).Single().Text);
            File.Delete(Path.Combine(folder, "b.bin"));
            text = new string('x', 2_000_000) + "\napi_key=private-key\nAuthorization: Bearer private-bearer\nlast marker";
            time = time.AddSeconds(1); True(writer.Checkpoint(), writer.LastError);
            latest = DiagnosticRecovery.ReadAll(root, true).Single();
            True(latest.Text.Length <= 65536 && latest.Text.EndsWith("last marker", StringComparison.Ordinal), "Diagnostic tail exceeded character budget or lost recent lines");
            False(latest.Text.Contains("private-key", StringComparison.Ordinal) || latest.Text.Contains("private-bearer", StringComparison.Ordinal), "Checkpoint leaked common credential assignments");
            True(Directory.GetFiles(folder).Sum(path => new FileInfo(path).Length) <= DiagnosticRecovery.MaximumSessionBytes, "Session exceeded disk budget");
            Equal(0, DiagnosticRecovery.ReadAll(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RecoveryFaultsAndOwnership()
    {
        foreach (var phase in new[] { "BeforeWrite", "BeforeFlush", "AfterFlush", "BeforePublish", "Denied", "DiskFull" })
        {
            var root = CreateTemporaryDirectory(); var text = "retained original"; var fail = false;
            try
            {
                using var writer = new DiagnosticRecovery(root, DiagnosticSource.Host, () => text,
                    faultInjection: current =>
                    {
                        if (!fail || current != (phase is "Denied" or "DiskFull" ? "BeforeWrite" : phase)) return;
                        if (phase == "Denied") throw new UnauthorizedAccessException("fixture disk failure: denied");
                        throw new IOException("fixture disk failure" + (phase == "DiskFull" ? ": disk full" : ""));
                    });
                True(writer.Checkpoint(true), writer.LastError); text = "unpublished candidate"; fail = true;
                False(writer.Checkpoint(true), "Injected publication fault was ignored");
                Equal("retained original", DiagnosticRecovery.ReadAll(root, true).Single().Text);
                True(writer.LastError.Contains("fixture disk failure", StringComparison.Ordinal), "Failure is not visible without recursive logging");
            }
            finally { Directory.Delete(root, true); }
        }
        var store = CreateTemporaryDirectory();
        try
        {
            var text = "good";
            using (var writer = new DiagnosticRecovery(store, DiagnosticSource.Host, () => text))
            {
                True(writer.Checkpoint(true), writer.LastError);
                var catalog = Path.Combine(store, "catalog.bin");
                using (var held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var other = new DiagnosticRecovery(store, DiagnosticSource.Worker, () => "blocked"))
                    False(other.Checkpoint(true), "Locked catalog was overwritten");
                var pending = Path.Combine(store, writer.SessionId.ToString("N"), "pending.bin");
                File.WriteAllText(pending, "user export; never replace"); text = "changed";
                False(writer.Checkpoint(true), "Foreign staging was overwritten");
                Equal("user export; never replace", File.ReadAllText(pending));
                Equal("good", DiagnosticRecovery.ReadAll(store, true).Single().Text);
            }
            var first = DiagnosticRecovery.ReadAll(store).Single();
            False(DiagnosticRecovery.Delete(store, first.SessionId), "Deletion removed foreign file inside owned session");
            True(File.Exists(Path.Combine(store, first.SessionId.ToString("N"), "a.bin")), "Rejected deletion partially removed valid checkpoint");
        }
        finally { Directory.Delete(store, true); }
    }

    private static void RecoveryRetentionAndActiveLeases()
    {
        var root = CreateTemporaryDirectory(); var time = DateTime.UtcNow;
        try
        {
            var export = Path.Combine(root, "manual.log"); File.WriteAllText(export, "user export");
            var journal = Path.Combine(root, "recovery.json"); File.WriteAllText(journal, "transaction journal never prune");
            using (var active = new DiagnosticRecovery(root, DiagnosticSource.Host, () => "active", () => time))
            {
                True(active.Checkpoint(true), active.LastError);
                for (var index = 0; index < 6; index++)
                {
                    time = time.AddMinutes(1);
                    using var closed = new DiagnosticRecovery(root, DiagnosticSource.Worker, () => "worker " + index, () => time);
                    True(closed.Checkpoint(true), closed.LastError);
                    True(DiagnosticRecovery.ReadAll(root, true).Length <= 3, "Retained more than three sessions");
                }
                True(DiagnosticRecovery.ReadAll(root, true).Any(item => item.SessionId == active.SessionId), "Retention deleted the active host");
                False(DiagnosticRecovery.Delete(root, active.SessionId), "An active leased session was deleted");
            }
            Equal("user export", File.ReadAllText(export));
            foreach (var item in DiagnosticRecovery.ReadAll(root)) True(DiagnosticRecovery.Delete(root, item.SessionId), "Owned closed session could not be explicitly deleted");
            Equal(0, DiagnosticRecovery.ReadAll(root).Length); Equal("user export", File.ReadAllText(export));
            Equal("transaction journal never prune", File.ReadAllText(journal));
        }
        finally { Directory.Delete(root, true); }
    }

    private static int DiagnosticRecoveryChild(string root)
    {
        var interrupted = root.EndsWith("-interrupted", StringComparison.Ordinal);
        var candidate = false;
        using var writer = new DiagnosticRecovery(root, DiagnosticSource.Host, () => candidate ? "unpublished state" : "host process kill marker",
            faultInjection: phase => { if (interrupted && candidate && phase == "AfterFlush") { Console.WriteLine("RECOVERY-READY"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); } });
        if (!writer.Checkpoint(true)) return 3;
        if (interrupted) { candidate = true; writer.Checkpoint(true); return 4; }
        Console.WriteLine("RECOVERY-READY"); Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite); return 0;
    }

    private static void RecoveryHostKill()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location); info.ArgumentList.Add("--diagnostic-recovery-child"); info.ArgumentList.Add(root);
            using (var child = Process.Start(info)!)
            {
                try
                {
                    var line = child.StandardOutput.ReadLineAsync();
                    True(line.Wait(TimeSpan.FromSeconds(15)) && line.Result == "RECOVERY-READY", "Host recovery child did not publish checkpoint");
                    child.Kill(entireProcessTree: true); True(child.WaitForExit(10000), "Owned recovery child did not terminate");
                }
                finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(10000); } }
            }
            var recovered = DiagnosticRecovery.ReadAll(root).Single(); Equal("host process kill marker", recovered.Text);
            using var next = new DiagnosticRecovery(root, DiagnosticSource.Host, () => "new host marker");
            True(next.Checkpoint(true), next.LastError);
            True(DiagnosticRecovery.ReadAll(root).Any(item => item.SessionId == recovered.SessionId), "New startup erased prior session before recovery discovery");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RecoveryFinalDeadline()
    {
        var root = CreateTemporaryDirectory(); using var gate = new ManualResetEventSlim(); var entered = false;
        var writer = new DiagnosticRecovery(root, DiagnosticSource.Host, () => "blocked checkpoint", faultInjection: phase => { if (phase == "BeforeWrite") { entered = true; gate.Wait(TimeSpan.FromSeconds(10)); } });
        try
        {
            var checkpoint = Task.Run(() => writer.Checkpoint(true));
            True(SpinWait.SpinUntil(() => entered, TimeSpan.FromSeconds(5)), "Checkpoint did not reach injected wait");
            var clock = Stopwatch.StartNew(); writer.FlushFinalAsync(100).GetAwaiter().GetResult();
            True(clock.Elapsed < TimeSpan.FromSeconds(1), "Final checkpoint extended shutdown without a bound");
            writer.Dispose(); gate.Set(); True(checkpoint.Wait(TimeSpan.FromSeconds(5)), "Background checkpoint never finished after disposal");
            True(DiagnosticRecovery.ReadAll(root).Length == 1, "Final/active lease survived disposal");
        }
        finally { gate.Set(); writer.Dispose(); Directory.Delete(root, true); }
    }

    private static void RecoveryConcurrentPerformance()
    {
        var root = CreateTemporaryDirectory(); var time = DateTime.UtcNow;
        var buffer = new BoundedLogBuffer(150, 65536, 4096); var reads = 0;
        try
        {
            using var writer = new DiagnosticRecovery(root, DiagnosticSource.Host, () => { Interlocked.Increment(ref reads); return buffer.ToString(); }, () => time);
            True(writer.Checkpoint(), writer.LastError);
            var clock = Stopwatch.StartNew();
            Parallel.For(0, 100000, index => { buffer.Append("log " + index); writer.Checkpoint(); });
            var producerMs = clock.ElapsedMilliseconds;
            Equal(1, reads); Equal(1L, writer.WriteCount);
            time = time.AddSeconds(1); clock.Restart(); True(writer.Checkpoint(), writer.LastError);
            Console.WriteLine($"INFO recovery fixture: 100000 concurrent RAM messages/checkpoint requests={producerMs}ms; one dirty checkpoint={clock.ElapsedMilliseconds}ms; writes={writer.WriteCount}");
            Equal(2L, writer.WriteCount);
            for (var index = 0; index < 10; index++) { time = time.AddSeconds(1); False(writer.Checkpoint(), "Idle recovery performed disk IO"); }
            Equal(2L, writer.WriteCount);
            var callerThread = Environment.CurrentManagedThreadId; var captureThread = callerThread;
            using var background = new DiagnosticRecovery(Path.Combine(root, "background"), DiagnosticSource.Worker,
                () => { Volatile.Write(ref captureThread, Environment.CurrentManagedThreadId); return "background marker"; });
            background.Start();
            True(SpinWait.SpinUntil(() => background.WriteCount == 1, TimeSpan.FromSeconds(5)), background.LastError);
            True(Volatile.Read(ref captureThread) != callerThread, "Timer captured/wrote logs on the calling UI/audio thread");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RecoveryRootGuards()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var blocked = new[] { Path.Combine(root, "Community", "recovery"), Path.Combine(root, "Official", "recovery"),
                Path.Combine(root, "Microsoft.Limitless_fixture", "LocalCache", "recovery"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "RE-recovery-fixture"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RE-recovery-fixture") };
            foreach (var path in blocked)
            {
                using var writer = new DiagnosticRecovery(path, DiagnosticSource.Host, () => "blocked");
                False(writer.Checkpoint(true), "Unsafe diagnostic root accepted: " + path);
                False(Directory.Exists(path), "Rejected recovery created a directory");
            }
            var foreign = Path.Combine(root, "foreign"); Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "catalog.bin"), "user data");
            using (var writer = new DiagnosticRecovery(foreign, DiagnosticSource.Host, () => "blocked"))
                False(writer.Checkpoint(true), "Foreign catalog accepted");
            Equal("user data", File.ReadAllText(Path.Combine(foreign, "catalog.bin")));
            var fileRoot = Path.Combine(root, "file-not-directory"); File.WriteAllText(fileRoot, "keep");
            using (var writer = new DiagnosticRecovery(fileRoot, DiagnosticSource.Host, () => "blocked")) False(writer.Checkpoint(true), "File root overwritten");
            Equal("keep", File.ReadAllText(fileRoot));
            var physical = Path.Combine(root, "physical"); Directory.CreateDirectory(physical);
            var linked = Path.Combine(root, "linked"); CreateTestJunction(linked, physical);
            try
            {
                using var writer = new DiagnosticRecovery(Path.Combine(linked, "recovery"), DiagnosticSource.Host, () => "blocked");
                False(writer.Checkpoint(true), "Linked recovery root accepted");
                False(Directory.Exists(Path.Combine(physical, "recovery")), "Rejected linked root created data outside its physical owner");
            }
            finally { Directory.Delete(linked); }
            var valid = Path.Combine(root, "valid"); var text = "old snapshot";
            using (var writer = new DiagnosticRecovery(valid, DiagnosticSource.Host, () => text))
            {
                True(writer.Checkpoint(true), writer.LastError); text = "second snapshot"; True(writer.Checkpoint(true), writer.LastError);
                var target = Path.Combine(valid, writer.SessionId.ToString("N"), "a.bin"); text = "third snapshot";
                using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                { False(writer.Checkpoint(true), "Locked target was replaced"); Equal("second snapshot", DiagnosticRecovery.ReadAll(valid, true).Single().Text); }
                True(writer.Checkpoint(true), writer.LastError); Equal("third snapshot", DiagnosticRecovery.ReadAll(valid, true).Single().Text);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RecoveryInterruptedPublication()
    {
        var parent = CreateTemporaryDirectory(); var root = Path.Combine(parent, "session-interrupted"); Directory.CreateDirectory(root);
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location); info.ArgumentList.Add("--diagnostic-recovery-child"); info.ArgumentList.Add(root);
            using (var child = Process.Start(info)!)
            {
                try
                {
                    var line = child.StandardOutput.ReadLineAsync();
                    True(line.Wait(TimeSpan.FromSeconds(15)) && line.Result == "RECOVERY-READY", "Child did not reach in-flight publication");
                    child.Kill(true); True(child.WaitForExit(10000), "In-flight fixture did not terminate");
                }
                finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(10000); } }
            }
            Equal("host process kill marker", DiagnosticRecovery.ReadAll(root).Single().Text);
        }
        finally { Directory.Delete(parent, true); }
    }
}
