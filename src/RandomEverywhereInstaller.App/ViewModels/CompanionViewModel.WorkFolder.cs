using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>A work folder the user can pick (one per simulator and per aircraft package).</summary>
public sealed record WorkFolderChoice(string Path, string Label) { public override string ToString() => Label; }

/// <summary>A log or snapshot file that can be dragged out of the application, for example onto Discord.</summary>
public sealed record DragFileRow(string Caption, string FileName, string Path, string When, bool Exists, bool IsAppLog = false)
{
    public string Detail => Exists ? FileName + " - " + When : FileName;
}

public sealed partial class CompanionViewModel
{
    public ObservableCollection<WorkFolderChoice> WorkFolders { get; } = [];
    public ObservableCollection<DragFileRow> LogFiles { get; } = [];
    public bool HasSeveralWorkFolders => WorkFolders.Count > 1;
    public ICommand OpenWorkFolderCommand { get; private set; } = null!;
    public ICommand CleanupCommand { get; private set; } = null!;
    public ICommand OpenBackupsCommand { get; private set; } = null!;
    public ICommand OpenRecoveryFoldersCommand { get; private set; } = null!;
    public ICommand RestoreBackupCommand { get; private set; } = null!;
    public string BackupsPath => CompanionStoragePaths.ManagedPath(DataStoragePath, "Backups");

    public WorkFolderChoice? SelectedWorkFolder
    {
        get => WorkFolders.FirstOrDefault(choice => choice.Path.Equals(WorkPath, StringComparison.OrdinalIgnoreCase));
        set { if (value is not null && !value.Path.Equals(WorkPath, StringComparison.OrdinalIgnoreCase)) WorkPath = value.Path; }
    }

    private void InitializeWorkFolders()
    {
        InitializeMapsAndSounds();
// Opens the folder in Explorer. A folder that does not exist is said so and offered to be created, instead of the button doing nothing (issue 105).
        OpenWorkFolderCommand = new RelayCommand(OpenWorkFolder);
        CleanupCommand = new AsyncRelayCommand(CleanupAsync, () => !IsBusy && Directory.Exists(WorkPath));
        OpenBackupsCommand = new RelayCommand(() => OpenFolder(GetDataDirectory("Backups")));
        OpenRecoveryFoldersCommand = new RelayCommand(() => OpenFolder(DataStoragePath));
        RestoreBackupCommand = new AsyncRelayCommand(RestoreBackupAsync, () => !IsBusy);
    }

    private void OpenWorkFolder()
    {
        if (string.IsNullOrWhiteSpace(WorkPath)) { Status = T("C.Work.NoneToOpen"); StatusColor = "#E2BD7D"; return; }
        if (!Directory.Exists(WorkPath))
        {
            if (CompanionWorkFolderService.Reject(WorkPath) is { Length: > 0 } reason) { Status = T("C.Work.Rejected", reason); StatusColor = "#E2BD7D"; return; }
            if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Work.CreateConfirm", WorkPath))) return;
            try { Directory.CreateDirectory(WorkPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Status = T("C.Work.Rejected", exception.Message); StatusColor = "#E2BD7D"; return; }
            RefreshWorkFileViews();
        }
        OpenFolder(WorkPath);
    }

    /// <summary>Lists every work folder found on this PC, so the user chooses when two simulators (or two helicopters) have one.</summary>
    internal void RefreshWorkFolders()
    {
        var found = CompanionWorkFolderService.DescribeWorkFolders(_findWorkFolders()).ToList();
        if (WorkPath.Length > 0 && !found.Any(info => info.Path.Equals(WorkPath, StringComparison.OrdinalIgnoreCase)))
            found.Insert(0, new CompanionWorkFolderService.WorkFolderInfo(WorkPath, T("C.Work.Manual"), WorkPath, null));
        WorkFolders.Clear();
        foreach (var info in found) WorkFolders.Add(new WorkFolderChoice(info.Path, info.Label));
        OnPropertiesChanged(nameof(HasSeveralWorkFolders), nameof(SelectedWorkFolder));
    }

    /// <summary>The snapshot files of the mission (manual, automatic, dispatches, previous mission) and the log of the application, each with its date and time.</summary>
    internal void RefreshWorkFileViews()
    {
        LogFiles.Clear();
        LogFiles.Add(SnapshotRow(T("C.Work.ManualSnapshot"), CompanionWorkFolderService.ManualSnapshotName));
        LogFiles.Add(SnapshotRow(T("C.Work.AutomaticSnapshot"), CompanionWorkFolderService.AutomaticSnapshotName));
        LogFiles.Add(SnapshotRow(T("C.Work.DispatchSnapshot"), CompanionWorkFolderService.DispatchSnapshotName));
        LogFiles.Add(SnapshotRow(T("C.Work.PreviousSnapshot"), CompanionWorkFolderService.PreviousMissionSnapshotName));
        var log = _savedDiagnosticPath ?? string.Empty;
        LogFiles.Add(File.Exists(log)
            ? new DragFileRow(T("C.Work.AppLog"), Path.GetFileName(log), log, File.GetLastWriteTime(log).ToString("g", System.Globalization.CultureInfo.CurrentCulture), true, true)
            : new DragFileRow(T("C.Work.AppLog"), T("C.Diagnostics.MemoryHint"), string.Empty, string.Empty, false, true));
    }

    private DragFileRow SnapshotRow(string caption, string name)
    {
        var path = WorkPath.Length > 0 ? CompanionWorkFolderService.SnapshotPath(WorkPath, name) : null;
        return path is null ? new DragFileRow(caption, name, string.Empty, string.Empty, false)
            : new DragFileRow(caption, name, path, File.GetLastWriteTime(path).ToString("g", System.Globalization.CultureInfo.CurrentCulture), true);
    }

    /// <summary>A copy of the file in the temporary folder: dragging offers the copy, never the live file the simulator may be writing.</summary>
    internal string? PrepareDragFile(DragFileRow row)
    {
        DragFailure = null;
        if (!row.Exists && row.Caption == T("C.Work.AppLog")) return CreateAppLogDragCopy();
        if (!row.Exists || !File.Exists(row.Path)) { DragFailure = T("C.Work.DragMissing", row.FileName); return null; }
        try
        {
            var folder = GetDataDirectory("Temp");
            RemoveOldDragCopies(folder);
            var name = row.FileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                ? "RandomEverywhereCompanion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".log" : row.FileName;
            // Each drag gets its own folder with the real file name: the program that received the previous drop (Discord, a browser) may still hold that
            // copy open, and writing over it would fail. The snapshots keep their names, so the person sees what they send.
            var target = Path.Combine(folder, DragFolderPrefix + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(target);
            var copy = Path.Combine(target, name);
            using (var input = new FileStream(row.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                input.CopyTo(output);
            return copy;
        }
        // Any failure of the copy (a file the simulator holds, a folder that cannot be prepared) is said on the status line: a drag that starts nothing and says nothing cannot be reported.
        catch (Exception error) when (error is not OperationCanceledException)
        {
            DragFailure = T("C.Work.DragCopyFailed", row.FileName, error.Message);
            System.Diagnostics.Trace.TraceWarning("Drag copy of {0} failed: {1}", row.FileName, error);
            return null;
        }
    }

    private const string DragFolderPrefix = "drag-";

    /// <summary>Removes the drag copies of earlier drops once they are an hour old; a copy still in use stays and is tried again later.</summary>
    private static void RemoveOldDragCopies(string folder)
    {
        try
        {
            foreach (var old in Directory.EnumerateDirectories(folder, DragFolderPrefix + "*"))
            {
                try { if (DateTime.UtcNow - Directory.GetCreationTimeUtc(old) > TimeSpan.FromHours(1)) Directory.Delete(old, true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Why the last drag copy could not be made, or null when it was made.</summary>
    internal string? DragFailure { get; private set; }

    /// <summary>Shows the reason a drag could not start, on the status line.</summary>
    internal void ShowDragFailure()
    {
        if (string.IsNullOrEmpty(DragFailure)) return;
        Status = DragFailure; StatusColor = "#E2BD7D"; Detail = DragFailure;
    }

    /// <summary>Copies of every log and snapshot that exists, for one drag of all of them.</summary>
    internal string[] PrepareAllDragFiles()
    {
        RefreshWorkFileViews();
        var copies = new List<string>();
        string? firstFailure = null;
        foreach (var row in LogFiles.ToArray())
        {
            if (!row.Exists && row.Caption != T("C.Work.AppLog")) continue; // a snapshot the mission has not written is not a failure
            if (PrepareDragFile(row) is { } copy) copies.Add(copy); else firstFailure ??= DragFailure;
        }
        DragFailure = copies.Count > 0 ? null : firstFailure ?? T("C.Work.DragNone");
        return copies.ToArray();
    }

    /// <summary>Puts back a backup the application made: the files a cleanup removed from the work folder, or the map files before the map fix.</summary>
    private async Task RestoreBackupAsync()
    {
        var picker = new OpenFileDialog { Filter = "Backup (*.zip)|*.zip", Title = T("C.Backup.Pick"), InitialDirectory = GetDataDirectory("Backups") };
        if (picker.ShowDialog() != true) return;
        var kind = BackupRestoreService.Classify(picker.FileName);
        if (kind == BackupKind.Unknown) { _dialogs.ShowInformation(T("C.Backup.Title"), T("C.Backup.Unsupported")); return; }
        var target = kind == BackupKind.Work ? WorkPath : CommunityPath;
        if (!Directory.Exists(target)) { _dialogs.ShowInformation(T("C.Backup.Title"), T("C.Backup.NoTarget")); return; }
        if (!_dialogs.Confirm(T("C.Backup.Title"), T("C.Backup.Confirm", Path.GetFileName(picker.FileName), target))) return;
        await ExecuteAsync(async () =>
        {
            var recovery = GetDataDirectory("RestoreRecovery");
            var restored = await Task.Run(() => BackupRestoreService.Restore(picker.FileName, target, kind, recovery)).ConfigureAwait(true);
            Status = T("C.Backup.Done", restored);
            Detail = picker.FileName;
            if (kind == BackupKind.Work) RefreshWorkFileViews(); else await ReadInventoryAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private async Task CleanupAsync()
    {
        var choices = new List<DialogChoice>
        {
            new("debug", T("C.Cleanup.Debug"), T("C.Cleanup.DebugHint"), true),
            new("presets", T("C.Cleanup.Presets"), T("C.Cleanup.PresetsHint"), false, true),
            new("profiles", T("C.Cleanup.Profiles"), T("C.Cleanup.ProfilesHint"), false, true),
            new("global", T("C.Cleanup.Global"), T("C.Cleanup.GlobalHint"), false, true),
            new("all", T("C.Cleanup.All"), T("C.Cleanup.AllHint"), false, true),
            new("backups", T("C.Cleanup.Backups"), T("C.Cleanup.BackupsHint"), false, true)
        };
        var picked = _dialogs.Choose(T("C.Tools.Clean"), T("C.Cleanup.Intro", WorkPath), choices);
        if (picked is null || picked.Count == 0) return;
        var what = WorkCleanup.None;
        if (picked.Contains("debug")) what |= WorkCleanup.Debug;
        if (picked.Contains("presets")) what |= WorkCleanup.Presets;
        if (picked.Contains("profiles")) what |= WorkCleanup.Presets | WorkCleanup.Profiles;
        if (picked.Contains("global")) what |= WorkCleanup.Global;
        if (picked.Contains("all")) what |= WorkCleanup.All;
        var backups = picked.Contains("backups");
        // The debug files only need the usual confirmation; anything else that is removed is named once more.
        var destructive = picked.Any(id => id != "debug");
        var message = destructive ? T("C.Cleanup.Confirm", string.Join(Environment.NewLine, choices.Where(choice => picked.Contains(choice.Id)).Select(choice => "- " + choice.Title)))
            : T("C.Tools.CleanConfirm");
        if (!_dialogs.Confirm(AppEdition.ProductName, message)) return;
        await ExecuteAsync(async () =>
        {
            var deleted = 0;
            string? backup = null;
            if (what != WorkCleanup.None)
            {
                var result = await Task.Run(() => CompanionWorkFolderService.Cleanup(WorkPath, Path.Combine(GetDataDirectory("Backups"), "Work"), what)).ConfigureAwait(true);
                deleted = result.DeletedFiles; backup = result.BackupPath;
            }
            var removedBackups = backups ? await Task.Run(() => ClearBackups(GetDataDirectory("Backups"), backup)).ConfigureAwait(true) : 0;
            Status = T("C.Cleanup.Done", deleted, removedBackups);
            Detail = backup ?? string.Empty;
            RefreshWorkFileViews();
        }).ConfigureAwait(true);
    }

    /// <summary>Clears ordinary backups, preserving the latest cleanup backup and older sound-update recovery evidence.</summary>
    internal static int ClearBackups(string root, string? keep)
    {
        var removed = 0;
        Visit(root, 0);
        return removed;

        void Visit(string directory, int depth)
        {
            // A deeply nested or linked tree is not an ordinary application backup.
            if (depth > 64 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || IsLegacySoundStaging(directory)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (depth >= 64 || IsLegacySoundStaging(entry)) continue;
                        Visit(entry, depth + 1);
                        // This fails harmlessly for retained or inaccessible content.
                        Directory.Delete(entry, recursive: false);
                    }
                    else if (keep is null || !entry.Equals(keep, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(entry);
                        removed++;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        bool IsLegacySoundStaging(string directory)
        {
            var relative = Path.GetRelativePath(root, directory).Split(Path.DirectorySeparatorChar);
            if (relative.Length == 2 && relative[0].Equals("Maps", StringComparison.OrdinalIgnoreCase) && relative[1].Equals("Recovery", StringComparison.OrdinalIgnoreCase)) return true;
            // Old releases retained .previous originals here after incomplete rollback.
            // Without a journal these are evidence to preserve, not automatic recovery inputs.
            return relative.Length == 2 && relative[0].Equals("Sounds", StringComparison.OrdinalIgnoreCase) &&
                relative[1].StartsWith("staging-", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(relative[1]["staging-".Length..], "N", out _);
        }
    }
}
