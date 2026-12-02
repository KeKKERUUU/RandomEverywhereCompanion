using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One line of the updates page: the program, the mission or a voice pack, with what is installed and what is published.</summary>
public sealed class UpdateItemRow(string title) : ObservableObject
{
    private string _detail = string.Empty, _state = string.Empty;
    private string _notes = string.Empty;
    private bool _hasUpdate, _selected;
    public string Title { get; private set; } = title;
    public string Detail { get => _detail; set => SetProperty(ref _detail, value); }
    public string State { get => _state; set => SetProperty(ref _state, value); }
    public string Notes { get => _notes; set { if (SetProperty(ref _notes, value)) OnPropertyChanged(nameof(HasNotes)); } }
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public bool HasUpdate { get => _hasUpdate; set { if (SetProperty(ref _hasUpdate, value)) { Selected = value; OnPropertyChanged(nameof(StateColor)); OnPropertyChanged(nameof(HasInstall)); } } }
    /// <summary>Installs just this row (its own button); the page-wide button installs every ticked row.</summary>
    public ICommand? InstallCommand { get; set; }
    public bool HasInstall => HasUpdate && InstallCommand is not null;
    /// <summary>A package of another author that is outdated and has no archive on this PC: the button opens its download page, and the archive found in Downloads becomes the normal update.</summary>
    public ICommand? DownloadCommand { get; set; }
    public bool HasDownload => DownloadCommand is not null && !HasInstall;
    /// <summary>Ticked rows are installed by the update button; a row without an update cannot be ticked.</summary>
    public bool Selected { get => _selected; set => SetProperty(ref _selected, value); }
    public string StateColor => HasUpdate ? "#E2BD7D" : "#8ACBA6";
    public void Retitle(string title) { Title = title; OnPropertyChanged(nameof(Title)); }
}

/// <summary>One page and one click for the program, the mission and the voice packs.</summary>
public sealed partial class CompanionViewModel
{
    private ApplicationUpdateInfo? _appUpdate;
    private ApplicationReleaseNotes? _appReleaseNotes;
    private bool _appChecked, _appCheckFailed, _appNoRelease, _appCheckOffline;
    private string _appLastErrorCode = string.Empty;
    public ObservableCollection<UpdateItemRow> UpdateRows { get; } = [];
    /// <summary>First tab: only what has a newer version.</summary>
    public ObservableCollection<UpdateItemRow> AvailableRows { get; } = [];
    public bool HasAvailableRows => AvailableRows.Count > 0;
    public bool ShowNothingAvailable => !HasAvailableRows;
    public bool ShowNoRecorded => !HasRecordedRows;
    /// <summary>Second tab: the program, the mission and the screen language of the mission.</summary>
    public ObservableCollection<UpdateItemRow> AppRows { get; } = [];
    /// <summary>Last tab, synthetic group: the text packs of the voices.</summary>
    public ObservableCollection<UpdateItemRow> SyntheticRows { get; } = [];
    /// <summary>Last tab, recorded group: the recorded voice addons installed in the Community folder.</summary>
    public ObservableCollection<UpdateItemRow> RecordedRows { get; } = [];
    public bool HasRecordedRows => RecordedRows.Count > 0;
    public ICommand UpdateAllCommand { get; private set; } = null!;
    public ICommand CheckAllUpdatesCommand { get; private set; } = null!;
    public bool HasAnyUpdate => (_appUpdate is not null && !KeepCurrentBuild) || HasMissionUpdate || TrainScriptPending || LanguageUpdatesPending || ArchiveUpdatesPending || PackUpdates.Any(row => row.HasUpdate);
    public string UpdatesSummary => !_appChecked ? T("C.Upd.NotChecked") : _appCheckFailed || _trainCheckFailed || PackUpdates.Any(row => row.CheckFailed) ? T("C.Upd.CheckFailed") : HasAnyUpdate || AddonRows.Concat(RecordedRows).Any(row => row.HasDownload) ? T("C.Upd.Available") : T("C.Upd.Current");
    public int AvailableUpdateCount => UpdateRows.Count(row => row.HasUpdate) + (TrainScriptPending ? 1 : 0) + (LanguageUpdatesPending ? 1 : 0) + _archiveUpdates.Count;
    public int SelectedUpdateCount => UpdateRows.Count(row => row.HasUpdate && row.Selected) + (TrainScriptPending && _trainRow.Selected ? 1 : 0) + (LanguageUpdatesPending && _languageUpdateRow.Selected ? 1 : 0) + _archiveUpdates.Count(item => item.Row.Selected);
    public string UpdateAllLabel => !HasAnyUpdate ? T(_appCheckFailed ? "C.Upd.StateUnknown" : "C.Upd.UpToDate") : SelectedUpdateCount == AvailableUpdateCount ? T("C.Upd.UpdateAll") : T("C.Upd.UpdateSelected", SelectedUpdateCount);

    /// <summary>The mission addons with their installed version and state, read-only: they are installed from the setup, not updated from here.</summary>
    public ObservableCollection<UpdateItemRow> AddonRows { get; } = [];
    public bool HasAddonRows => AddonRows.Count > 0;

    private UpdateItemRow _appRow = null!, _missionRow = null!;

    private void InitializeUpdates()
    {
        UpdateAllCommand = new AsyncRelayCommand(UpdateAllAsync, () => !IsBusy && HasAnyUpdate && SelectedUpdateCount > 0);
        InitializeBuildSelection();
        InstalledNotesCommand = new RelayCommand(() => ShowInstalledNotes(RunningBuildKey));
        // The Recheck button asks the configured update sources again.
        CheckAllUpdatesCommand = new AsyncRelayCommand(async () =>
        {
            // The button also reads the Community folder again, so packages changed outside the program show their real state (issue 93).
            if (HasCommunity) await ReadInventoryAsync().ConfigureAwait(true);
            using (RandomEverywhereInstaller.Infrastructure.Updates.UpdateNetworkPolicy.Force()) await CheckAllUpdatesAsync().ConfigureAwait(true);
        }, () => !IsBusy);
        _appRow = new UpdateItemRow(T("C.Upd.App"));
        _missionRow = new UpdateItemRow(T("C.Upd.Mission"));
        InitializeTrainScript();
        InitializeLanguageUpdates();
        UpdateRows.Add(_appRow); UpdateRows.Add(_missionRow);
        foreach (var pack in PackUpdates) UpdateRows.Add(new UpdateItemRow(T("C.Upd.Pack", pack.Name)));
        foreach (var row in UpdateRows.Append(_trainRow).Append(_languageUpdateRow)) row.InstallCommand = RowInstallCommand(row);
        foreach (var row in UpdateRows) row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(UpdateItemRow.Selected)) return;
            OnPropertyChanged(nameof(UpdateAllLabel)); RefreshCommands();
        };
        RefreshUpdateRows();
    }

    private AsyncRelayCommand RowInstallCommand(UpdateItemRow row) => new AsyncRelayCommand(() => UpdateOneAsync(row), () => !IsBusy && row.HasUpdate);

    /// <summary>The button of one row: only that row is ticked for the same confirmation and installation as the page-wide button.</summary>
    private async Task UpdateOneAsync(UpdateItemRow target)
    {
        var rows = UpdateRows.Append(_trainRow).Append(_languageUpdateRow).Concat(_archiveUpdates.Select(item => item.Row)).ToArray();
        var saved = rows.Select(row => row.Selected).ToArray();
        foreach (var row in rows) row.Selected = row == target && row.HasUpdate;
        try { await UpdateAllAsync().ConfigureAwait(true); }
        finally { for (var i = 0; i < rows.Length; i++) if (rows[i].HasUpdate) rows[i].Selected = saved[i]; }
    }

    private void RefreshUpdateRows()
    {
        EnsureInstalledPackChannels();
        _appRow.Retitle(T("C.Upd.App"));
        _appRow.HasUpdate = _appUpdate is not null && !KeepCurrentBuild;
        var currentNotes = _appReleaseNotes is not null && System.Version.TryParse(AppEdition.Version, out var currentVersion) && _appReleaseNotes.Version == currentVersion &&
            (_appReleaseNotes.Channel != "test" || AppEdition.BuildId.Length == 10 && _appReleaseNotes.BuildId.Equals(AppEdition.BuildId, StringComparison.Ordinal))
            ? _appReleaseNotes.Notes : null;
        _appRow.Notes = _appCheckFailed && _appLastErrorCode == "UPDATE-CONFIG" ? T("Update.TestNotConfigured")
            : _appCheckFailed && _appLastErrorCode == "UPDATE-TEST-BUILD-UNKNOWN" ? T("Update.TestBuildUnknown")
            : _appNoRelease && _appUpdate is null && currentNotes is null
                ? T(_appLastErrorCode == "UPDATE-TEST-NO-RELEASE" ? "C.Upd.AppNoTestRelease" : "C.Upd.AppNoPublicRelease")
                : DisplayReleaseNotes(_appCheckFailed ? null : _appUpdate?.Notes ?? currentNotes);
        _appRow.Detail = (_appUpdate is not null ? "v" + AppEdition.UiVersion + " → v" + AppEdition.UpdateLabel(_appUpdate) : "v" + AppEdition.UiVersion)
            + " · " + T(AppEdition.UpdateChannel == "test" ? "C.Upd.ChannelTest" : "C.Upd.ChannelStable");
        _appRow.State = KeepCurrentBuild ? T("C.Upd.KeepBuild") : !_appChecked ? string.Empty : _appUpdate is not null ? T("C.Upd.StateNew")
            : _appCheckFailed && _appLastErrorCode == "UPDATE-CONFIG" ? T("C.Upd.StateUnconfigured")
            : _appCheckFailed && _appLastErrorCode == "UPDATE-TEST-BUILD-UNKNOWN" ? T("C.Upd.StateBuildUnknown")
            : _appCheckFailed ? T(_appCheckOffline ? "C.Upd.StateOffline" : "C.Upd.StateUnknown") : _appNoRelease ? T("C.Upd.StateNoRelease") : T("C.Upd.StateOk");
        _missionRow.Retitle(T("C.Upd.Mission"));
        _missionRow.HasUpdate = HasMissionUpdate;
        var missionNotesMatch = _missionCheckCommunity.Equals(CommunityPath, StringComparison.OrdinalIgnoreCase) &&
            _publishedMission is not null && (HasMissionUpdate || _installedMissionRevision is not null && MissionReleaseVersion.Compare(_publishedMission.Version, _installedMissionRevision) == 0);
        _missionRow.Notes = DisplayReleaseNotes(missionNotesMatch ? _publishedMission?.Notes : null);
        var installed = _installedMissionRevision?.Display ?? (HasCommunity ? T("C.Mission.Unknown") : T("C.Mission.Missing"));
        _missionRow.Detail = HasMissionUpdate && _publishedMission is not null ? installed + " → " + _publishedMission.Version.Display : installed;
        _missionRow.State = _publishedMission is null || _missionCheckCommunity != CommunityPath ? string.Empty : HasMissionUpdate ? T("C.Upd.StateNew") : T("C.Upd.StateOk");
        for (var index = 0; index < PackUpdates.Count; index++)
        {
            var pack = PackUpdates[index]; var row = UpdateRows[index + 2];
            pack.Installed = _installedPackVersions.GetValueOrDefault(pack.Name);
            MarkWantedPack(pack);
            row.Retitle(T("C.Upd.Pack", pack.Name));
            row.HasUpdate = pack.HasUpdate;
            row.Notes = pack.CheckFailed ? string.Empty : pack.Info?.Notes ?? string.Empty;
            row.Detail = pack.HasUpdate ? (pack.Installed > 0 ? "v" + pack.Installed : T("C.Packs.NotInstalledShort")) + " → v" + pack.Published : pack.Installed > 0 ? "v" + pack.Installed : T("C.Packs.NotInstalledShort");
            row.State = pack.CheckFailed ? T("C.Upd.StateUnknown") : pack.Published == 0 ? string.Empty : pack.HasUpdate ? T("C.Upd.StateNew") : pack.Installed == 0 ? T("C.Packs.NotInstalledShort") : T("C.Upd.StateOk");
        }
        RefreshTrainRow();
        RefreshLanguageUpdateRow();
        RefreshAddonRows();
        RefreshUpdateGroups();
        OnPropertiesChanged(nameof(HasAnyUpdate), nameof(UpdatesSummary), nameof(UpdateAllLabel), nameof(AvailableUpdateCount), nameof(HomeUpdatesStatus), nameof(HomeUpdatesAlert));
        RefreshCommands();
    }

    private void RefreshAddonRows()
    {
        AddonRows.Clear(); RecordedRows.Clear();
        foreach (var package in InstalledPackages.Where(item => PackageScopes.Includes(PackageScope.Mission, item.Result.Definition)).OrderBy(item => item.SortRank))
            AddonRows.Add(AddonUpdateRow(package));
        foreach (var package in InstalledPackages.Where(item => PackageScopes.IsVoicePack(item.Result.Definition)).OrderBy(item => item.SortRank))
            RecordedRows.Add(AddonUpdateRow(package));
        OnPropertiesChanged(nameof(HasAddonRows), nameof(HasRecordedRows), nameof(ShowNoRecorded));
    }

    /// <summary>An addon row of the dependencies and voices tabs: with an archive newer than the installed copy it says so and updates from its own button.</summary>
    private UpdateItemRow AddonUpdateRow(PackageStatusViewModel package)
    {
        var archive = _archiveUpdates.FirstOrDefault(item => item.Candidate.Package.Definition.Id == package.Result.Definition.Id);
        if (archive.Row is null)
        {
            var state = package.HasVerificationWarning && package.VerificationWarning.Length > 0
                ? package.VerificationWarning
                : package.StateText;
            return new UpdateItemRow(package.Name)
            {
                Detail = package.InfoLine,
                State = state,
                HasUpdate = package.Result.IsOutdated || !package.Result.RequirementSatisfied,
                DownloadCommand = (package.Result.IsOutdated || !package.Result.RequirementSatisfied) && package.HasPage
                    ? new RelayCommand(() => OpenVoicePackPageCommand.Execute(package)) : null
            };
        }
        return new UpdateItemRow(package.Name) { Detail = archive.Row.Detail, State = archive.Row.State, HasUpdate = true, InstallCommand = archive.Row.InstallCommand };
    }

    /// <summary>The tabs show the same row objects regrouped: what is new, the program side, the synthetic voices.</summary>
    private void RefreshUpdateGroups()
    {
        AvailableRows.Clear();
        foreach (var row in UpdateRows.Where(row => row.HasUpdate)) AvailableRows.Add(row);
        if (_trainRow.HasUpdate) AvailableRows.Insert(Math.Min(2, AvailableRows.Count), _trainRow);
        if (_languageUpdateRow.HasUpdate) AvailableRows.Insert(Math.Min(3, AvailableRows.Count), _languageUpdateRow);
        foreach (var item in _archiveUpdates) AvailableRows.Add(item.Row);
        // An outdated package of another author with no archive here is listed too, with the button to its download page.
        foreach (var row in AddonRows.Concat(RecordedRows).Where(row => row.HasDownload)) AvailableRows.Add(row);
        AppRows.Clear();
        AppRows.Add(_appRow); AppRows.Add(_missionRow); AppRows.Add(_trainRow); AppRows.Add(_languageUpdateRow);
        SyntheticRows.Clear();
        foreach (var row in UpdateRows.Skip(2)) SyntheticRows.Add(row);
        OnPropertiesChanged(nameof(HasAvailableRows), nameof(ShowNothingAvailable));
    }

    private string DisplayReleaseNotes(string? body)
    {
        var notes = ReleaseNotesText.Select(body, _localization.CurrentCulture);
        return string.IsNullOrWhiteSpace(notes) ? T("C.MissionUpdate.NoNotes") : notes;
    }

    /// <summary>The voice runtime reports the installed packs only while it runs; the pack files are read from disk too, so the list is right with the simulator disconnected.</summary>
    private void ReadInstalledPacksFromDisk()
    {
        if (_runtime is { IsStarted: true }) return;
        _installedPackVersions.Clear();
        try
        {
            var folder = System.IO.Path.Combine(StoragePath, "voicepacks");
            if (!System.IO.Directory.Exists(folder)) return;
            foreach (var file in System.IO.Directory.EnumerateFiles(folder, "*.xml", System.IO.SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using var reader = System.Xml.XmlReader.Create(file, new System.Xml.XmlReaderSettings { MaxCharactersInDocument = 4 * 1024 * 1024 });
                    var root = System.Xml.Linq.XDocument.Load(reader).Root;
                    if (root?.Name != "voicepack" || !int.TryParse((string?)root.Attribute("version"), out var version) || version <= 0 ||
                        root.Attribute("basever") is { } basis && (!int.TryParse(basis.Value, out var baseVersion) || baseVersion <= 0) ||
                        !HPGMissionCompanion.VersionCompatibility.SupportsMinimum(((string?)root.Attribute("minapp") ?? "").Trim())) continue;
                    var name = ((string?)root.Attribute("name"))?.Trim();
                    if (string.IsNullOrEmpty(name)) name = System.IO.Path.GetFileNameWithoutExtension(file).Trim();
                    _installedPackVersions.TryAdd(name, version);
                }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
            }
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
    }

    private void MarkWantedPack(PackUpdateRow pack) =>
        pack.Wanted = new[] { VoiceLanguage, _settings.SpeechLanguage, _settings.MissionTextLanguage, TextPack?.Id }
            .Any(language => !string.IsNullOrWhiteSpace(language) && language.Equals(pack.Name, StringComparison.OrdinalIgnoreCase));

    private void EnsureInstalledPackChannels()
    {
        ReadInstalledPacksFromDisk();
        foreach (var name in _installedPackVersions.Keys.Select(name => name.ToUpperInvariant()).Order(StringComparer.Ordinal))
        {
            if (name.Length != 2 || !name.All(c => c is >= 'A' and <= 'Z') || PackUpdates.Any(row => row.Name == name)) continue;
            var row = new UpdateItemRow(T("C.Upd.Pack", name));
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(UpdateItemRow.Selected)) return;
                OnPropertyChanged(nameof(UpdateAllLabel)); RefreshCommands();
            };
            row.InstallCommand = RowInstallCommand(row);
            UpdateRows.Add(row);
            // CollectionChanged refreshes the page synchronously: keep both lists aligned first.
            PackUpdates.Add(new PackUpdateRow(name));
        }
    }

    /// <summary>Asks for the program, the mission and the voice packs one after the other; every answer lands on its row.</summary>
    private Task CheckApplicationReleaseAsync() => ExecuteAsync(async () =>
        {
            try
            {
                // A quiet startup check can overlap a selection in the guided setup.
                // Discard the previous channel's result, including a failure, and read the new one.
                while (true)
                {
                    var requestedRing = FollowedRing;
                    try
                    {
                        var update = await _installer.QueryApplicationUpdateAsync(_initializationCancellation.Token);
                        if (requestedRing != FollowedRing) continue;
                        _appUpdate = update;
                        break;
                    }
                    catch (InstallerException) when (requestedRing != FollowedRing) { }
                }
                _appReleaseNotes = _installer.LastApplicationReleaseNotes;
                if (_appReleaseNotes is { } notes)
                    RememberInstalledNotes(BuildKey(notes.Channel, notes.Version.ToString(), notes.BuildId), notes.Notes);
                _appCheckFailed = false; _appNoRelease = false; _appLastErrorCode = string.Empty; _appCheckOffline = false;
            }
            // No release published at the endpoint is an answer (nothing newer), not a failed check.
            catch (Exception exception) when (exception is InstallerException { Code: "UPDATE-NO-RELEASE" or "UPDATE-TEST-NO-RELEASE" } or ApplicationUpdateException { Code: "UPDATE-NO-RELEASE" or "UPDATE-TEST-NO-RELEASE" })
            {
                _appUpdate = null; _appReleaseNotes = null; _appCheckFailed = false; _appNoRelease = true; _appCheckOffline = false;
                _appLastErrorCode = ApplicationCheckErrorCode(exception);
            }
            catch (Exception exception) when (exception is InstallerException or ApplicationUpdateException or HttpRequestException or TaskCanceledException)
            {
                _appUpdate = null; _appReleaseNotes = null; _appCheckFailed = true; _appNoRelease = false;
                _appLastErrorCode = ApplicationCheckErrorCode(exception);
                // The connection is the cause (offline, host unreachable, timeout, GitHub answering with an error): said as such (issue 106).
                _appCheckOffline = exception is HttpRequestException or TaskCanceledException || _appLastErrorCode == "UPDATE-CHECK";
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] check failed; source=application release; code={_appLastErrorCode}; {exception}");
            }
            _appChecked = true;
            RefreshUpdateRows();
        });

    private static string ApplicationCheckErrorCode(Exception exception) => exception switch
    {
        InstallerException installer => installer.Code,
        ApplicationUpdateException update => update.Code,
        _ => string.Empty
    };

    // True when GitHub refused a request during the last check and a saved answer was used instead: such answers may be old, so nothing is offered from them.
    private bool _updatesLimited;

    private async Task CheckAllUpdatesAsync()
    {
        var started = DateTime.UtcNow;
        _updatesLimited = false;
        await CheckApplicationReleaseAsync().ConfigureAwait(true);
        if (HasCommunity) await CheckMissionUpdateAsync().ConfigureAwait(true);
        if (HasCommunity) await CheckTrainScriptAsync().ConfigureAwait(true);
        await CheckLanguageUpdatesAsync().ConfigureAwait(true);
        await CheckPackUpdatesAsync().ConfigureAwait(true);
        await CheckArchiveUpdatesAsync().ConfigureAwait(true);
        _updatesLimited = RandomEverywhereInstaller.Infrastructure.Updates.UpdateNetworkPolicy.LimitServedAtUtc is { } served && served >= started;
        RefreshUpdateRows();
        Status = _updatesLimited ? T("C.Upd.RateLimited") : UpdatesSummary;
        if (_updatesLimited) StatusColor = "#E2BD7D";
    }

    /// <summary>The user confirms once; packs, mission and program are then downloaded, verified and installed. The program goes last because it restarts.</summary>
    private async Task UpdateAllAsync()
    {
        if (!TryLeaveAudioEdits()) return;
        var packs = PackUpdates.Where((row, index) => row.HasUpdate && row.Info is not null && UpdateRows[index + 2].Selected).ToArray();
        // A translation made for a newer English base pack brings that English update with it, installed first (issue 103).
        packs = WithEnglishPrerequisites(packs, out var skipped);
        var mission = HasMissionUpdate && _missionRow.Selected ? _publishedMission : null;
        var app = _appRow.Selected && !KeepCurrentBuild ? _appUpdate : null;
        var script = TrainScriptPending && _trainRow.Selected;
        var languages = LanguageUpdatesPending && _languageUpdateRow.Selected;
        var archives = _archiveUpdates.Where(item => item.Row.Selected).Select(item => item.Candidate).ToArray();
        if (packs.Length == 0 && mission is null && app is null && !script && !languages && archives.Length == 0) return;
        var lines = new List<string>();
        foreach (var archive in archives) lines.Add(archive.Package.Definition.DisplayName + ": " + System.IO.Path.GetFileName(archive.Package.ArchivePath!));
        if (mission is not null) lines.Add(T("C.Upd.Mission") + ": " + (_installedMissionRevision?.Display ?? "?") + " → " + mission.Version.Display);
        lines.AddRange(packs.Select(PackUpdateLine));
        if (skipped.Length > 0) lines.Add(skipped);
        if (languages) lines.Add(T("C.Upd.MissionTexts") + ": " + _languageUpdateRow.Detail);
        if (script) lines.Add(T("C.Upd.TrainScript") + ": " + _trainRow.Detail + " (" + T("C.Upd.TrainBackup") + ")");
        if (app is not null) lines.Add(T("C.Upd.App") + ": v" + AppEdition.UiVersion + " → v" + AppEdition.UpdateLabel(app));
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Upd.Confirm", string.Join(Environment.NewLine, lines)))) return;
        await RunDisconnectedAsync(async () =>
        {
            var proceed = true;
            if (archives.Length > 0)
            {
                proceed = await InstallArchiveUpdatesAsync(archives).ConfigureAwait(true);
                if (!proceed) ReportFailureIfAny();
                else await CheckArchiveUpdatesAsync().ConfigureAwait(true);
            }
            if (proceed && packs.Length > 0)
            {
                await InstallPacksAsync(packs).ConfigureAwait(true);
                if (StatusColor == "#F01B3B") { ReportFailureIfAny(); proceed = false; }
            }
            if (proceed && mission is not null) proceed = await DownloadMissionUpdateAsync(false).ConfigureAwait(true);
            if (proceed && script && !await UpdateTrainScriptAsync().ConfigureAwait(true)) { ReportFailureIfAny(); proceed = false; }
            if (proceed && languages && !await InstallLanguageUpdatesAsync().ConfigureAwait(true)) proceed = false;
            RefreshUpdateRows();
            if (proceed && app is not null && !_disposed) await _installer.CheckForUpdatesAsync(app).ConfigureAwait(true);
            if (proceed && app is null) { Status = T("C.Upd.Done"); StatusColor = "#38D985"; }
        }).ConfigureAwait(true);
    }
}
