using System.Diagnostics;
using System.Windows.Threading;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Infrastructure;

internal static class StartupPhase
{
    internal static T Measure<T>(string phase, Func<T> action)
    {
        var clock = Stopwatch.StartNew();
        var ui = SynchronizationContext.Current is DispatcherSynchronizationContext;
        var thread = Environment.CurrentManagedThreadId;
        var outcome = "failed";
        try { var result = action(); outcome = "completed"; return result; }
        catch (OperationCanceledException) { outcome = "cancelled"; throw; }
        finally
        {
            SessionDiagnostics.Write(FormattableString.Invariant(
                $"[PERF] phase={phase}; elapsed_ms={clock.Elapsed.TotalMilliseconds:F1}; ui={ui}; thread={thread}; outcome={outcome}"));
        }
    }

    internal static Task<T> RunAsync<T>(string phase, Func<T> action, CancellationToken token = default) =>
        Task.Run(() => Measure(phase, action), token);
}
