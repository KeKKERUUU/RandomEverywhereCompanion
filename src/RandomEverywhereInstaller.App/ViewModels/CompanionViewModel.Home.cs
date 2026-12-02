using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One row of the voice pack updates: what is installed and what the pack channel publishes.</summary>
public sealed class PackUpdateRow(string name) : ObservableObject
{
    private int _installed, _published;
    private bool _checkFailed, _wanted;
    private string _status = string.Empty;
    public string Name { get; } = name;
    /// <summary>The voice or mission language of the person: only for such a pack a missing copy is worth offering.</summary>
    public bool Wanted { get => _wanted; set { if (SetProperty(ref _wanted, value)) OnPropertyChanged(nameof(HasUpdate)); } }
    public int Installed { get => _installed; set { if (SetProperty(ref _installed, value)) OnPropertyChanged(nameof(HasUpdate)); } }
    public int Published { get => _published; set { if (SetProperty(ref _published, value)) OnPropertyChanged(nameof(HasUpdate)); } }
    public bool CheckFailed { get => _checkFailed; set { if (SetProperty(ref _checkFailed, value)) OnPropertyChanged(nameof(HasUpdate)); } }
    /// <summary>A newer build of an installed pack, or a missing pack of the person's own language. A pack of another language that was never installed is not an update.</summary>
    public bool HasUpdate => !CheckFailed && Published > Installed && (Installed > 0 || Wanted);
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    internal PackUpdateInfo? Info { get; set; }
}

/// <summary>Home page, guided first-run setup, automatic connection, advanced voice options, pack updates and the random voices editor.</summary>
public sealed partial class CompanionViewModel
{
    // ---- language: Windows display language until the user picks one ----
    /// <summary>The Windows display language, captured before the localization service switches the thread to English.</summary>
    internal static CultureInfo SystemUiCulture { get; set; } = CultureInfo.CurrentUICulture;
    internal static string? DetectWindowsCulture(IEnumerable<string> supported, CultureInfo? ui = null)
    {
        ui ??= SystemUiCulture;
        var list = supported.ToArray();
        return list.FirstOrDefault(name => name.Equals(ui.Name, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(name => name.StartsWith(ui.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase));
    }

    // ---- home ----
    public bool IsHomePage => Section == "Home";
    public bool IsSetupPage => Section == "Setup";
    public bool ShowSectionStrip => HasMainPage && !IsHomePage && !IsOptionsPage;
    public ICommand SetAudioModeCommand { get; private set; } = null!;
    public ICommand OpenUpdatesCommand { get; private set; } = null!;
    public string HomeMissionStatus => HasCommunity ? MissionVersionLabel : T("C.Path.SelectCommunity");
    public string HomeSoundStatus => AppHandlesMissionAudio ? AudioModeName + " · " + (IsRecordedMode ? RecordedPack?.Name : TextPack?.Name) : T("C.AudioState.Msfs");
    /// <summary>The source buttons light up only while this application plays the mission audio; with MSFS in charge neither is selected.</summary>
    public bool SyntheticActive => AppHandlesMissionAudio && IsSyntheticMode;
    public bool RecordedActive => AppHandlesMissionAudio && IsRecordedMode;
    public string HomeSpeechStatus => _speechCalibrationActive ? T("C.Speech.Calibration.Paused") : T(SpeechEnabled ? "C.Home.On" : "C.Home.Off");
    public string HomeUpdatesStatus => !HasAnyUpdate ? T("C.Home.CheckUpdates") : AvailableUpdateCount > 1 ? T("C.Home.UpdatesCount", AvailableUpdateCount) : T("C.Home.UpdateAvailable");
    public bool HomeUpdatesAlert => HasAnyUpdate;
    private void NotifyHome()
    {
        OnPropertiesChanged(nameof(HomeMissionStatus), nameof(HomeSoundStatus), nameof(HomeSpeechStatus), nameof(HomeUpdatesStatus), nameof(HomeUpdatesAlert));
        if (_appRow is not null) RefreshUpdateRows();
    }
    private void RelocalizeHome()
    {
        foreach (var choice in OverlapChoices) choice.RefreshText(T("C.Adv.Overlap" + choice.Id));
        foreach (var row in PackUpdates) UpdatePackStatus(row);
        OnPropertiesChanged(nameof(SetupStepTitle), nameof(SetupStepText), nameof(PackUpdatesSummary));
        NotifyHome();
    }

    private void InitializeHome()
    {
        SetAudioModeCommand = new AsyncRelayCommandWithParameter<string>(SetAudioModeAsync, _ => !IsBusy);
        OpenUpdatesCommand = new AsyncRelayCommand(OpenUpdatesAsync, () => !IsBusy);
        GenerateMappingsCommand = new AsyncRelayCommand(PickAndGenerateMappingsAsync, () => !IsBusy && HasCommunity);
        SetupNextCommand = new AsyncRelayCommand(async () =>
        {
            // The sound choices are kept when the user goes on.
            if (SetupStep == SetupSoundStep && HasPendingAudioEdits) await RunDisconnectedAsync(SaveAudioAsync).ConfigureAwait(true);
            if (SetupStep == 2 && !ConfirmWithoutH145()) return;
            SetupStep = Math.Min(SetupLastStep, SetupStep + 1 == SetupRemovedStep ? SetupStep + 2 : SetupStep + 1);
        }, () => !IsBusy && SetupStep < SetupLastStep);
        SetupBackCommand = new RelayCommand(() => SetupStep = Math.Max(1, SetupStep - 1 == SetupRemovedStep ? SetupStep - 2 : SetupStep - 1), () => !IsBusy && SetupStep > 1);
        SetupSoundModeCommand = new RelayCommand<string>(SetupSoundMode);
        SetupModeCommand = new RelayCommand<string>(mode => SetupAdvanced = mode == "Advanced");
        OpenStorageCommand = new RelayCommand(() => OpenFolder(StoragePath), () => Directory.Exists(StoragePath));
        SetupInstallCommand = new AsyncRelayCommand(SetupInstallAsync, () => !IsBusy && Directory.Exists(CommunityPath));
        SetupSkipCommand = new RelayCommand(SetupSkip, () => !IsBusy);
        RunSetupCommand = new RelayCommand(() => { SetupStep = 1; Section = "Setup"; }, () => !IsBusy);
        CheckPackUpdatesCommand = new AsyncRelayCommand(CheckPackUpdatesAsync, () => !IsBusy);
        InstallPackUpdatesCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(InstallPackUpdatesAsync), () => !IsBusy && PackUpdates.Any(row => row.HasUpdate));
        EditPoolCommand = new AsyncRelayCommandWithParameter<ActorVoiceViewModel>(EditPoolAsync, actor => actor is { CanRandom: true } && CanEditAudio);
        foreach (var name in new[] { "EN", "DE", "FR" }) PackUpdates.Add(new PackUpdateRow(name));
        foreach (var id in new[] { "1", "2", "0" }) OverlapChoices.Add(new CompanionChoice(id, T("C.Adv.Overlap" + id)));
        _latestTimer = new DispatcherTimer(TimeSpan.FromMinutes(30), DispatcherPriority.Background, async (_, _) => await FeedLatestMissionAsync(), Dispatcher.CurrentDispatcher);
        _latestTimer.Start();
        StartSnapshotWatch();
        PackUpdates.CollectionChanged += (_, _) => NotifyHome();
        InitializeUpdates();
    }

    // The mode switch of the home page: stops a running session, changes the mode and connects again when it was connected.
    private async Task SetAudioModeAsync(string? mode)
    {
        if (mode is not ("Recorded" or "Synthetic") || !TryLeaveAudioEdits()) return;
        // Picking a voice source means this application plays the mission audio.
        if (!AppHandlesMissionAudio) AppHandlesMissionAudio = true;
        var wanted = mode == "Recorded" ? CompanionAudioMode.Recorded : CompanionAudioMode.Synthetic;
        if (_settings.AudioMode == wanted) return;
        var wasRunning = IsRunning;
        if (wasRunning) await StopAudioAsync().ConfigureAwait(true);
        _settings.AudioMode = wanted;
        _store.Save(_settings);
        OnPropertiesChanged(nameof(ManageVoicesSuffix), nameof(IsRecordedMode), nameof(IsSyntheticMode), nameof(CanAdjustRecordedVolume), nameof(AudioModeName), nameof(SelectedPackName), nameof(AudioAvailabilityHint), nameof(AudioEditsHint), nameof(HomeSoundStatus), nameof(MissionAudioNote), nameof(AudioSessionStatus), nameof(SyntheticActive), nameof(RecordedActive));
        OnPropertiesChanged(SetupViewProperties);
        RefreshCommands();
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            ApplySnapshot(await _runtime!.RequestAsync("stop").ConfigureAwait(true), false);
            Status = T("C.Status.Ready");
        }).ConfigureAwait(true);
        // Recorded voices need a mapping per installed pack: look for the packs that still lack one (the user creates them).
        if (wanted == CompanionAudioMode.Recorded) await RefreshPendingMappingsAsync().ConfigureAwait(true);
        if (wasRunning && StartCommand.CanExecute(null)) await StartAudioAsync().ConfigureAwait(true);
        NotifyHome();
    }

    /// <summary>Installed voice packs whose recordings have no mapping yet (found from the sound.xml, nothing is written).</summary>
    public ObservableCollection<CompanionChoice> PendingMappings { get; } = [];
    public bool HasPendingMappings => PendingMappings.Count > 0;
    public string PendingMappingsText => T("C.Rec.PendingList", string.Join(", ", PendingMappings.Select(item => item.Name)));
    private async Task RefreshPendingMappingsAsync()
    {
        SoundMappingReport? report = null;
        if (HasCommunity)
        {
            try { report = await Task.Run(() => SoundMappingGenerator.Generate(CommunityPath, true)).ConfigureAwait(true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        // Packs without a mapping are not a fault: the mapping is written here from the sound.xml (the audio mode is not touched) and said once.
        if (report is { Created.Count: > 0 } && !IsBusy)
        {
            try
            {
                var written = await Task.Run(() => SoundMappingGenerator.Generate(CommunityPath)).ConfigureAwait(true);
                if (written.Created.Count > 0)
                {
                    if (IsRecordedMode) await RecordedLibraryActionAsync("recorded-reload").ConfigureAwait(true);
                    Status = T("C.Rec.Generated", written.Created.Count, written.TotalSounds); Detail = string.Join("; ", written.Created.Select(item => item.Creator)); StatusColor = "#38D985";
                    RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[INFO] [AUDIO] sound mappings written automatically; files={string.Join("; ", written.Created.Select(item => item.File))}"));
                    report = new SoundMappingReport([], report.AlreadyMapped + written.Created.Count, report.SoundFolders);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        PendingMappings.Clear();
        foreach (var item in report?.Created ?? []) PendingMappings.Add(new CompanionChoice(item.Creator, item.Creator, T("C.Rec.Recordings", item.Sounds)));
        OnPropertiesChanged(nameof(HasPendingMappings), nameof(PendingMappingsText), nameof(GenerateMappingsText), nameof(GenerateMappingsHintText));
    }

    public string GenerateMappingsHintText => T("C.Rec.GenerateHint") + (HasPendingMappings ? Environment.NewLine + Environment.NewLine + T("C.Rec.PendingHint", PendingMappings.Count, string.Join(", ", PendingMappings.Select(item => item.Name))) : string.Empty);
    public string GenerateMappingsText => HasPendingMappings ? T("C.Rec.GenerateCount", PendingMappings.Count) : T("C.Rec.Generate");
    /// <summary>Asks which of the packs found without a mapping to map (several can be ticked), then writes them.</summary>
    public event Func<IReadOnlyList<MappingPackRow>, bool>? MappingPicker;

    private async Task PickAndGenerateMappingsAsync()
    {
        await RefreshPendingMappingsAsync().ConfigureAwait(true);
        if (PendingMappings.Count == 0)
        {
            Status = T("C.Rec.NothingToGenerate"); Detail = string.Empty; StatusColor = "#9EB5C7";
            return;
        }
        var rows = PendingMappings.Select(item => new MappingPackRow(item.Id, item.Name, item.Detail)).ToArray();
        if (MappingPicker?.Invoke(rows) != true) return;
        var chosen = rows.Where(row => row.Checked).Select(row => row.Id).ToArray();
        if (chosen.Length == 0) return;
        await RunDisconnectedAsync(() => GenerateMappingsAsync(true, chosen)).ConfigureAwait(true);
        ShowMappingNote();
    }

    // SoundMappings.xml from the sound.xml of the chosen packs (every pack that lacks one when none is named); the list of packs is then reloaded.
    private async Task GenerateMappingsAsync(bool announce, IReadOnlyCollection<string>? only = null)
    {
        if (!HasCommunity || !TryLeaveAudioEdits()) return;
        SoundMappingReport? report = null;
        await ExecuteAsync(async () => { report = await Task.Run(() => SoundMappingGenerator.Generate(CommunityPath, false, only)).ConfigureAwait(true); }).ConfigureAwait(true);
        if (report is null) return;
        if (report.Created.Count > 0 && IsRecordedMode) await RecordedLibraryActionAsync("recorded-reload").ConfigureAwait(true);
        if (report.Created.Count > 0) _mappingNote = (T("C.Rec.Generated", report.Created.Count, report.TotalSounds), string.Join("; ", report.Created.Select(item => item.Creator)), "#38D985");
        else if (announce) _mappingNote = (T("C.Rec.NothingToGenerate"), string.Empty, "#9EB5C7");
        await RefreshPendingMappingsAsync().ConfigureAwait(true);
    }

    // The result of the last mapping run, shown once the session has been restored (reconnecting rewrites the status line).
    private (string Text, string Detail, string Color)? _mappingNote;
    private void ShowMappingNote()
    {
        if (_mappingNote is not { } note) return;
        _mappingNote = null;
        Status = note.Text; Detail = note.Detail; StatusColor = note.Color;
    }

    private async Task OpenUpdatesAsync()
    {
        await ShowOptionsAsync("MissionUpdate").ConfigureAwait(true);
        if (!_updatesChecked)
        {
            _updatesChecked = true;
            await CheckAllUpdatesAsync().ConfigureAwait(true);
        }
    }
    private bool _updatesChecked;

    // Installing, updating or repairing files needs the session stopped: it is stopped here and started again afterwards.
    private async Task RunDisconnectedAsync(Func<Task> operation)
    {
        var wasRunning = IsRunning;
        if (wasRunning) await StopAudioAsync().ConfigureAwait(true);
        // ExecuteAsync reports stop failures instead of throwing; require confirmed stopped state.
        if (wasRunning && IsRunning) return;
        try { await operation().ConfigureAwait(true); }
        finally
        {
            if (wasRunning && !_disposed && !IsRunning && StartCommand.CanExecute(null)) await StartAudioAsync().ConfigureAwait(true);
        }
    }

    // ---- automatic connection ----
    public bool LaunchedFromMsfs { get; set; }
    public event Action? ExitRequested;
    private bool _autoConnectTried, _simulatorSeen, _autoConnecting;
    private DispatcherTimer? _latestTimer;
    private AndrewUpdateVersionInfo? _latestMission;
    private sealed record AndrewUpdateVersionInfo(int Major, int Minor);

    public bool AutoConnect
    {
        get => _settings.AutoConnect;
        set { if (value == _settings.AutoConnect) return; _settings.AutoConnect = value; _store.Save(_settings); OnPropertyChanged(nameof(AutoConnect)); }
    }
    public bool TrayIcon
    {
        get => _settings.TrayIcon;
        set { if (value == _settings.TrayIcon) return; _settings.TrayIcon = value; _store.Save(_settings); OnPropertyChanged(nameof(TrayIcon)); TrayIconChanged?.Invoke(value); }
    }
    public bool CloseToTray
    {
        get => _settings.CloseToTray;
        set { if (value == _settings.CloseToTray) return; _settings.CloseToTray = value; _store.Save(_settings); OnPropertyChanged(nameof(CloseToTray)); }
    }
    /// <summary>True when the X of the window must hide the program in the notification area.</summary>
    public bool HidesOnClose => _settings.TrayIcon && _settings.CloseToTray;
    public bool StartMinimized
    {
        get => _settings.StartMinimized;
        set { if (value == _settings.StartMinimized) return; _settings.StartMinimized = value; _store.Save(_settings); OnPropertyChanged(nameof(StartMinimized)); }
    }
    public bool ExitWithSim
    {
        get => _settings.ExitWithSim;
        set { if (value == _settings.ExitWithSim) return; _settings.ExitWithSim = value; _store.Save(_settings); OnPropertyChanged(nameof(ExitWithSim)); }
    }
    public event Action<bool>? TrayIconChanged;
    public bool ShouldStartHidden => LaunchedFromMsfs && _settings.StartMinimized && _settings.TrayIcon;

    private async Task TryAutoConnectAsync()
    {
        if (_autoConnectTried || !_settings.AutoConnect || _disposed) return;
        _autoConnectTried = true;
        try
        {
            _autoConnecting = true;
            var community = CommunityPath;
            var installed = await StartupPhase.RunAsync("startup/auto-connect-mission", () => Directory.Exists(community) && _engine.DetectAndrewPackage(community).Installed, _initializationCancellation.Token).ConfigureAwait(true);
            if (!_disposed && installed && StartCommand.CanExecute(null))
                await StartAudioAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { ShowError(exception, true); }
        finally { _autoConnecting = false; }
        await FeedLatestMissionAsync().ConfigureAwait(true);
    }

    // Called when the simulator link changes: the program started by the simulator closes with it when the option is on.
    private void OnSimulatorLinkChanged(bool connected)
    {
        if (connected) { _simulatorSeen = true; _soundExitPending = false; return; }
        if (_simulatorSeen && LaunchedFromMsfs && _settings.ExitWithSim) RequestSoundAwareExit();
    }

    // ---- the newest published mission build, told to the mission through the voice runtime ----
    private async Task FeedLatestMissionAsync()
    {
        if (_disposed) return;
        try
        {
            if (_publishedMission is null && HasCommunity)
            {
                var published = await _missionUpdates.CheckAsync(_initializationCancellation.Token).ConfigureAwait(true);
                if (_disposed) return;
                var parts = published.Version.DevVersion.Split('.');
                if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor))
                    _latestMission = new AndrewUpdateVersionInfo(major, minor);
            }
            await SendLatestMissionAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or IOException or TaskCanceledException or JsonException or InvalidOperationException) { }
    }

    private async Task SendLatestMissionAsync()
    {
        if (_publishedMission is { } published)
        {
            var parts = published.Version.DevVersion.Split('.');
            if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor))
                _latestMission = new AndrewUpdateVersionInfo(major, minor);
        }
        if (_latestMission is null || _runtime is not { IsStarted: true }) return;
        _ = await _runtime.RequestAsync("mission-latest", new { _latestMission.Major, _latestMission.Minor }).ConfigureAwait(true);
    }

    // ---- guided setup ----
    private int _setupStep = 1;
    private bool _setupActive;
    public ICommand GenerateMappingsCommand { get; private set; } = null!;
    public ICommand SetupNextCommand { get; private set; } = null!;
    public ICommand SetupBackCommand { get; private set; } = null!;
    public ICommand SetupInstallCommand { get; private set; } = null!;
    public ICommand SetupSkipCommand { get; private set; } = null!;
    public ICommand RunSetupCommand { get; private set; } = null!;
    // 1 language, 2 simulator, 3 folders, 4 mission and packages, 5 sound, 6 voice commands, 7 summary.
    // Step 4 (the mission packages) offered no choice and is gone: the installation of the missing addons starts after the configuration and the summary says so.
    private const int SetupSoundStep = 5, SetupLastStep = 7, SetupRemovedStep = 4;
    public ICommand SetupModeCommand { get; private set; } = null!;
    public ICommand SetupSoundModeCommand { get; private set; } = null!;

    // The wizard picks the voice source with one click: no stop/restart of a session, no discard question for drafts the wizard itself made.
    private void SetupSoundMode(string? mode)
    {
        if (mode is not ("Recorded" or "Synthetic")) return;
        AppHandlesMissionAudio = true;
        var wanted = mode == "Recorded" ? CompanionAudioMode.Recorded : CompanionAudioMode.Synthetic;
        if (_settings.AudioMode != wanted) { _settings.AudioMode = wanted; _store.Save(_settings); }
        OnPropertiesChanged(nameof(ManageVoicesSuffix), nameof(IsRecordedMode), nameof(IsSyntheticMode), nameof(CanAdjustRecordedVolume), nameof(AudioModeName), nameof(SelectedPackName), nameof(AudioAvailabilityHint), nameof(AudioEditsHint), nameof(HomeSoundStatus), nameof(MissionAudioNote), nameof(AudioSessionStatus), nameof(SyntheticActive), nameof(RecordedActive));
        OnPropertiesChanged(SetupViewProperties);
        RefreshCommands();
        _ = PrepareSetupSoundAsync();
    }
    public ICommand OpenStorageCommand { get; private set; } = null!;

    /// <summary>Without the H145 and its Action Pack the Companion has nothing to work with: the user may go on knowingly, or leave.</summary>
    private bool ConfirmWithoutH145()
    {
        if (!_inventoryReady || HasH145Requirements) return true;
        if (_dialogs.Confirm(T("C.Setup.H145.Title"), T("C.Setup.H145.Warning"), T("C.Setup.H145.Continue"), T("C.Setup.H145.Exit"))) return true;
        ExitRequested?.Invoke();
        return false;
    }
    public int SetupStep
    {
        get => _setupStep;
        private set
        {
            if (!SetProperty(ref _setupStep, value)) return;
            OnPropertiesChanged(nameof(IsSetupStep1), nameof(IsSetupStep2), nameof(IsSetupStep3), nameof(IsSetupStep4), nameof(IsSetupStep5), nameof(IsSetupStep6), nameof(IsSetupStep7), nameof(SetupStepTitle), nameof(SetupStepText), nameof(SetupProgressText), nameof(SetupIsLast));
            OnPropertiesChanged(SetupViewProperties);
            RefreshCommands();
            if (value == SetupSoundStep) _ = PrepareSetupSoundAsync();
            if (value is 6 or SetupLastStep) ScanSpeechModelsOnDisk();
            if (value == 2) EnsureWorkFolder();
            if (value == 6) RefreshStartupTargets();
            if (value == SetupLastStep) OnPropertiesChanged(nameof(SetupSummary), nameof(SetupFacts), nameof(SetupActions));
        }
    }
    public bool IsSetupStep1 => SetupStep == 1;
    public bool IsSetupStep2 => SetupStep == 2;
    public bool IsSetupStep3 => SetupStep == 3;
    public bool IsSetupStep4 => SetupStep == 4;
    public bool IsSetupStep5 => SetupStep == 5;
    public bool IsSetupStep6 => SetupStep == 6;
    public bool IsSetupStep7 => SetupStep == 7;
    public bool SetupIsLast => SetupStep == SetupLastStep;
    public string SetupStepTitle => T("C.Setup.Step" + SetupStep + ".Title");
    public string SetupStepText => T("C.Setup.Step" + SetupStep + ".Text");
    public string SetupProgressText => T("C.Setup.Progress", SetupStep > SetupRemovedStep ? SetupStep - 1 : SetupStep, SetupLastStep - 1);

    // Step 5: recorded voice packs can be installed whoever plays the audio (the mission switches between the installed ones);
    // the pack to use is asked only when several are installed, defaulting to English texts and the Andrew pack.
    private static readonly string[] RecordedVoicePackIds = ["BUNDLE_VOICE_PACK", "DUSTIN_VOICE_PACK", "ITALIAN_VOICE_PACK"];
    private static readonly string[] SetupViewProperties = [nameof(SetupMissingVoicePacks), nameof(SetupShowRecordedPacks), nameof(SetupShowRecordedChoice), nameof(SetupSoundChoices), nameof(SetupSoundPick), nameof(SetupSoundPickId), nameof(SetupShowProposeVoices), nameof(SetupPackSummary), nameof(SetupPackTooltip), nameof(SetupShowPackNote), nameof(SetupShowSynthNote), nameof(SetupShowTextPackChoice), nameof(SetupWorkText), nameof(SetupWorkFolderMissing), nameof(SetupFacts), nameof(SetupActions), nameof(SetupShowMode), nameof(SetupShowPtt), nameof(SetupPttText), nameof(SetupShowInstall), nameof(SetupInstallLabel), nameof(SetupOneClick), nameof(SetupAdvanced), nameof(SetupModeHint)];
    public IEnumerable<PackageStatusViewModel> SetupMissingVoicePacks => InstalledPackages
        .Where(package => RecordedVoicePackIds.Contains(package.Result.Definition.Id) && package.Result.State is not (PackageState.Found or PackageState.Installed)).ToArray();
    public bool SetupShowRecordedPacks => IsSetupStep5 && AppHandlesMissionAudio && IsRecordedMode;
    public bool SetupShowRecordedChoice => SetupShowRecordedPacks;

    // The list offers the installed packs (the Basepack, the voice packs and the custom ones found in the Community folder); the Basepack is mandatory, so it is always there and is the default.
    // The packs that are not installed yet are only counted here: the download page offers them when the checkbox is ticked.
    private static readonly Dictionary<string, string> VoicePackNames = new() { ["BUNDLE_VOICE_PACK"] = "Bundle (Cicers)", ["DUSTIN_VOICE_PACK"] = "Dustin (Deutsch)", ["ITALIAN_VOICE_PACK"] = "Italian HEMS" };
    private const string BasePackId = "base", MissionPackageId = "ANDREW_MISSION_PACK";
    private readonly Dictionary<string, CompanionChoice> _setupPackChoices = new(StringComparer.Ordinal);
    private bool _setupBaseWanted, _setupProposeVoices;
    // Andrew is the Basepack, whatever the spelling the sound files give to the creator (Andrew, ANDREWWW...).
    public static string RecordedPackDisplayName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, "^andrew+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant) ? "Basepack" : name;
    // Ticking the box changes the summary only: notifying the list would rebuild the combo box and empty its selection.
    private static readonly string[] SetupProposeNotify = [nameof(SetupFacts), nameof(SetupActions), nameof(SetupInstallLabel)];
    public bool SetupProposeVoices { get => _setupProposeVoices; set { if (SetProperty(ref _setupProposeVoices, value)) OnPropertiesChanged(SetupProposeNotify); } }
    /// <summary>True when the app plays the mission audio from recorded packs, on any step: the summary and the install request ask it after step 5.</summary>
    private bool SetupRecordedAudio => AppHandlesMissionAudio && IsRecordedMode;
    public bool SetupShowProposeVoices => SetupShowRecordedPacks && SetupMissingVoicePacks.Any();
    private CompanionChoice SetupChoice(string id, string name)
    {
        if (!_setupPackChoices.TryGetValue(id + name, out var choice)) _setupPackChoices[id + name] = choice = new CompanionChoice(id, name);
        return choice;
    }
    private readonly ObservableCollection<CompanionChoice> _setupSoundChoices = [];
    private bool _syncingSoundChoices;
    // One collection for the whole session of the wizard, changed in place: replacing the list under the combo box made it drop its selection and not take it again.
    public IReadOnlyList<CompanionChoice> SetupSoundChoices
    {
        get
        {
            var list = BuildSetupSoundChoices();
            // Changing the collection makes the view read the other setup properties, which read this one again: the guard stops that.
            if (!_syncingSoundChoices && !list.SequenceEqual(_setupSoundChoices))
            {
                _syncingSoundChoices = true;
                try
                {
                    _setupSoundChoices.Clear();
                    foreach (var choice in list) _setupSoundChoices.Add(choice);
                }
                finally { _syncingSoundChoices = false; }
            }
            return _setupSoundChoices;
        }
    }
    private List<CompanionChoice> BuildSetupSoundChoices()
    {
        {
            var list = RecordedPacks.ToList();
            // The base pack comes with the mission: when it is not installed yet it is still the first choice.
            if (!list.Any(pack => pack.Name == "Basepack")) list.Insert(0, SetupChoice(BasePackId, "Basepack"));
            return list;
        }
    }
    // What a pick changes besides the pick itself: the summary and the checkbox (never the list or the pick, which would re-enter the combo box).
    private static readonly string[] SetupActions_Notify = [nameof(SetupFacts), nameof(SetupActions), nameof(SetupShowProposeVoices), nameof(SetupModeHint)];
    public CompanionChoice? SetupSoundPick
    {
        get
        {
            var choices = SetupSoundChoices;
            // The Basepack stands in for the placeholder until the real one is in the list: then the real one is the pick.
            if (_setupBaseWanted) return choices.FirstOrDefault(choice => choice.Id == BasePackId) ?? choices.FirstOrDefault(choice => choice.Name == "Basepack") ?? (choices.Count > 0 ? choices[0] : null);
            // The pack is matched by its id: the list is read again from the runtime, so the instance held by RecordedPack may no longer be in it, and the combo box would show nothing.
            var current = RecordedPack;
            return choices.FirstOrDefault(choice => current is not null && choice.Id == current.Id) ?? (choices.Count > 0 ? choices[0] : null);
        }
        set
        {
            if (value is null) return;
            _setupBaseWanted = value.Id == BasePackId;
            if (!_setupBaseWanted) RecordedPack = value;
            OnPropertiesChanged(SetupActions_Notify);
        }
    }
    /// <summary>The combo box binds the pack by id: it is applied again when the list arrives after the first binding.</summary>
    public string? SetupSoundPickId { get => SetupSoundPick?.Id; set { if (SetupSoundChoices.FirstOrDefault(choice => choice.Id == value) is { } choice) SetupSoundPick = choice; } }
    /// <summary>What the download page lists besides the required addons: the optional mission addons not installed and, when the box is ticked, the audio packs not installed. The user chooses there.</summary>
    private string[] SetupExtraPackageIds() => (SetupProposeVoices && SetupRecordedAudio ?SetupMissingVoicePacks.Select(package => package.Result.Definition.Id) : [])
        .Concat(SetupOptionalPackages.Select(package => package.Result.Definition.Id)).Distinct().ToArray();

    private IEnumerable<PackageStatusViewModel> SetupOptionalPackages => InstalledPackages.Where(package => PackageScopes.IsOptionalMissing(package.Result));
    public IReadOnlyCollection<string> RequestedExtraPackages { get; private set; } = [];
    /// <summary>Step 5 shows only the counts: how many packs exist (the Basepack, the official voice packs, the ones found) and how many are installed; the list is the tooltip.</summary>
    private (string[] Installed, string[] Missing) SetupPackNames()
    {
        var installed = RecordedPacks.Select(pack => pack.Name).ToList();
        var missing = SetupMissingVoicePacks.Select(package => VoicePackNames.GetValueOrDefault(package.Result.Definition.Id, package.Name)).ToList();
        if (!installed.Contains("Basepack")) missing.Insert(0, "Basepack");
        return (installed.ToArray(), missing.ToArray());
    }
    public string SetupPackSummary { get { var (installed, missing) = SetupPackNames(); return T("C.Setup.PackCounts", installed.Length + missing.Length, installed.Length); } }
    public string SetupPackTooltip { get { var (installed, missing) = SetupPackNames(); return string.Join(Environment.NewLine, installed.Select(name => "✓ " + name).Concat(missing.Select(name => "– " + name + " (" + T("C.Setup.NotInstalled") + ")"))); } }
    /// <summary>Only a clean installation needs a word here: no pack at all, so the mandatory Basepack comes with the mission.</summary>
    public bool SetupShowPackNote => SetupShowRecordedPacks && RecordedPacks.Count == 0;
    public bool SetupShowSynthNote => IsSetupStep5 && AppHandlesMissionAudio && IsSyntheticMode;
    public bool SetupShowTextPackChoice => SetupShowSynthNote && TextPacks.Count > 1;
    /// <summary>The work folder of the mission is found by the program; it is asked for only when it was not found.</summary>
    public bool SetupWorkFolderMissing => string.IsNullOrWhiteSpace(WorkPath);
    public string SetupWorkText => string.IsNullOrWhiteSpace(WorkPath) ? T("C.Setup.Folder.WorkNone") : WorkPath;
    public bool SetupShowPtt => IsSetupStep6;
    public string SetupPttText => T("C.Setup.Ptt", PttDisplay);

    // One click installs the recommended voices and settings; advanced leaves the voices to the audio customization page.
    private bool _setupAdvanced;
    public bool SetupAdvanced { get => _setupAdvanced; set { if (SetProperty(ref _setupAdvanced, value)) OnPropertiesChanged(SetupViewProperties); } }
    public bool SetupOneClick => !SetupAdvanced;
    public bool SetupShowMode => SetupShowSynthNote;
    public string SetupModeHint => T(SetupAdvanced ? "C.Setup.Mode.AdvancedHint" : "C.Setup.Mode.OneClickHint");
    private bool SetupInstallsRecommended => AppHandlesMissionAudio && IsSyntheticMode && !SetupAdvanced;
    /// <summary>The final step carries the install button; it names the recommended setup only when that is what runs.</summary>
    public bool SetupShowInstall => SetupIsLast;
    public string SetupInstallLabel => T(SetupActions.Any(line => line != T("C.Setup.Act.None") && !line.StartsWith(T("C.Setup.Act.Voices"), StringComparison.Ordinal)) ? "C.Setup.ToDownloads" : "C.Setup.Finish");

    // Step 7: what is set (white) and what the wizard is going to do (yellow, last).
    public IEnumerable<string> SetupFacts =>
    [
        T("C.Setup.Sum.Language", Language?.NativeName ?? string.Empty),
        T("C.Setup.Sum.MissionLanguage", MissionCopySummary),
        T("C.Setup.Sum.Simulator", SimulatorName, CommunityPath),
        T("C.Setup.Sum.Audio", StoragePath),
        T("C.Setup.Sum.Sound", HomeSoundStatus),
        T("C.Setup.Sum.Start", SetupYesNo(AutoConnect), StartupStatus, SetupYesNo(ExitWithSim)),
        T("C.Setup.Sum.Ptt", HomeSpeechStatus),
        T("C.Setup.Sum.Engine", SetupEngineText)
    ];
    public IEnumerable<string> SetupActions
    {
        get
        {
            // What will certainly happen, then what the next screen will offer: nothing is installed without the user choosing on that screen.
            var any = false;
            if (!_missionPrimaryInstalled) { any = true; yield return T("C.Setup.Act.BasepackMissing"); }
            else if (HasMissionUpdate) { any = true; yield return T("C.Setup.Act.BasepackOld"); }
            var required = InstalledPackages.Where(package => PackageScopes.NeedsSetupInstall(package.Result) && package.Result.Definition.Id != MissionPackageId).Select(package => package.Name).ToArray();
            if (required.Length > 0) { any = true; yield return T("C.Setup.Act.RequiredMissing", string.Join(", ", required)); }
            if (SetupOptionalPackages.Any()) { any = true; yield return T("C.Setup.Act.OptionalShown"); }
            if (SetupProposeVoices && SetupRecordedAudio && SetupMissingVoicePacks.Any()) { any = true; yield return T("C.Setup.Act.VoicesShown"); }
            if (SetupEngineNeedsInstall) { any = true; yield return T("C.Setup.Act.Engine", SetupEngineText); }
            if (!any) yield return T("C.Setup.Act.None");
            if (SetupInstallsRecommended) yield return T("C.Setup.Act.Voices");
            else if (SetupAdvanced && AppHandlesMissionAudio && IsSyntheticMode) yield return T("C.Setup.Act.Advanced");
        }
    }
    public string SetupSummary => string.Join(Environment.NewLine, SetupFacts.Concat(SetupActions));
    private string SetupYesNo(bool value) => T(value ? "C.Setup.Yes" : "C.Setup.No");

    // Opening the sound step loads the packs (the runtime may not be running yet) and settles the defaults: English texts, the Andrew pack.
    private async Task PrepareSetupSoundAsync()
    {
        if (HasCommunity && _inventoryReady && _runtime is not { IsStarted: true }) await ExecuteAsync(EnsureRuntimeAsync).ConfigureAwait(true);
        if (SetupStep != SetupSoundStep) return;
        if (RecordedPack is null && RecordedPacks.Count > 0)
            RecordedPack = RecordedPacks.FirstOrDefault(pack => pack.Name == "Basepack") ?? RecordedPacks[0];
        if (TextPack is null) TextPack = FindTextPack("EN") ?? TextPacks.FirstOrDefault();
        if (IsRecordedMode) await RefreshPendingMappingsAsync().ConfigureAwait(true);
        OnPropertiesChanged(SetupViewProperties);
    }
    public ICommand OpenVoicePackPageCommand { get; } = new RelayCommand<PackageStatusViewModel>(package =>
    {
        if (package is { DownloadUrl.Length: > 0 }) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = package.DownloadUrl, UseShellExecute = true });
    });

    public bool IsSetupActive => _setupActive;
    // Going back out of the download page is not the end of the setup: the wizard returns to its summary and the setup stays as it was.
    private bool _installerAbandoned, _setupWasCompleted;
    public void NoteInstallerOutcome(bool completed) => _installerAbandoned = !completed;
    public void NoteSetupNothingToInstall() { Status = T("C.Setup.NothingToInstall"); Detail = CommunityPath; }

    private async Task SetupInstallAsync()
    {
        if (HasPendingAudioEdits) await RunDisconnectedAsync(SaveAudioAsync).ConfigureAwait(true);
        _setupWasCompleted = _settings.SetupCompleted;
        _settings.SetupCompleted = true; _store.Save(_settings);
        _setupActive = true;
        _installerAbandoned = false;
        RequestedExtraPackages = SetupExtraPackageIds();
        try { await RunDisconnectedAsync(() => OpenInstallerAsync(InstallerMode.FullInstallation, PackageScope.Mission)).ConfigureAwait(true); }
        finally { RequestedExtraPackages = []; SetupWorkDone(); }
    }

    // ---- the voice recognizer of the wizard: Windows, Vosk or Whisper; the chosen one is installed by the wizard ----
    private ObservableCollection<CompanionChoice>? _setupEngines;
    public ObservableCollection<CompanionChoice> SetupEngines
    {
        get
        {
            if (_setupEngines is null)
            {
                _setupEngines = [];
                foreach (var id in new[] { "windows", "vosk", "whisper", "dtw" }) _setupEngines.Add(new CompanionChoice(id, SpeechEngineName(id), SpeechEngineDetail(id)));
            }
            return _setupEngines;
        }
    }
    public CompanionChoice? SetupEngine
    {
        get => SetupEngines.FirstOrDefault(choice => choice.Id == SpeechEngineKind);
        set
        {
            if (value is null || value.Id == SpeechEngineKind) return;
            _settings.SpeechEngine = value.Id; _store.Save(_settings);
            RestartSpeechForEngine();
            RebuildSpeechEngines();
            ScanSpeechModelsOnDisk();
            OnPropertiesChanged(SetupActions_Notify);
        }
    }
    private bool SetupEngineNeedsInstall => SpeechEngineKind is "vosk" or "whisper" && !SpeechModelInfo.Installed;
    /// <summary>What the summary says about the recognizer: its name, and the download it needs.</summary>
    public string SetupEngineText
    {
        get
        {
            var kind = SpeechEngineKind;
            if (kind is "windows" or "dtw") return SpeechEngineName(kind);
            var info = SpeechModelInfo;
            if (info.Installed) return T("C.Setup.EngineInstalled", SpeechEngineName(kind));
            return T("C.Setup.EngineDownload", SpeechEngineName(kind), Math.Max(1, (info.Size + 524288) / 1048576));
        }
    }

    private static readonly (string Id, string Name, long Size, string Relative)[] SpeechModelCatalog =
    [
        ("whisper-tiny", "Whisper tiny", 32152673, "whisper\\ggml-tiny-q5_1.bin"), ("whisper-base", "Whisper base", 59707625, "whisper\\ggml-base-q5_1.bin"),
        ("vosk-en", "vosk-model-small-en-us-0.15", 41205931, "vosk\\vosk-model-small-en-us-0.15"), ("vosk-it", "vosk-model-small-it-0.22", 49665141, "vosk\\vosk-model-small-it-0.22"),
        ("vosk-de", "vosk-model-small-de-0.15", 46499967, "vosk\\vosk-model-small-de-0.15"), ("vosk-fr", "vosk-model-small-fr-0.22", 42233323, "vosk\\vosk-model-small-fr-0.22"),
        ("vosk-es", "vosk-model-small-es-0.42", 39817833, "vosk\\vosk-model-small-es-0.42")
    ];
    /// <summary>What is installed, read from the folder of the models (the wizard does not need the runtime for it; the runtime confirms it when it answers).</summary>
    private void ScanSpeechModelsOnDisk()
    {
        try
        {
            var root = Path.Combine(StoragePath, "speech-models");
            foreach (var (id, name, size, relative) in SpeechModelCatalog)
            {
                var path = Path.Combine(root, relative);
                var installed = id.StartsWith("whisper", StringComparison.Ordinal) ? File.Exists(path) && new FileInfo(path).Length == size : Directory.Exists(Path.Combine(path, "am"));
                _speechModels[id] = (installed, size, name);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        SpeechEngineChanged();
    }

    /// <summary>The wizard's own step for the recognizer: the chosen one is downloaded, nothing for Windows. A failure leaves Windows working.</summary>
    private async Task SetupInstallSpeechEngineAsync()
    {
        SetupWork(6, "C.Setup.Work.Engine");
        // Only when the user turned the voice commands on; with the engine left to the program, Vosk replaces a Windows without the language.
        if (!_settings.SpeechEnabled) return;
        if (!_speechCapsKnown) await LoadMicrophonesAsync().ConfigureAwait(true);
        ScanSpeechModelsOnDisk();
        if (!SetupEngineNeedsInstall) return;
        try
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            ApplySpeechModels(await _runtime!.RequestAsync("speech-model-install", new { Id = SpeechModelId }).ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or InvalidDataException)
        {
            Status = T("C.Setup.EngineFailed", SpeechEngineName(SpeechEngineKind), exception.Message); StatusColor = "#F01B3B";
        }
    }

    // What the final step is doing, shown as a bar with the name of the step (the work can take a while).
    private const int SetupWorkSteps = 7;
    private int _setupWorkStep; private string _setupWorkName = string.Empty;
    public bool IsSetupBusy => _setupWorkStep > 0;
    public double SetupBusyPercent => _setupWorkStep * 100.0 / SetupWorkSteps;
    public string SetupBusyText => _setupWorkStep == 0 ? string.Empty : T("C.Setup.Work", _setupWorkStep, SetupWorkSteps, _setupWorkName);
    internal void SetupWork(int step, string key)
    {
        if (!_setupActive) return;
        _setupWorkStep = step; _setupWorkName = T(key);
        OnPropertiesChanged(nameof(IsSetupBusy), nameof(SetupBusyPercent), nameof(SetupBusyText));
    }
    internal void SetupWorkDone()
    {
        _setupWorkStep = 0; _setupWorkName = string.Empty;
        OnPropertiesChanged(nameof(IsSetupBusy), nameof(SetupBusyPercent), nameof(SetupBusyText));
    }

    private void SetupSkip()
    {
        // Issue 154 C09: a skipped wizard changes nothing: the defaults the sound step settled (pack, texts) are dropped, never applied or saved.
        if (HasPendingAudioEdits) DiscardAudioEdits("");
        _settings.SetupCompleted = true; _store.Save(_settings);
        Section = HasCommunity ? "Home" : "Community";
        _ = ReapplyMissionTextAsync();
        // Issue 154 C09 (checked in the simulator session of 2026-11-19): skipping must not connect to the simulator behind the user's back; the next start connects as the option says.
    }

    // ---- advanced voice options (they live beside the list of voices) ----
    public static readonly string[] CrewNameRoles = ["PLT", "CPL", "PAX3", "PAX1", "PAX2", "TECHM", "TECHF"];
    public ObservableCollection<CompanionChoice> OverlapChoices { get; } = [];
    private string _namesMode = "functions";
    private int _overlapMode = 1, _attenInside = 9, _attenOutside = 12;
    private bool _readyAnnounce = true, _sharedAutoSync = true, _sharedDbPatch;
    public string NamesMode { get => _namesMode; set { if (SetProperty(ref _namesMode, value)) OnPropertiesChanged(nameof(RandomNames), nameof(CanTypeNames)); } }
    public bool CanTypeNames => !RandomNames;
    public bool RandomNames { get => NamesMode == "random"; set => NamesMode = value ? "random" : "functions"; }
    public bool CoherentVariety { get => Variety == "coherent"; set { Variety = value ? "coherent" : "random"; OnPropertyChanged(nameof(CoherentVariety)); } }
    public int OverlapMode { get => _overlapMode; set { if (SetProperty(ref _overlapMode, Math.Clamp(value, 0, 2))) OnPropertyChanged(nameof(OverlapChoice)); } }
    public CompanionChoice? OverlapChoice
    {
        get => OverlapChoices.FirstOrDefault(choice => choice.Id == OverlapMode.ToString(CultureInfo.InvariantCulture));
        set { if (value is not null && int.TryParse(value.Id, out var mode)) OverlapMode = mode; }
    }
    public int AttenCamInside { get => _attenInside; set => SetProperty(ref _attenInside, Math.Clamp(value, 0, 40)); }
    public int AttenCamOutside { get => _attenOutside; set => SetProperty(ref _attenOutside, Math.Clamp(value, 0, 40)); }
    public bool ReadyAnnounce { get => _readyAnnounce; set => SetProperty(ref _readyAnnounce, value); }
    public bool SharedAutoSync { get => _sharedAutoSync; set => SetProperty(ref _sharedAutoSync, value); }
    public bool SharedDbPatch { get => _sharedDbPatch; set => SetProperty(ref _sharedDbPatch, value); }

    private void LoadAdvancedSettings(JsonElement settings)
    {
        string Str(string name, string fallback) => settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
        int Int(string name, int fallback) => settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
        bool Flag(string name, bool fallback) => settings.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
        NamesMode = Str("Names", "functions");
        OverlapMode = Int("OverlapMode", -1) is var mode and >= 0 and <= 2 ? mode : Flag("OverlapLanes", true) ? 1 : 0;
        AttenCamInside = Int("AttenCamInside", 9); AttenCamOutside = Int("AttenCamOutside", 12);
        ReadyAnnounce = Flag("ReadyAnnounce", true); SharedAutoSync = Flag("SharedAutoSync", true); SharedDbPatch = Flag("SharedDbPatch", false);
        OnPropertiesChanged(nameof(CoherentVariety), nameof(RandomNames));
    }

    private void ReadCrewName(ActorVoiceViewModel row)
    {
        row.CrewName = string.Empty;
        if (!row.CanName || !_snapshot.TryGetProperty("Settings", out var settings) || !settings.TryGetProperty("CrewNames", out var names) || names.ValueKind != JsonValueKind.Object) return;
        if (names.TryGetProperty(CrewNameRoles[row.Actor - 1], out var typed) && typed.ValueKind == JsonValueKind.String) row.CrewName = typed.GetString() ?? string.Empty;
    }

    // ---- voice pack updates ----
    public ObservableCollection<PackUpdateRow> PackUpdates { get; } = [];
    public ICommand CheckPackUpdatesCommand { get; private set; } = null!;
    public ICommand InstallPackUpdatesCommand { get; private set; } = null!;
    private readonly Dictionary<string, int> _installedPackVersions = new(StringComparer.OrdinalIgnoreCase);
    public string PackUpdatesSummary => PackUpdates.Any(row => row.CheckFailed) ? T("C.Upd.CheckFailed") : PackUpdates.Any(row => row.HasUpdate) ? T("C.Packs.Available") : PackUpdates.All(row => row.Published == 0) ? T("C.Packs.NotChecked") : T("C.Packs.Current");

    private void UpdatePackStatus(PackUpdateRow row)
    {
        row.Status = row.CheckFailed ? T("C.Upd.StateUnknown") : row.Published == 0 ? T("C.Packs.NoneYet", row.Name, row.Installed)
            : row.HasUpdate ? T("C.Packs.Newer", row.Name, row.Installed, row.Published) : T("C.Packs.UpToDate", row.Name, row.Installed);
    }

    private async Task CheckPackUpdatesAsync()
    {
        await ExecuteAsync(async () =>
        {
            using var service = new PackUpdateService();
            EnsureInstalledPackChannels();
            foreach (var row in PackUpdates)
            {
                row.Installed = _installedPackVersions.GetValueOrDefault(row.Name);
                MarkWantedPack(row);
                // Every pack of the channel is checked: one that is published but not installed yet is offered for installation.
                await CheckPackRowAsync(row, service.CheckAsync).ConfigureAwait(true);
                UpdatePackStatus(row);
            }
            OnPropertyChanged(nameof(PackUpdatesSummary)); NotifyHome(); RefreshCommands();
            Status = PackUpdatesSummary;
        }).ConfigureAwait(true);
    }

    internal static async Task CheckPackRowAsync(PackUpdateRow row, Func<string, CancellationToken, Task<PackUpdateInfo?>> check)
    {
        row.Info = null;
        row.Published = 0;
        row.CheckFailed = false;
        try
        {
            row.Info = await check(row.Name, CancellationToken.None).ConfigureAwait(true);
            row.Published = row.Info?.Version ?? 0;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or
            TaskCanceledException or JsonException or System.Xml.XmlException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            row.CheckFailed = true;
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] check failed; source={"voice pack " + row.Name}; type={exception.GetType().Name}; message={exception.Message}"));
        }
    }

    private PackUpdateRow[] WithEnglishPrerequisites(PackUpdateRow[] rows, out string skipped)
    {
        ReadInstalledPacksFromDisk();
        foreach (var row in PackUpdates) row.Installed = _installedPackVersions.GetValueOrDefault(row.Name);
        PackPlanItem Item(PackUpdateRow row) => new(row.Name, row.Info?.BaseVersion ?? 0, row.Published, row.Info is not null && !row.CheckFailed);
        var english = PackUpdates.FirstOrDefault(row => row.Name.Equals("EN", StringComparison.OrdinalIgnoreCase));
        var installed = _installedPackVersions.GetValueOrDefault("EN");
        var plan = PackUpdatePlan.WithEnglish([.. rows.Where(row => row.HasUpdate).Select(Item)], english is null ? null : Item(english), installed);
        skipped = plan.Skipped.Count == 0 ? string.Empty : T("C.Packs.NeedsEnglish", string.Join(", ", plan.Skipped), installed);
        if (skipped.Length > 0) { Status = skipped; StatusColor = "#E2BD7D"; }
        return [.. plan.Install.Select(name => PackUpdates.First(row => row.Name == name))];
    }

    private string PackUpdateLine(PackUpdateRow row) => T("C.Upd.Pack", row.Name) + ": v" + row.Installed + " → v" + row.Published;

    private async Task InstallPackUpdatesAsync()
    {
        var rows = WithEnglishPrerequisites(PackUpdates.Where(row => row.HasUpdate && row.Info is not null).ToArray(), out var skipped);
        if (rows.Length == 0) return;
        var lines = rows.Select(PackUpdateLine).ToList();
        if (skipped.Length > 0) lines.Add(skipped);
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Packs.Confirm", string.Join(Environment.NewLine, lines)))) return;
        await InstallPacksAsync(rows).ConfigureAwait(true);
    }

    /// <summary>Imports the listed pack builds into the voice runtime; the caller has already asked the user.</summary>
    private async Task InstallPacksAsync(PackUpdateRow[] rows)
    {
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            await ImportPackUpdatesAsync(rows, file => _runtime!.RequestAsync("import-pack", new { Path = file, Replace = true })).ConfigureAwait(true);
            foreach (var row in PackUpdates) { row.Installed = _installedPackVersions.GetValueOrDefault(row.Name); UpdatePackStatus(row); }
            OnPropertyChanged(nameof(PackUpdatesSummary)); NotifyHome(); RefreshCommands();
            Status = PackUpdatesSummary;
        }).ConfigureAwait(true);
    }

    internal async Task ImportPackUpdatesAsync(PackUpdateRow[] rows, Func<string, Task<JsonElement>> import)
    {
        foreach (var row in rows)
        {
            if (_installedPackVersions.GetValueOrDefault(row.Name) >= row.Info!.Version) continue;
            var installedEnglish = _installedPackVersions.GetValueOrDefault("EN");
            if (row.Name != "EN" && row.Info!.BaseVersion > installedEnglish)
                throw new InvalidOperationException(T("C.Packs.NeedsEnglish", row.Name + " (EN " + row.Info.BaseVersion + ")", installedEnglish));
            var file = Path.Combine(GetDataDirectory("Temp"), "HPGPack-" + Guid.NewGuid().ToString("N") + "-" + row.Name + ".xml");
            try
            {
                await File.WriteAllBytesAsync(file, row.Info!.Content).ConfigureAwait(true);
                ApplySnapshot(await import(file).ConfigureAwait(true), true);
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }
    }

    // ---- random voices window ----
    public ICommand EditPoolCommand { get; private set; } = null!;
    /// <summary>Shows the editor and returns true when the user accepted it (connected by the application shell).</summary>
    public event Func<RandomVoicesViewModel, bool>? PoolEditorRequested;

    private Task EditPoolAsync(ActorVoiceViewModel? actor)
    {
        if (actor is null || PoolEditorRequested is null) return Task.CompletedTask;
        var family = VoiceLanguage.ToLowerInvariant();
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var other in Actors.Where(candidate => !(candidate.CanRandom && candidate.Random) && candidate.Voice is { Id.Length: > 0 }))
            used[other.Voice!.Id] = used.TryGetValue(other.Voice.Id, out var current) ? current + ", " + other.Name : other.Name;
        var voices = Voices.Where(voice => voice.Id.Length > 0 && voice.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
            .Select(voice => new PoolVoiceRow(voice.Id, voice.Name, voice.Detail, voice.Quality, used.GetValueOrDefault(voice.Id) is { } by ? T("C.Pool.UsedFor", by) : string.Empty));
        var editor = new RandomVoicesViewModel(T("C.Pool.Title", actor.Name), VoiceLanguage, voices, actor.Pool, _localization,
            id => _ = RuntimeActionAsync("test-voice", new { VoiceId = id, Language = VoiceLanguage, Name = actor.Name }));
        if (PoolEditorRequested.Invoke(editor)) { actor.Pool = editor.SelectedIds(); actor.Random = true; }
        return Task.CompletedTask;
    }
}
