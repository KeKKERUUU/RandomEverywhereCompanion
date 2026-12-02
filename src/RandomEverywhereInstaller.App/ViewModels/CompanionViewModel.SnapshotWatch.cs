using System.Globalization;
using System.IO;
using System.Windows.Threading;
using RandomEverywhereInstaller.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>Issue 115: says in the log when a debug snapshot table was written to the work folder, or why it cannot be read.</summary>
public sealed partial class CompanionViewModel
{
    private readonly Dictionary<string, (long Ticks, long Size, string State)> _snapshotSeen = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _snapshotTimer;

    private static readonly string[] SnapshotNames =
    [
        CompanionWorkFolderService.ManualSnapshotName, CompanionWorkFolderService.AutomaticSnapshotName,
        CompanionWorkFolderService.DispatchSnapshotName, CompanionWorkFolderService.PreviousMissionSnapshotName,
    ];

    private void StartSnapshotWatch()
    {
        _snapshotTimer = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => { if (!_disposed && ProbeSnapshots()) RefreshWorkFileViews(); }, Dispatcher.CurrentDispatcher);
        _snapshotTimer.Start();
    }

    /// <summary>One look at the four snapshot files; logs every change of state once and returns true when something changed. A locked file is probed again at the next tick, never silently dropped.</summary>
    internal bool ProbeSnapshots()
    {
        if (WorkPath.Length == 0) return false;
        var changed = false;
        foreach (var name in SnapshotNames)
        {
            var path = CompanionWorkFolderService.SnapshotPath(WorkPath, name);
            (long, long, string) now;
            string line;
            try
            {
                if (path is null || !File.Exists(path)) { now = (0, 0, "absent"); line = "not present in the work folder yet"; }
                else
                {
                    var info = new FileInfo(path);
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                    now = (info.LastWriteTimeUtc.Ticks, info.Length, "ok");
                    line = FormattableString.Invariant($"written; {info.Length / 1024.0:0.#} KB; {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                now = (0, 0, "unreadable:" + error.GetType().Name);
                line = "cannot be read (" + error.GetType().Name + ": " + error.Message + "); tried again in 10 s. Close the program that holds the file";
            }
            if (_snapshotSeen.TryGetValue(name, out var before) && before == now) continue;
            var first = !_snapshotSeen.ContainsKey(name);
            _snapshotSeen[name] = now;
            if (first && now.Item3 == "absent") continue;
            SessionDiagnostics.Write(FormattableString.Invariant($"[{(now.Item3.StartsWith("unreadable", StringComparison.Ordinal) ? "WARN" : "INFO")}] [SNAPSHOT] file={name}; {line}"));
            changed = true;
        }
        return changed;
    }
}
