using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static Process StartExitFixture(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }
    private static int ExitFixture(string[] args)
    {
        var root = args[1];
        if (args[0] == "--owned-idle")
        {
            using var locked = new FileStream(Path.Combine(root, "worker.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            while (!File.Exists(Path.Combine(root, "go"))) Thread.Sleep(10);
            using var child = StartExitFixture("--owned-grandchild", root);
            File.WriteAllText(Path.Combine(root, "grandchild.pid"), child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Thread.Sleep(Timeout.Infinite);
            return 3;
        }
        if (args[0] == "--owned-grandchild")
        {
            using var locked = new FileStream(Path.Combine(root, "grandchild.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            File.WriteAllText(Path.Combine(root, "ready"), "ready");
            Thread.Sleep(Timeout.Infinite);
            return 3;
        }
        using var appLock = new FileStream(Path.Combine(root, "app.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var job = new OwnedProcessGroup();
        using var worker = StartExitFixture("--owned-idle", root);
        job.Add(worker);
        File.WriteAllText(Path.Combine(root, "worker.pid"), worker.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllText(Path.Combine(root, "go"), "go");
        if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "ready")), TimeSpan.FromSeconds(10))) return 4;
        var coordinator = new FatalExitCoordinator();
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.EnableAutomaticErrors(Path.Combine(root, "ErrorReports"));
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write("FATAL-EARLIEST");
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(new IOException("fatal fixture", new InvalidOperationException("FATAL-INNER")));
        var mode = args[2];
        _ = coordinator.RunAsync(
            () =>
            {
                File.WriteAllText(Path.Combine(root, "report"), "fatal fixture");
                if (mode == "dialog-hangs") Thread.Sleep(Timeout.Infinite);
                if (mode == "report-throws") throw new IOException("Fixture log/dialog failure");
                _ = coordinator.RunAsync(() => File.WriteAllText(Path.Combine(root, "duplicate"), "wrong"), () => Task.CompletedTask, () => { });
            },
            () => mode == "cleanup-hangs" ? new TaskCompletionSource().Task
                : mode == "cleanup-throws" ? Task.FromException(new IOException("Fixture cleanup failure")) : Task.CompletedTask,
            () =>
            {
                if (mode == "shutdown-hangs") Thread.Sleep(Timeout.Infinite);
                if (mode == "shutdown-throws") throw new InvalidOperationException("Fixture WPF shutdown failure");
                new Application().Shutdown(1);
            }, TimeSpan.FromSeconds(1));
        Thread.Sleep(Timeout.Infinite);
        return 5;
    }

    private static void FatalExitReleasesOwnedProcesses()
    {
        foreach (var mode in new[] { "normal", "dialog-hangs", "report-throws", "cleanup-hangs", "cleanup-throws", "shutdown-hangs", "shutdown-throws" })
        {
            var root = Path.Combine(Path.GetTempPath(), "RE-FatalTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "user-data"), "keep");
            using var process = StartExitFixture("--fatal-fixture", root, mode);
            try
            {
                Check(process.WaitForExit(20000), mode + ": fatal process did not exit");
                Check(process.ExitCode == 1, mode + ": expected a fatal exit code");
                var transcript = RandomEverywhereInstaller.Diagnostics.DiagnosticTranscript.Discover(Path.Combine(root, "ErrorReports")).Single();
                var savedTranscript = File.ReadAllText(transcript);
                Check(savedTranscript.Contains("FATAL-EARLIEST", StringComparison.Ordinal) && savedTranscript.Contains("FATAL-INNER", StringComparison.Ordinal), mode + ": fatal exit lost automatic complete diagnostics.");
                foreach (var pidFile in new[] { "worker.pid", "grandchild.pid" })
                {
                    var pid = int.Parse(File.ReadAllText(Path.Combine(root, pidFile)), System.Globalization.CultureInfo.InvariantCulture);
                    try
                    {
                        using var child = Process.GetProcessById(pid);
                        Check(child.WaitForExit(5000), mode + ": owned process leaked");
                    }
                    catch (ArgumentException) { /* Already reaped by Windows. */ }
                }
                foreach (var file in new[] { "app.lock", "worker.lock", "grandchild.lock" })
                {
                    // Process termination is asynchronous: require actual lock release within a bound.
                    Check(SpinWait.SpinUntil(() =>
                    {
                        try
                        {
                            using var released = new FileStream(Path.Combine(root, file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            return true;
                        }
                        catch (IOException) { return false; }
                    }, TimeSpan.FromSeconds(5)), mode + ": file lock survived process exit: " + file);
                }
                Check(!File.Exists(Path.Combine(root, "duplicate")), "Reentrant fatal handling ran twice");
                Check(File.ReadAllText(Path.Combine(root, "user-data")) == "keep", "Fatal exit changed user files");
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
                // Cleanup must not replace the original process/lock assertion with a deletion error.
                try { Directory.Delete(root, true); }
                catch (IOException error) { Console.Error.WriteLine(mode + ": fixture retained at " + root + ": " + error.Message); }
            }
        }
    }
    private static void SingleInstanceGuard()
    {
        var name = @"Local\RE-InstanceTest-" + Guid.NewGuid().ToString("N");
        using (var first = ApplicationInstanceGuard.TryAcquire(name))
        {
            Check(first is not null, "First instance was rejected");
            using var duplicate = ApplicationInstanceGuard.TryAcquire(name);
            Check(duplicate is null, "Duplicate automatic startup was accepted");
            // A second manual launch asks the running one to show itself.
            using var shown = new ManualResetEventSlim();
            first!.ListenForActivation(shown.Set);
            Check(ApplicationInstanceGuard.SignalRunningInstance(name), "The running instance could not be reached");
            Check(shown.Wait(5000), "The running instance was not asked to show its window");
        }
        // The listener thread releases its handle a moment after the guard is disposed.
        var gone = SpinWait.SpinUntil(() => !ApplicationInstanceGuard.SignalRunningInstance(name), 3000);
        Check(gone, "A closed instance still answered");
        using var restarted = ApplicationInstanceGuard.TryAcquire(name);
        Check(restarted is not null, "Exited instance left a stale guard");
    }
}
