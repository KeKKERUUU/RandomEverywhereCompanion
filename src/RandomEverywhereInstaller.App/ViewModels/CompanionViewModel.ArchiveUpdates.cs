using System.Collections.ObjectModel;
using System.IO;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// Updates of the addon packages that come as an archive (flightsim.to, not downloadable by the app): the archive is found in the
/// download folders or dropped on the Updates page, compared with the installed copy, and installed from the same page.
/// </summary>
public sealed partial class CompanionViewModel
{
    private static readonly string[] ArchiveExtensions = [".zip", ".rar", ".7z"];
    private readonly HashSet<string> _droppedArchives = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(UpdateItemRow Row, ArchiveUpdateCandidate Candidate)> _archiveUpdates = [];
    private readonly HashSet<string> _recognizedArchives = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string>? _archiveDownloadFolders;

    /// <summary>Rows of the addons that have a newer archive on this computer.</summary>
    public IEnumerable<UpdateItemRow> ArchiveRows => _archiveUpdates.Select(item => item.Row);
    private bool ArchiveUpdatesPending => _archiveUpdates.Count > 0;

    /// <summary>Looks in the download folders for the archive of every installed addon and keeps those that are newer than the installed copy.</summary>
    private async Task CheckArchiveUpdatesAsync(bool showResult = false)
    {
        if (!HasCommunity) return;
        var found = new List<string>();
        try
        {
            _archiveDownloadFolders ??= DownloadedArchiveFinder.DownloadFolders();
            var installed = InstalledPackages.Where(item => item.Result.State == PackageState.Installed).Select(item => item.Result.Definition.Id).ToHashSet(StringComparer.Ordinal);
            if (installed.Count > 0) found.AddRange(DownloadedArchiveFinder.Find(_archiveDownloadFolders, _settings.Simulator, installed));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        found.AddRange(_droppedArchives.Where(File.Exists));
        var paths = found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = new List<ArchiveUpdateCandidate>();
        try
        {
            // One archive per package: two files for the same package would be ambiguous, so each is judged on its own.
            foreach (var path in paths)
            {
                var one = await _engine.FindArchiveUpdatesAsync([path], _settings.Simulator, CommunityPath, new Progress<InstallerProgress>(_ => { }), CancellationToken.None).ConfigureAwait(true);
                if (one.Count > 0) _recognizedArchives.Add(Path.GetFullPath(path));
                candidates.AddRange(one);
            }
        }
        catch (Exception error) when (error is InstallerException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Archive update check failed: {0}", error.Message);
            if (showResult) _dialogs.ShowError(AppEdition.ProductName, error.Message);
        }
        _archiveUpdates.Clear();
        foreach (var candidate in candidates.Where(item => item.Verdict == ArchiveUpdateVerdict.Update)
                     .GroupBy(item => item.Package.Definition.Id).Select(group => group.OrderByDescending(item => File.GetLastWriteTimeUtc(item.Package.ArchivePath!)).First()))
        {
            var row = new UpdateItemRow(candidate.Package.Definition.DisplayName)
            {
                Detail = T("C.Upd.ArchiveFound", Path.GetFileName(candidate.Package.ArchivePath!)),
                State = T("C.Upd.StateNew"),
                HasUpdate = true
            };
            row.InstallCommand = RowInstallCommand(row);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(UpdateItemRow.Selected)) return;
                OnPropertyChanged(nameof(UpdateAllLabel)); RefreshCommands();
            };
            _archiveUpdates.Add((row, candidate));
        }
        RefreshUpdateRows();
        OnPropertyChanged(nameof(ArchiveRows));
        if (showResult && candidates.Count > 0 && _archiveUpdates.Count == 0)
            _dialogs.ShowInformation(AppEdition.ProductName, T("C.Upd.ArchiveCurrent", string.Join(", ", candidates.Select(item => item.Package.Definition.DisplayName).Distinct())));
    }

    /// <summary>Archives dropped on the Updates page: remembered, compared with the installed addons, offered as updates.</summary>
    public async Task AcceptUpdateArchivesAsync(IReadOnlyCollection<string> dropped)
    {
        if (IsBusy) return;
        var archives = new List<string>();
        foreach (var path in dropped)
        {
            if (Directory.Exists(path))
            {
                try { archives.AddRange(Directory.EnumerateFiles(path).Where(IsUpdateArchive)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            else if (File.Exists(path) && IsUpdateArchive(path)) archives.Add(path);
        }
        if (archives.Count == 0) { _dialogs.ShowError(AppEdition.ProductName, T("Error.ZipDropInvalid")); return; }
        var before = _droppedArchives.Count;
        foreach (var path in archives) _droppedArchives.Add(Path.GetFullPath(path));
        await ExecuteAsync(() => CheckArchiveUpdatesAsync(true)).ConfigureAwait(true);
        // A dropped archive that matches no installed addon is said so, never ignored silently.
        var unrecognized = archives.Where(path => !_recognizedArchives.Contains(Path.GetFullPath(path))).ToArray();
        if (unrecognized.Length > 0 && _droppedArchives.Count > before)
            _dialogs.ShowInformation(AppEdition.ProductName, T("C.Upd.ArchiveUnknown", string.Join(Environment.NewLine, unrecognized.Select(Path.GetFileName))));
    }

    private static bool IsUpdateArchive(string path) => ArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Installs the ticked archives with the same engine as the setup wizard; the voice addons then go through the audio integration.</summary>
    private async Task<bool> InstallArchiveUpdatesAsync(IReadOnlyList<ArchiveUpdateCandidate> items)
    {
        var request = new InstallationRequest(_settings.Simulator, CommunityPath, items.Select(item => item.Package).ToArray(), true, null);
        // The installation shows its progress in the bar at the bottom, like every other long operation.
        IsBusy = true; Progress = 0; StatusColor = "#72BEFF"; Status = T("C.Upd.Installing");
        var progress = new Progress<InstallerProgress>(value =>
        {
            Progress = value.OverallPercent; Detail = value.Detail;
            if (!string.IsNullOrWhiteSpace(value.Message)) Status = value.Message;
        });
        try
        {
            var result = await Task.Run(() => _engine.InstallAsync(request, progress, CancellationToken.None)).ConfigureAwait(true);
            if (!result.Success)
            {
                Status = T("C.Upd.ArchiveFailed"); StatusColor = "#F01B3B";
                return false;
            }
            _engine.RememberInstalledArchives(items);
            foreach (var warning in result.Warnings.Take(3)) System.Diagnostics.Trace.TraceWarning("Archive update: {0}", warning);
            Progress = 100; Detail = string.Empty; Status = T("C.Upd.Done"); StatusColor = "#38D985";
            await ReadInventoryAsync().ConfigureAwait(true);
        }
        catch (Exception error) when (error is InstallerException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status = error.Message; StatusColor = "#F01B3B";
            return false;
        }
        finally { IsBusy = false; }
        if (items.Any(item => RecordedVoicePackIds.Contains(item.Package.Definition.Id))) await CheckSoundIntegrationAsync(true).ConfigureAwait(true);
        return true;
    }
}
