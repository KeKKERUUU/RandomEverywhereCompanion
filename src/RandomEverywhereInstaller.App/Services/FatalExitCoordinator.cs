namespace RandomEverywhereInstaller.App.Services;

/// <summary>Fatal exits cannot depend on the damaged dispatcher, dialogs or foreground threads.</summary>
internal sealed class FatalExitCoordinator
{
    private int _started;
    internal const int DeadlineSeconds = 15;

    public async Task RunAsync(Action report, Func<Task> cleanup, Action shutdown, TimeSpan? deadline = null)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var limit = deadline ?? TimeSpan.FromSeconds(DeadlineSeconds);
        // A dedicated thread remains independent of the dispatcher and thread-pool backlog.
        new Thread(() => { Thread.Sleep(limit); Environment.Exit(1); })
        { IsBackground = true, Name = "Companion fatal-exit deadline" }.Start();
        try
        {
            Task pending;
            try { pending = cleanup(); }
            catch { pending = Task.CompletedTask; }
            try { report(); } catch { /* Reporting must never prevent termination. */ }
            try { await pending; } catch { /* Recovery evidence is retained on disk. */ }
            await RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync();
            try { shutdown(); } catch { /* Exit below does not require WPF. */ }
        }
        finally { Environment.Exit(1); }
    }
}
