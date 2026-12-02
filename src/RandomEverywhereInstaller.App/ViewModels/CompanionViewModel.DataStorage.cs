using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Storage;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>An old data folder found on this PC, described for the user.</summary>
public sealed record LegacyDataRow(string Kind, string Path, string Title, string Info, string Size, bool CanImport, bool CanOpen);

public sealed partial class CompanionViewModel
{
    public string DataStoragePath => string.IsNullOrWhiteSpace(_settings.DataStoragePath)
        ? CompanionStoragePaths.DefaultDataRoot : _settings.DataStoragePath;
    public string PreviousDataStoragePaths => string.Join(Environment.NewLine, _settings.PreviousDataStoragePaths ?? []);
    public ICommand BrowseDataStorageCommand { get; private set; } = null!;
    public ICommand DefaultDataStorageCommand { get; private set; } = null!;
    private CancellationTokenSource? _dataMigrationCancellation;
    private Task<DataMigrationResult>? _dataMigrationCopy;
    public bool IsDataMigrationActive => _dataMigrationCancellation is not null;
    public ICommand CancelDataMigrationCommand { get; private set; } = null!;
    public ObservableCollection<LegacyDataRow> LegacyRows { get; } = [];
    public bool HasLegacyDataPaths => LegacyRows.Count > 0;
    public ICommand OpenLegacyCommand { get; private set; } = null!;
    public ICommand ImportLegacyCommand { get; private set; } = null!;

    internal string? LegacySearchRoot { get; set; }
    private async Task RefreshLegacyDataAsync()
    {
        var community = CommunityPath;
        var local = LegacySearchRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var previous = (_settings.PreviousDataStoragePaths ?? []).Concat(_settings.PreviousAudioStoragePaths ?? []).ToArray();
        IReadOnlyList<LegacyStorageLocation> locations;
        try
        {
            locations = await StartupPhase.RunAsync("inventory/legacy-storage", () =>
            {
                InitializationCheck?.Invoke("legacy");
                _initializationCancellation.Token.ThrowIfCancellationRequested();
                return LegacyStorageInventory.Inspect(community, local, previous);
            }, _initializationCancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed) { return; }
        if (_disposed) return;
        ShowLegacyRows(locations.Select(location => DescribeLegacy(location, null)));
        // Counting the files of a large audio folder takes a while: the rows appear at once and get their size later, without holding the application busy.
        _ = FillLegacySizesAsync(locations);
    }

    private void ShowLegacyRows(IEnumerable<LegacyDataRow> rows)
    {
        LegacyRows.Clear();
        foreach (var row in rows) LegacyRows.Add(row);
        OnPropertyChanged(nameof(HasLegacyDataPaths));
    }

    private async Task FillLegacySizesAsync(IReadOnlyList<LegacyStorageLocation> locations)
    {
        try
        {
            var counted = await Task.Run(() => locations.Select(location => (location, Count(location))).ToArray()).ConfigureAwait(true);
            if (!_disposed) ShowLegacyRows(counted.Select(item => DescribeLegacy(item.location, item.Item2)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* the rows keep their placeholder size */ }
    }

    private static (int Files, long Bytes) Count(LegacyStorageLocation location)
    {
        long bytes = 0; var files = 0;
        if (location.Warning is not null) return (0, 0);
        try
        {
            foreach (var file in new DirectoryInfo(location.Path).EnumerateFiles("*", SearchOption.AllDirectories)) { bytes += file.Length; files++; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* a partial count is enough for the label */ }
        return (files, bytes);
    }

    /// <summary>One old data folder in words the user understands: what it holds, how big it is, what can be done with it.</summary>
    private LegacyDataRow DescribeLegacy(LegacyStorageLocation location, (int Files, long Bytes)? counted)
    {
        var canImport = location.Warning is null && location.Kind is "Audio" or "MissionDownloads" or "Previous" && counted is not { Files: 0 };
        var size = location.Warning is not null ? location.Warning
            : counted is { } c ? T("C.Data.LegacySize", c.Files, FormatBytes(c.Bytes)) : T("C.Data.Counting");
        return new LegacyDataRow(location.Kind, location.Path, T("C.Data.Kind." + location.Kind), T("C.Data.KindInfo." + location.Kind), size, canImport, location.Warning is null);
    }
    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " MB",
        _ => Math.Max(1, bytes / 1024).ToString(System.Globalization.CultureInfo.CurrentCulture) + " KB"
    };

    /// <summary>Copies a compatible old folder into the current one: verified, nothing overwritten (a conflict stops it), the originals stay where they are.</summary>
    private async Task ImportLegacyAsync(LegacyDataRow? row)
    {
        if (row is null || !row.CanImport) return;
        var destination = row.Kind switch
        {
            "Audio" => StoragePath,
            "MissionDownloads" => CompanionStoragePaths.ManagedPath(DataStoragePath, "MissionDownloads"),
            _ => DataStoragePath
        };
        if (!_dialogs.Confirm(T("C.Data.Import"), T("C.Data.ImportConfirm", row.Title, row.Size, destination))) return;
        if (!TryLeaveAudioEdits()) return;
        StopCatalogPreview();
        if (_runtime is not null) { await _runtime.DisposeAsync().ConfigureAwait(true); _runtime = null; _poll.Stop(); }
        await ExecuteAsync(async () =>
        {
            Status = T("C.Data.Copying");
            var result = row.Kind == "Audio"
                ? await Task.Run(() => VerifiedDataMigration.CopyAudio(row.Path, destination, CancellationToken.None)).ConfigureAwait(true)
                : await Task.Run(() => VerifiedDataMigration.Copy(row.Path, destination, CancellationToken.None)).ConfigureAwait(true);
            _snapshot = default;
            Status = T("C.Data.ImportDone", result.Copied, result.Reused);
            Detail = result.JournalPath;
            await RefreshLegacyDataAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }
    private string GetDataDirectory(string relative)
    {
        CompanionStoragePaths.Prepare(DataStoragePath, CommunityPath);
        var path = CompanionStoragePaths.ManagedPath(DataStoragePath, relative);
        Directory.CreateDirectory(path);
        CompanionStoragePaths.RejectLinks(path);
        return path;
    }

    private void InitializeDataStorage()
    {
        OpenLegacyCommand = new RelayCommand<LegacyDataRow>(row => { if (row is not null) OpenFolder(row.Path); });
        ImportLegacyCommand = new AsyncRelayCommandWithParameter<LegacyDataRow>(ImportLegacyAsync, row => !IsBusy && !IsRunning && row is { CanImport: true });
        CancelDataMigrationCommand = new RelayCommand(() => _dataMigrationCancellation?.Cancel(), () => IsDataMigrationActive);
        BrowseDataStorageCommand = new AsyncRelayCommand(async () =>
        {
            var parent = _folders.PickFolder(DataStoragePath, T("C.Data.Title"));
            if (parent is not null)
                await ExecuteAsync(() => ChangeDataStorageAsync(Path.Combine(parent, "RandomAndEverywhereCompanion")));
        }, () => !IsBusy && !IsRunning);
        DefaultDataStorageCommand = new AsyncRelayCommand(
            () => ExecuteAsync(() => ChangeDataStorageAsync(CompanionStoragePaths.DefaultDataRoot)),
            () => !IsBusy && !IsRunning);
    }

    internal async Task ChangeDataStorageAsync(string candidate)
    {
        candidate = CompanionStoragePaths.ValidateRoot(candidate, CommunityPath);
        var previous = DataStoragePath;
        if (candidate.Equals(previous.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return;
        if (!_dialogs.Confirm(T("C.Data.Title"), T("C.Data.Confirm", previous, candidate)))
            return;
        // Do not make recovery snapshots invisible by changing roots while they
        // are retained. Their cleanup/recovery remains an explicit operation.
        var retained = _engine.SessionDirectory;
        if (RandomEverywhereInstaller.Infrastructure.Companion.SoundXmlIntegrationService.HasPendingRecovery(previous))
            throw new IOException(T("C.Data.Recovery", Path.Combine(previous, "SoundXmlRecovery")));
        if (BasepackSoundUpdateService.HasPendingRecovery(previous))
            throw new IOException(T("C.Data.Recovery", Path.Combine(previous, "BasepackSoundRecovery")));
        if (HasPendingStorageTransactions())
            throw new IOException(T("C.Data.Recovery", previous));
        if (_engine.HasUnresolvedSessionEvidence)
            throw new IOException(T("C.Data.Recovery", retained));
        if (!TryLeaveAudioEdits()) return;
        StopCatalogPreview();
        if (_runtime is not null) { await _runtime.DisposeAsync().ConfigureAwait(true); _runtime = null; _poll.Stop(); }
        using var cancellation = new CancellationTokenSource();
        _dataMigrationCancellation = cancellation;
        OnPropertyChanged(nameof(IsDataMigrationActive)); RefreshCommands();
        DataMigrationResult migration;
        try
        {
            Status = T("C.Data.Copying");
            _dataMigrationCopy = Task.Run(() => VerifiedDataMigration.Copy(previous, candidate, cancellation.Token,
                allowMissingSource: string.IsNullOrWhiteSpace(_settings.DataStoragePath)), cancellation.Token);
            migration = await _dataMigrationCopy.ConfigureAwait(true);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
        }
        finally
        {
            _dataMigrationCancellation = null;
            OnPropertyChanged(nameof(IsDataMigrationActive)); RefreshCommands();
        }
        var oldSetting = _settings.DataStoragePath;
        var oldHistory = _settings.PreviousDataStoragePaths ?? [];
        var oldAudio = _settings.AudioStoragePath;
        var oldAudioHistory = _settings.PreviousAudioStoragePaths ?? [];
        var previousAudio = StoragePath;
        var moveAudio = CompanionStoragePaths.IsWithin(previousAudio, previous);
        if (moveAudio)
        {
            var relativeAudio = Path.GetRelativePath(previous, previousAudio);
            _settings.AudioStoragePath = relativeAudio == "." ? candidate : CompanionStoragePaths.ManagedPath(candidate, relativeAudio);
            _settings.PreviousAudioStoragePaths = oldAudioHistory.Append(previousAudio).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        _settings.DataStoragePath = candidate;
        _settings.PreviousDataStoragePaths = oldHistory.Append(previous).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        try { _store.Save(_settings); }
        catch
        {
            _settings.DataStoragePath = oldSetting;
            _settings.PreviousDataStoragePaths = oldHistory;
            _settings.AudioStoragePath = oldAudio;
            _settings.PreviousAudioStoragePaths = oldAudioHistory;
            throw;
        }
        _engine.DataStorageRoot = candidate;
        OnPropertiesChanged(nameof(DataStoragePath), nameof(PreviousDataStoragePaths));
        if (moveAudio)
        {
            _snapshot = default;
            RecordedPacks.Clear(); Voices.Clear(); TextPacks.Clear(); CatalogVoices.Clear(); CatalogVoice = null;
            OnPropertiesChanged(nameof(StoragePath), nameof(StorageWarning), nameof(HasStorageWarning), nameof(PreviousStoragePaths), nameof(HasPreviousStorage));
        }
        Status = T("C.Data.Changed");
        Detail = T("C.Data.Summary", migration.Copied, migration.Reused, previous, candidate) + Environment.NewLine + migration.JournalPath;
        _dialogs.ShowInformation(T("C.Data.Title"), Detail);
    }
}
