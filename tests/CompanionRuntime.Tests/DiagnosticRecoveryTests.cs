using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using RandomEverywhereInstaller.Diagnostics;
using DiagnosticSource = RandomEverywhereInstaller.Diagnostics.DiagnosticSource;

internal static class DiagnosticRecoveryTests
{
    internal static int Child(string root)
    {
        using (var writer = new DiagnosticRecovery(root, DiagnosticSource.Worker, () => "net48 worker recovery marker"))
        {
            if (!writer.Checkpoint(true)) return 3;
            Console.WriteLine("RECOVERY-READY"); Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite); return 0;
        }
    }

    internal static void Run(string root, Action<bool, string> require)
    {
        var folder = Path.Combine(root, "worker-recovery");
        var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
            "--diagnostic-recovery-worker \"" + folder + "\"")
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        using (var child = Process.Start(info))
        {
            try
            {
                var ready = child.StandardOutput.ReadLineAsync();
                require(ready.Wait(TimeSpan.FromSeconds(15)) && ready.Result == "RECOVERY-READY", "net48 child publishes a verified recovery checkpoint");
                require(DiagnosticRecovery.ReadAll(folder).Length == 0, "Active worker is not presented as a previous session");
                child.Kill(); require(child.WaitForExit(10000), "Owned net48 worker fixture terminates");
            }
            finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(10000); } }
        }
        var previous = DiagnosticRecovery.ReadAll(folder);
        require(previous.Length == 1 && previous[0].Source == DiagnosticSource.Worker && previous[0].Text == "net48 worker recovery marker",
            "Worker checkpoint is recoverable after forced termination");
        var text = "new worker state";
        using (var next = new DiagnosticRecovery(folder, DiagnosticSource.Worker, () => text))
        {
            require(next.Checkpoint(true), "Next worker can create a separate recovery session");
            require(DiagnosticRecovery.ReadAll(folder).Length == 1, "Worker restart preserves the old session before discovery");
            text = "worker final state";
            next.FlushFinalAsync().GetAwaiter().GetResult();
            require(next.WriteCount == 2, "Normal worker final flush checkpoints dirty RAM");
        }
        require(DiagnosticRecovery.ReadAll(folder).Length == 2, "Both closed worker sessions remain discoverable");
    }
}
