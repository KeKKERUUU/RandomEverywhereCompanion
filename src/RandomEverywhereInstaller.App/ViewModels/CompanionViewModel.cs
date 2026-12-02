using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Core.Updates;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Localization;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed class LocalizedText(ILocalizationService service) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string this[string key] => service.GetText(key);
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
}
// WPF indexes selected items by hash. Mutable records include event subscriptions in
// equality/hash generation; binding and recycling must never change item identity.
public sealed class CompanionChoice(string Id, string Name, string Detail = "", string Family = "", string Quality = "", bool Installed = false) : INotifyPropertyChanged
{
    public string Id { get; } = Id;
    public string Family { get; } = Family;
    public string Quality { get; } = Quality;
    public bool Installed { get; private set; } = Installed;
    private bool _hasUpdate;
    public bool HasUpdate
    {
        get => _hasUpdate;
        internal set
        {
            if (_hasUpdate == value) return;
            _hasUpdate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasUpdate)));
        }
    }
    public string? PreviewKey { get; init; }
    public void MarkInstalled(bool installed = true)
    {
        Installed = installed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Installed)));
    }
    public string Name { get; private set; } = Name;
    public string Detail { get; private set; } = Detail;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void RefreshText(string name, string? detail = null)
    {
        Name = name;
        if (detail is not null) Detail = detail;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail)));
    }
    public override string ToString() => Name;
}
public sealed record CommunityChoice(SimulatorType Simulator, string Path)
{
    public string Name => Simulator == SimulatorType.Msfs2020 ? "Microsoft Flight Simulator 2020" : "Microsoft Flight Simulator 2024";
}
public sealed class ActorVoiceViewModel(int actor, string name) : ObservableObject
{
    private CompanionChoice? _voice;
    private double _speed = 1;
    private bool _random;
    private string _name = name;
    public int Actor { get; } = actor;
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public CompanionChoice? Voice { get => _voice; set => SetProperty(ref _voice, value); }
    public double Speed { get => _speed; set => SetProperty(ref _speed, Math.Clamp(value, 0.5, 3)); }
    public bool CanRandom => Actor is 8 or 9 or 12;
    public bool Random { get => _random; set => SetProperty(ref _random, CanRandom && value); }
    private string[] _pool = [];
    public string[] Pool { get => _pool; set => SetProperty(ref _pool, value); }
    private string? _previousPreview;
    private string _previewStatus = string.Empty;
    public string PreviewStatus { get => _previewStatus; internal set => SetProperty(ref _previewStatus, value); }

    internal CompanionChoice? ChoosePreviewVoice(IEnumerable<CompanionChoice> installed)
    {
        var choices = Random ? installed.Where(v => v.Id.Length > 0 && Pool.Contains(v.Id, StringComparer.Ordinal)).ToArray() : [];
        if (choices.Length > 1) choices = choices.Where(v => v.Id != _previousPreview).ToArray();
        var choice = choices.Length == 0 ? Voice : choices[System.Random.Shared.Next(choices.Length)];
        _previousPreview = choice?.Id;
        return choice;
    }

    private string _crewName = string.Empty;
    /// <summary>The name the crew member answers to in the texts (actors 1 to 7), used when the crew names are not random.</summary>
    public bool CanName => Actor is >= 1 and <= 7;
    public string CrewName { get => _crewName; set => SetProperty(ref _crewName, value ?? string.Empty); }
}

public sealed class RecordedSoundViewModel(int id, string variable, int variants, bool enabled, string detail,
    string channel = "", string declaredFiles = "", string problems = "") : ObservableObject
{
    private bool _enabled = enabled;
    private string _detail = detail;
    public int Id { get; } = id;
    public string Variable { get; } = variable;
    public int Variants { get; } = variants;
    public bool Playable => Variants > 0;
    public string Detail => _detail;
    public string Summary => Detail.ReplaceLineEndings(" · ");
    public void RefreshText(ILocalizationService localization)
    {
        if (channel.Length == 0) return;
        _detail = localization.GetText("C.Recorded.Variants", Variants) + " · " +
            localization.GetText("C.Recorded.Channel." + channel) + Environment.NewLine + declaredFiles;
        if (problems.Length > 0) _detail += Environment.NewLine + problems;
        OnPropertiesChanged(nameof(Detail), nameof(Summary));
    }
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
}

/// <summary>Owns the companion session while reusing the existing installer engine.</summary>
public sealed partial class CompanionViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ILocalizationService _localization;
    private readonly InstallerEngine _engine;
    private readonly MainWindowViewModel _installer;
    private readonly CompanionSettingsStore _store;
    private readonly Func<IReadOnlyList<string>> _findWorkFolders;
    private readonly CompanionSettings _settings;
    private readonly WindowsFolderPickerService _folders = new();
    private readonly IUserDialogService _dialogs;
    private readonly DispatcherTimer _poll;
    private CompanionRuntimeClient? _runtime;
    private JsonElement _snapshot;
    private string _section = "Disclaimer";
    private string _status;
    private string _detail = string.Empty;
    private string _statusColor = "#9EB5C7";
    private bool _busy;
    private bool _running;
    private bool _simulatorConnected;
    private string _simulatorLinkDetail = string.Empty;
    private bool _polling;
    private bool _disposed;
    private bool _loading;
    private bool _recordedVolumePushInProgress;
    private bool _updatingRecordedSounds;
    private int _recordedVolume = 80;
    private int _syntheticVolume = 100;
    private bool _recordedMasterMuted;
    private string _recordedLastPlayed = string.Empty;
    private RecordedSoundViewModel? _recordedSound;
    private bool _entered;
    private bool _inventoryReady;
    private CommunityChoice? _detectedCommunity;
    private double _progress;
    private string _prerequisites = string.Empty;
    private string _missionVersion = string.Empty;
    private string _inventorySummary = string.Empty;
    private string _workPath = string.Empty;
    private CompanionChoice? _recordedPack;
    private CompanionChoice? _textPack;
    private CompanionChoice? _recordedDevice;
    private CompanionChoice? _headsetDevice;
    private CompanionChoice? _externalDevice;
    private CompanionChoice? _catalogVoice;
    private LanguageOptionViewModel? _language;
    private string _voiceLanguage = "EN";
    private string _engineVersion = string.Empty;
    private string _activeMissionId = string.Empty;
    private H145InstallationInfo? _helicopter;
    private CancellationTokenSource? _helicopterCancellation;

    public CompanionViewModel(ILocalizationService localization, InstallerEngine engine, MainWindowViewModel installer,
        CompanionSettingsStore? settingsStore = null, Func<IReadOnlyList<string>>? findWorkFolders = null,
        IUserDialogService? dialogs = null, RandomEverywhereInstaller.Core.Updates.IMissionUpdateService? missionUpdates = null,
        Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>>? soundIntegration = null, Func<bool>? soundSimulatorRunning = null,
        CompanionSettings? initialSettings = null)
    {
        _localization = localization; _engine = engine; _installer = installer;
        FilteredRecordedSounds = new ListCollectionView(RecordedSounds);
        FilteredRecordedSounds.Filter = item => item is RecordedSoundViewModel sound &&
            (sound.Variable.Contains(RecordedSearch.Trim(), StringComparison.OrdinalIgnoreCase) ||
             sound.Detail.Contains(RecordedSearch.Trim(), StringComparison.OrdinalIgnoreCase));
        ActorVoiceChoices = new ListCollectionView(Voices) { Filter = item => item is CompanionChoice voice && IsVoiceOfLanguage(voice) };
        FilteredCatalogVoices = new ListCollectionView(CatalogVoices);
        FilteredCatalogVoices.SortDescriptions.Add(new SortDescription(nameof(CompanionChoice.Name), ListSortDirection.Ascending));
        FilteredCatalogVoices.Filter = item => item is CompanionChoice voice &&
            (CatalogLanguage.Length == 0 || voice.Family.Equals(CatalogLanguage, StringComparison.OrdinalIgnoreCase)) &&
            (CatalogQuality.Length == 0 || voice.Quality.Equals(CatalogQuality, StringComparison.OrdinalIgnoreCase)) &&
            (!CatalogInstalledOnly || voice.Installed) &&
            (voice.Name.Contains(CatalogSearch.Trim(), StringComparison.OrdinalIgnoreCase) || voice.Detail.Contains(CatalogSearch.Trim(), StringComparison.OrdinalIgnoreCase));
        _dialogs = dialogs ?? new WindowsDialogService(localization);
        _store = settingsStore ?? CompanionSettingsStore.CreateDefault();
        _findWorkFolders = findWorkFolders ?? CompanionWorkFolderService.FindWorkFolders;
        _settings = initialSettings ?? _store.Load();
        _savedDiagnosticPath = _settings.SavedDiagnosticLogPath;
        InitializeLogAutoSave();
        _engine.DataStorageRoot = DataStoragePath;
        _section = _settings.WelcomeShown ? "Loading" : "Disclaimer";
        _workPath = _settings.WorkFolderPath;
        UpdateBackupFolder.Current = _settings.UpdateBackupFolder;
        FollowedReleaseRing.Current = RandomEverywhereInstaller.Core.Updates.ReleaseRings.Normalize(_settings.ReleaseRing);
        // Until the user picks a language with the flag, the program follows the display language of Windows.
        // A PC that already ran the program keeps the language it was using.
        if (_settings.WelcomeShown) _settings.CultureChosen = true;
        if (!_settings.CultureChosen && DetectWindowsCulture(_localization.SupportedCultures) is { } detected) _settings.Culture = detected;
        if (_localization.SupportedCultures.Contains(_settings.Culture)) _localization.SetCulture(_settings.Culture);
        L = new LocalizedText(localization);
        Languages = installer.Languages;
        _language = Languages.First(option => option.Culture == localization.CurrentCulture);
        _status = T("C.Status.Ready");
        NavigateCommand = new AsyncRelayCommandWithParameter<string>(NavigateAsync, _ => !IsBusy);
        CancelCommunityCommand = new RelayCommand(CancelCommunity, () => !IsBusy && CanCancelCommunity);
        ContinueCommand = new AsyncRelayCommand(EnterCompanionAsync, () => !IsBusy && !_verifyingAddons);
        UseDetectedCommunityCommand = new AsyncRelayCommand(UseDetectedCommunityAsync, () => !IsBusy && DetectedCommunity is not null);
        BrowseCommunityCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(BrowseCommunityAsync), () => !IsBusy);
        RefreshCommand = new AsyncRelayCommand(RefreshInventoryAsync, () => !IsBusy);
        StartCommand = new AsyncRelayCommand(StartAudioAsync, () => !IsBusy && !IsRunning && !HasPendingAudioEdits && (CanPreviewAudio || _runtime is null && HasCommunity && _inventoryReady));
        StopCommand = new AsyncRelayCommand(StopAudioAsync, () => !IsBusy && IsRunning);
        TestCommand = new AsyncRelayCommand(() => RuntimeActionAsync("test", new { Text = string.IsNullOrWhiteSpace(TestText) ? DefaultTestText : TestText }), () => !IsBusy && !HasPendingAudioEdits && CanPreviewAudio);
        CustomPreviewCommand = new AsyncRelayCommand(() => RuntimeActionAsync("test", new { Text = string.IsNullOrWhiteSpace(TestText) ? DefaultTestText : TestText }), () => CanPreviewSynthetic);
        PreviewActorCommand = new AsyncRelayCommandWithParameter<ActorVoiceViewModel>(actor => PreviewActorAsync(actor!), actor => !IsBusy && IsSyntheticMode && CanPreviewAudio && actor is not null && Actors.Contains(actor));
        PreviewRadioCommand = new AsyncRelayCommandWithParameter<string>(effect => RuntimeActionAsync("test", new { Text = "<actor1>" + effect + "Ready for the mission." }), effect => CanPreviewSynthetic && effect is "<radio>" or "<ics>" or "<ics:wind>" or "<radio:ext>" or "<radio:off>");
        ToggleRecordedMuteCommand = new RelayCommand(() => RecordedMasterMuted = !RecordedMasterMuted, () => CanAdjustRecordedVolume);
        RegisterRecordedCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(RegisterRecordedAsync), () => CanEditAudio && IsRecordedMode);
        ReloadRecordedCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => RecordedLibraryActionAsync("recorded-reload")), () => CanEditAudio && IsRecordedMode);
        ForgetRecordedCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(ForgetRecordedAsync), () => CanEditAudio && IsRecordedMode && RecordedPack is not null);
        PreviewRecordedSoundCommand = new AsyncRelayCommand(() => RuntimeActionAsync("recorded-preview", new { Id = RecordedSound!.Id }), () => !IsBusy && !HasPendingAudioEdits && IsRecordedMode && RecordedSound is { Playable: true });
        CopyRuntimeLogCommand = new AsyncRelayCommand(() => ExecuteAsync(() => { Clipboard.SetText(DiagnosticText); return Task.CompletedTask; }, waitsForAddons: false), () => !IsBusy && DiagnosticContent.Length > 0);
        SaveAudioCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(SaveAudioAsync), () => !IsBusy);
        ImportPackCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(ImportPackAsync), () => !IsBusy);
        CatalogCommand = new AsyncRelayCommand(LoadCatalogAsync, () => !IsBusy);
        InstallVoiceCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(InstallVoiceAsync), () => !IsBusy && VoicesToInstall().Count > 0);
        RemoveVoiceCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(RemoveVoiceAsync), () => CanEditAudio && IsSyntheticMode && CatalogVoice is { Installed: true } && FilteredCatalogVoices.Contains(CatalogVoice));
        LoadVariantsCommand = new AsyncRelayCommand(LoadVariantsAsync, () => CanEditAudio && IsSyntheticMode && !HasPendingAudioEdits && TextPack is not null);
        SaveVariantsCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(SaveVariantsAsync), () => CanEditAudio && IsSyntheticMode && !HasPendingAudioEdits && VariantMessage is not null && _variantPack == TextPack?.Id);
        InitializeCatalogPreview();
        RecommendedCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(ApplyRecommendedAsync), () => !IsBusy);
        SelectCrewProfileCommand = new AsyncRelayCommandWithParameter<string>(SelectCrewProfileAsync, _ => !IsBusy);
        ExportProfileCommand = new AsyncRelayCommand(ExportProfileAsync, () => !IsBusy);
        ImportProfileCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(ImportProfileAsync), () => !IsBusy);
        InstallCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => OpenInstallerAsync(InstallerMode.FullInstallation, PackageScope.Mission)), () => !IsBusy && Directory.Exists(CommunityPath));
        InstallVoicePacksCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => OpenInstallerAsync(InstallerMode.FullInstallation, PackageScope.Voices)), () => !IsBusy && Directory.Exists(CommunityPath));
        UpdateMissionCommand = new AsyncRelayCommand(() => ShowOptionsAsync("MissionUpdate"), () => !IsBusy && Directory.Exists(CommunityPath));
        MaintainCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(MaintainAsync), () => !IsBusy && Directory.Exists(CommunityPath));
        BrowseWorkCommand = new RelayCommand(BrowseWork, () => !IsBusy);
        BrowseStorageCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(BrowseStorageAsync), () => !IsBusy);
        PruneCacheCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(PruneCacheAsync), () => !IsBusy && !IsRunning);
        PurgeCacheCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(PurgeCacheAsync), () => !IsBusy && !IsRunning);
        InitializeAutostart();
        DefaultStorageCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => ExecuteAsync(() => ChangeStorageAsync(CompanionStoragePaths.DefaultRoot))), () => !IsBusy);
        ImportSimConnectCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(ImportSimConnectAsync), () => !IsBusy);
        OpenCommunityCommand = new RelayCommand(() => OpenFolder(CommunityPath), () => Directory.Exists(CommunityPath));
        OpenLogCommand = new AsyncRelayCommand(() => ExecuteAsync(() =>
        {
            SaveDiagnosticsTo(DiagnosticLogExport.ChooseDestination(T("C.Diagnostics.InstallerLogs")));
            return Task.CompletedTask;
        }, waitsForAddons: false), () => !IsBusy);
        CheckAppUpdateCommand = new AsyncRelayCommand(CheckAppUpdateAsync, () => !IsBusy);
        OpenOptionsCommand = new AsyncRelayCommand(() => ShowOptionsAsync("General"), () => !IsBusy);
        OpenAudioOptionsCommand = new AsyncRelayCommand(() => ShowOptionsAsync(IsRecordedMode ? "Audio" : "Voices"), () => !IsBusy);
        OpenMaintenanceCommand = new AsyncRelayCommand(() => ShowOptionsAsync("Tools"), () => !IsBusy);
        UpdateH145Command = new AsyncRelayCommand(() => RunDisconnectedAsync(UpdateH145Async), () => !IsBusy && _helicopter is { Installed: true });
        CancelH145Command = new RelayCommand(() => _helicopterCancellation?.Cancel(), () => _helicopterCancellation is not null);
        _poll = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) => await PollAsync(), Dispatcher.CurrentDispatcher);
        _localization.CultureChanged += CultureChanged;
        InitializeAudioDraftTracking();
        InitializeMissionUpdates(missionUpdates);
        InitializeWorldData();
        InitializeSpeech();
        InitializeHome();
        InitializeDataStorage();
        InitializeMissionTexts();
        InitializeRefreshHint();
        InitializeWorkFolders();
        InitializeCrewPresets();
        InitializeSoundIntegration(soundIntegration, soundSimulatorRunning);
        InitializeDiagnosticRecovery();
    }

    public event Func<InstallerMode, Task>? InstallerRequested;
    public event Action<string>? OptionsRequested;
    public LocalizedText L { get; }
    public ObservableCollection<LanguageOptionViewModel> Languages { get; }
    public ObservableCollection<CompanionChoice> RecordedPacks { get; } = [];
    public ObservableCollection<RecordedSoundViewModel> RecordedSounds { get; } = [];
    public ICollectionView FilteredRecordedSounds { get; }
    private string _recordedSearch = string.Empty;
    public string RecordedSearch
    {
        get => _recordedSearch;
        set { if (SetProperty(ref _recordedSearch, value ?? string.Empty)) FilteredRecordedSounds.Refresh(); }
    }
    public ObservableCollection<CompanionChoice> TextPacks { get; } = [];
    public ObservableCollection<CompanionChoice> Devices { get; } = [];
    public ObservableCollection<CompanionChoice> Voices { get; } = [];
    // Issue 109: the actor lists offer the automatic entry and the voices of the voice language only, so a voice of another language is never saved in the slot of this language.
    public ListCollectionView ActorVoiceChoices { get; }
    private bool IsVoiceOfLanguage(CompanionChoice voice) => voice.Id.Length == 0 || voice.Family.Length == 0 || voice.Family.Equals(VoiceLanguage, StringComparison.OrdinalIgnoreCase);
    public ObservableCollection<CompanionChoice> CatalogVoices { get; } = [];
    public ICollectionView FilteredCatalogVoices { get; }
    public ObservableCollection<string> CatalogLanguages { get; } = [string.Empty];
    public ObservableCollection<string> CatalogQualities { get; } = [string.Empty];
    private string _catalogLanguage = string.Empty, _catalogQuality = string.Empty, _catalogSearch = string.Empty;
    private bool _catalogInstalledOnly;
    public string CatalogLanguage { get => _catalogLanguage; set { if (SetProperty(ref _catalogLanguage, value ?? string.Empty)) RefreshCatalogFilter(); } }
    public string CatalogQuality { get => _catalogQuality; set { if (SetProperty(ref _catalogQuality, value ?? string.Empty)) RefreshCatalogFilter(); } }
    public string CatalogSearch { get => _catalogSearch; set { if (SetProperty(ref _catalogSearch, value ?? string.Empty)) RefreshCatalogFilter(); } }
    public bool CatalogInstalledOnly { get => _catalogInstalledOnly; set { if (SetProperty(ref _catalogInstalledOnly, value)) RefreshCatalogFilter(); } }
    private void RefreshCatalogFilter()
    {
        var selected = CatalogVoice;
        FilteredCatalogVoices.Refresh();
        CatalogVoice = selected is not null && FilteredCatalogVoices.Contains(selected) ? selected : null;
    }
    public ObservableCollection<ActorVoiceViewModel> Actors { get; } = [];
    public ObservableCollection<PackageStatusViewModel> InstalledPackages { get; } = [];
    // Voice packs are chosen and installed on the sound pages only: the object package lists never show them.
    private System.ComponentModel.ICollectionView? _objectPackages;
    public System.ComponentModel.ICollectionView ObjectPackages => _objectPackages ??= new System.Windows.Data.ListCollectionView(InstalledPackages)
    { Filter = item => item is PackageStatusViewModel { Result.Definition: { } definition } && PackageScopes.Includes(PackageScope.Mission, definition) };

    // The list of the mission page: mandatory and missing first, optional installed last (SortRank); the addons already in place stay out of sight until asked for.
    private System.Windows.Data.ListCollectionView? _missionAddonList;
    public System.ComponentModel.ICollectionView MissionAddonList => _missionAddonList ??= CreateMissionAddonList();

    private System.Windows.Data.ListCollectionView CreateMissionAddonList()
    {
        var view = new System.Windows.Data.ListCollectionView(InstalledPackages)
        { Filter = item => item is PackageStatusViewModel { Result.Definition: { } definition } package && PackageScopes.Includes(PackageScope.Mission, definition) && (_showInstalledAddons || !package.IsInPlace) };
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(PackageStatusViewModel.SortRank), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(PackageStatusViewModel.Name), System.ComponentModel.ListSortDirection.Ascending));
        return view;
    }

    private bool _showInstalledAddons;
    public bool ShowInstalledAddons
    {
        get => _showInstalledAddons;
        set { if (!SetProperty(ref _showInstalledAddons, value)) return; MissionAddonList.Refresh(); OnPropertyChanged(nameof(ShowAllAddonsOk)); }
    }
    /// <summary>One or more mandatory addons are not installed: the mission page and the Mission tile of the home page say so.</summary>
    public bool MandatoryAddonsMissing => _inventoryReady && HasCommunity &&
        InstalledPackages.Any(item => PackageScopes.NeedsSetupInstall(item.Result));
    /// <summary>How many mandatory addons are missing, as a number: the names are in the list of the Mission page.</summary>
    public string MandatoryAddonsText => T("C.Mission.MandatoryMissing", InstalledPackages
        .Count(item => PackageScopes.NeedsSetupInstall(item.Result)).ToString(System.Globalization.CultureInfo.CurrentCulture));
    /// <summary>Nothing to install or repair among the addons: the list is replaced by one reassuring line (unless the installed ones are shown).</summary>
    public bool ShowAllAddonsOk => _inventoryReady && HasCommunity && !_showInstalledAddons && InstalledPackages.Any(item => PackageScopes.Includes(PackageScope.Mission, item.Result.Definition)) &&
        InstalledPackages.Where(item => PackageScopes.Includes(PackageScope.Mission, item.Result.Definition)).All(item => item.IsInPlace);
    public ObservableCollection<CommunityChoice> DetectedCommunities { get; } = [];
    public CommunityChoice? DetectedCommunity { get => _detectedCommunity; set { if (SetProperty(ref _detectedCommunity, value)) RefreshCommands(); } }
    public bool HasCommunity => Directory.Exists(CommunityPath);
    public bool HasDetectedCommunities => DetectedCommunities.Count > 0;
    public bool IsRecordedMode => _settings.AudioMode == CompanionAudioMode.Recorded;
    public bool IsSyntheticMode => !IsRecordedMode;
    public bool CanEditAudio => !IsBusy;
    public bool CanAdjustRecordedVolume => !IsBusy && IsRecordedMode;
    public string SimulatorConnectionStatus => T(!IsRunning ? "C.Connection.Disconnected"
        : _simulatorConnected ? "C.Connection.Connected" : "C.Connection.Waiting");
    public string SimulatorConnectionColor => !IsRunning ? "#A8B6C0" : _simulatorConnected ? "#8ACBA6" : "#E2BD7D";
    // Session readiness is not playback telemetry; never claim that a clip is playing.
    public string AudioSessionStatus => T(HasPendingAudioEdits ? "C.AudioState.Pending"
        : !AppHandlesMissionAudio ? "C.AudioState.Msfs"
        : !IsRunning ? "C.AudioState.Stopped"
        : !_simulatorConnected ? "C.AudioState.Waiting"
        : IsAudioMuted ? "C.AudioState.Muted" : "C.AudioState.Enabled");
    public string AudioSessionColor => HasPendingAudioEdits || AppHandlesMissionAudio && IsRunning && (!_simulatorConnected || IsAudioMuted)
        ? "#E2BD7D" : AppHandlesMissionAudio && IsRunning ? "#8ACBA6" : "#A8B6C0";
    private bool IsAudioMuted => IsRecordedMode ? RecordedMasterMuted || RecordedVolume == 0 : SyntheticVolume == 0;
    private void RefreshAudioSession() => OnPropertiesChanged(nameof(AudioSessionStatus), nameof(AudioSessionColor));
    public string ConnectionActionHint => IsBusy ? T("C.Status.Working")
        : _runtime is null ? T("C.Connection.Hint")
        : CanPreviewAudio ? T("C.Connection.Hint")
        : string.IsNullOrWhiteSpace(AudioAvailabilityHint) ? T("C.Flow.NoPack") : AudioAvailabilityHint;
    public string SimulatorLinkDetail { get => _simulatorLinkDetail; private set => SetProperty(ref _simulatorLinkDetail, value); }
    public bool ShowProgress => IsBusy;
    public bool IsIndeterminate => IsBusy && Progress <= 0;
    public string SimulatorName => IsMsfs2020 ? "MSFS 2020" : "MSFS 2024";
    public string AudioModeName => T(IsRecordedMode ? "C.Flow.Recorded" : "C.Flow.Synthetic");
    public string SelectedPackName => (IsRecordedMode ? RecordedPack : TextPack)?.Name ?? T("C.Flow.NoPack");
    public bool CanPreviewAudio => IsRecordedMode ? RecordedPack is not null && RecordedSounds.Any(s => s.Playable) : TextPack is not null && Voices.Count > 1;
    public string AudioAvailabilityHint => IsBusy ? string.Empty : IsRecordedMode && RecordedPacks.Count == 0 ? T("C.Flow.NoRecordings")
        : IsSyntheticMode && Voices.Count <= 1 ? T("C.Flow.NoVoices")
        : IsSyntheticMode && !HasMatchingVoiceLanguage ? T("C.Voice.LanguageMismatch", VoiceLanguage) : string.Empty;
    public bool HasMatchingVoiceLanguage => Voices.Any(voice => !string.IsNullOrEmpty(voice.Id) &&
        voice.Family.Equals(VoiceLanguage, StringComparison.OrdinalIgnoreCase));
    public string AudioEditsHint => T(IsRecordedMode ? "C.Audio.RecordedEditHint" : "C.Audio.SyntheticEditHint");
    public string[] VoiceLanguages { get; } = ["EN", "DE", "FR", "IT"];
    public string[] RadioQualities { get; } = ["Clean", "Aviation", "Rough"];
    public string[] RadioBeeps { get; } = ["None", "Click", "Beep", "Double beep", "Chirp"];
    private const string DefaultTestText = "<actor1><speed:1.1><vol:70>This is a test.";
    /// <summary>Annotated line typed by the user for the synthetic preview (issue 96).</summary>
    public string TestText { get; set; } = DefaultTestText;
    public int RecordedVolume
    {
        get => _recordedVolume;
        set
        {
            if (!SetProperty(ref _recordedVolume, Math.Clamp(value, 0, 100))) return;
            RefreshAudioSession();
            if (!_loading && !_disposed) _ = PushRecordedVolumeAsync();
        }
    }
    public int SyntheticVolume { get => _syntheticVolume; set { if (SetProperty(ref _syntheticVolume, Math.Clamp(value, 0, 100))) RefreshAudioSession(); } }
    public bool RecordedMasterMuted
    {
        get => _recordedMasterMuted;
        private set
        {
            if (!SetProperty(ref _recordedMasterMuted, value)) return;
            OnPropertyChanged(nameof(RecordedMuteLabel));
            RefreshAudioSession();
            if (!_loading && !_disposed) _ = PushRecordedVolumeAsync();
        }
    }
    private readonly HashSet<string> _radioFxPacks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Opt-in, per recorded pack: play its crew and checklist clips with the synthetic radio effects (the WAV files are never rewritten).</summary>
    public bool RecordedRadioEffects
    {
        get => RecordedPack is not null && _radioFxPacks.Contains(RecordedPack.Id);
        set
        {
            if (RecordedPack is null || value == RecordedRadioEffects) return;
            if (value) _radioFxPacks.Add(RecordedPack.Id); else _radioFxPacks.Remove(RecordedPack.Id);
            OnPropertyChanged();
            if (!_loading && !_disposed && _runtime is { IsStarted: true } runtime) _ = runtime.RequestAsync("recorded-radio-effects", new { Packs = _radioFxPacks.ToArray() });
        }
    }
    public string RecordedMuteLabel => T(RecordedMasterMuted ? "C.Recorded.Unmute" : "C.Recorded.Mute");
    public string RecordedLastPlayed { get => _recordedLastPlayed; private set => SetProperty(ref _recordedLastPlayed, value); }
    public string RecordedDiagnostics { get; private set; } = string.Empty;
    public RecordedSoundViewModel? RecordedSound { get => _recordedSound; set { if (SetProperty(ref _recordedSound, value)) RefreshCommands(); } }
    private int _headsetLevel = 100, _externalLevel = 100, _notifyLevel = 100;
    public int HeadsetLevel { get => _headsetLevel; set => SetProperty(ref _headsetLevel, Math.Clamp(value, 0, 100)); }
    public int ExternalLevel { get => _externalLevel; set => SetProperty(ref _externalLevel, Math.Clamp(value, 0, 100)); }
    public int NotifyLevel { get => _notifyLevel; set => SetProperty(ref _notifyLevel, Math.Clamp(value, 0, 100)); }
    private int _dispatchAlertLevel = 100;
    public int DispatchAlertLevel { get => _dispatchAlertLevel; set => SetProperty(ref _dispatchAlertLevel, Math.Clamp(value, 0, 100)); }
    private bool _audioInhibit = true, _missionVolumes = true, _radioTail = true;
    private string _radioQuality = "Aviation", _radioBeep = "Beep", _variety = "random", _callSign = string.Empty;
    public bool AudioInhibit { get => _audioInhibit; set => SetProperty(ref _audioInhibit, value); }
    public bool MissionVolumes { get => _missionVolumes; set => SetProperty(ref _missionVolumes, value); }
    public string RadioQuality { get => _radioQuality; set => SetProperty(ref _radioQuality, value); }
    public string RadioBeep { get => _radioBeep; set => SetProperty(ref _radioBeep, value); }
    private int _radioNoise = 20, _beepLevel = 50;
    public int RadioNoise { get => _radioNoise; set => SetProperty(ref _radioNoise, Math.Clamp(value, 0, 100)); }
    public int BeepLevel { get => _beepLevel; set => SetProperty(ref _beepLevel, Math.Clamp(value, 0, 100)); }
    public bool RadioTail { get => _radioTail; set => SetProperty(ref _radioTail, value); }
    private bool _ambientOn = true; private int _ambientLevel = 25;
    public bool AmbientOn { get => _ambientOn; set => SetProperty(ref _ambientOn, value); }
    public int AmbientLevel { get => _ambientLevel; set => SetProperty(ref _ambientLevel, Math.Clamp(value, 0, 100)); }
    // Crew radio (the polycon) and external radio (dispatcher, hospital) have independent options; RadioNoise is the intercom hiss.
    private int _crewRadioNoise = 30, _extRadioNoise = 35, _extBeepLevel = 50;
    private string _extRadioQuality = "Aviation", _extRadioBeep = "Double beep";
    private bool _extRadioTail = true;
    public int CrewRadioNoise { get => _crewRadioNoise; set => SetProperty(ref _crewRadioNoise, Math.Clamp(value, 0, 100)); }
    public int ExtRadioNoise { get => _extRadioNoise; set => SetProperty(ref _extRadioNoise, Math.Clamp(value, 0, 100)); }
    public int ExtBeepLevel { get => _extBeepLevel; set => SetProperty(ref _extBeepLevel, Math.Clamp(value, 0, 100)); }
    public string ExtRadioQuality { get => _extRadioQuality; set => SetProperty(ref _extRadioQuality, value); }
    public string ExtRadioBeep { get => _extRadioBeep; set => SetProperty(ref _extRadioBeep, value); }
    public bool ExtRadioTail { get => _extRadioTail; set => SetProperty(ref _extRadioTail, value); }
    public string Variety { get => _variety; set => SetProperty(ref _variety, value); }
    public string RuntimeLog { get; private set; } = string.Empty;
    private string _diagnosticLevel = "all";
    public IReadOnlyList<CompanionChoice> DiagnosticLevels =>
        [new("all", T("C.Catalog.All")), new("warnings", T("C.Diagnostics.Warnings")), new("errors", T("C.Diagnostics.Errors"))];
    public string DiagnosticLevel
    {
        get => _diagnosticLevel;
        set
        {
            if (!SetProperty(ref _diagnosticLevel, value ?? "all")) return;
            OnPropertyChanged(nameof(DiagnosticText));
            ((AsyncRelayCommand)CopyRuntimeLogCommand).RaiseCanExecuteChanged();
        }
    }
    private string RawDiagnosticContent => string.Join(Environment.NewLine + Environment.NewLine,
        new[] { RecordedDiagnostics.Length > 0 ? "[WARN] " + RandomEverywhereInstaller.Diagnostics.BoundedLogBuffer.Sanitize(RecordedDiagnostics, 32768) : string.Empty, RuntimeLog }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public string DiagnosticContent => DiagnosticLogFilter.Apply(RawDiagnosticContent, DiagnosticLevel);
    public string DiagnosticText => DiagnosticContent.Length > 0
        ? $"{AppEdition.ProductName} {Version}{Environment.NewLine}{AudioModeName}{Environment.NewLine}{Environment.NewLine}{DiagnosticContent}"
        : T(RawDiagnosticContent.Length == 0 ? "C.Diagnostics.Empty" : "C.Diagnostics.NoMatches");
    public string Version { get; } = AppEdition.Version;
    public string DisplayVersion { get; } = AppEdition.DisplayVersion;
    public string UiVersion { get; } = AppEdition.UiVersion;
    public string Section
    {
        get => _section;
        private set
        {
            if (!SetProperty(ref _section, value)) return;
            OnPropertiesChanged(nameof(SectionTitle), nameof(PageTitle), nameof(IsMissionPage), nameof(IsSoundPage), nameof(IsSoundArea), nameof(HasMainPage), nameof(IsOptionsPage),
                nameof(IsHomePage), nameof(IsSetupPage), nameof(ShowSectionStrip));
            if (value == "Home") NotifyHome();
            if (value == "Mission") OnPropertyChanged(nameof(RefreshHelpVisible));
            if (value is "Mission" or "Audio") { _settings.MainPage = value; _store.Save(_settings); }
        }
    }
    public string SectionTitle => T("C.Nav." + Section);
    public bool HasEntered => _entered;
    public bool IsDisposed => _disposed;
    public bool IsMissionPage => Section == "Mission";
    public bool IsSoundPage => Section == "Audio";
    public bool IsSoundArea => IsSoundPage || IsOptionsPage && _optionsOrigin == "Audio";
    public bool IsOptionsPage => Section == "Options";
    public bool HasMainPage => Section is "Home" or "Mission" or "Audio" || IsOptionsPage && _optionsOrigin is "Home" or "Mission" or "Audio";
    private string _optionsOrigin = "Audio";
    private string _optionsPage = "General";
    private readonly Stack<string> _optionsHistory = new();
    private string? _communityOrigin;
    private SimulatorType? _pendingSimulator;
    public bool CanCancelCommunity => _communityOrigin is not null;
    public ICommand CancelCommunityCommand { get; }

    private void CancelCommunity()
    {
        if (_communityOrigin is null) return;
        var origin = _communityOrigin;
        _communityOrigin = null;
        _pendingSimulator = null;
        OnPropertiesChanged(nameof(CanCancelCommunity), nameof(IsMsfs2020), nameof(IsMsfs2024), nameof(SimulatorName));
        Section = origin;
        RefreshCommands();
    }
    private Task ShowOptionsAsync(string page) => ExecuteAsync(async () =>
    {
        if (page == "General") { RefreshStartupTargets(); RefreshWorkFolders(); }
        if (page is "Audio" or "Voices") await EnsureRuntimeAsync().ConfigureAwait(true);
        if (page == "Voices") await RefreshCrewPresetsAsync().ConfigureAwait(true);
        if (page is "Audio" && IsRecordedMode) await RefreshPendingMappingsAsync().ConfigureAwait(true);
        if (page == "Tools") { EnsureWorkFolder(); RefreshWorkFileViews(); }
        if (page == "MissionUpdate") RefreshUpdateRows();
        if (page == "Recovery") await RefreshRecoveredDiagnosticsAsync().ConfigureAwait(true);
        OpenOptionsPage(page);
        Status = T("C.Status.Ready");
    }, waitsForAddons: false);
    internal void OpenOptionsPage(string page)
    {
        if (!IsOptionsPage)
        {
            _optionsOrigin = Section;
            _optionsHistory.Clear();
        }
        else if (_optionsPage != page) _optionsHistory.Push(_optionsPage);
        _optionsPage = page;
        Section = "Options";
        OptionsRequested?.Invoke(page);
    }
    public void ReturnFromOptions()
    {
        if (IsBusy || !TryLeaveAudioEdits()) return;
        if (_optionsHistory.TryPop(out var page))
        {
            _optionsPage = page;
            OptionsRequested?.Invoke(page);
        }
        else Section = _optionsOrigin;
    }
    public string EngineVersion { get => _engineVersion; private set => SetProperty(ref _engineVersion, value); }
    public string ActiveMissionId { get => _activeMissionId; private set => SetProperty(ref _activeMissionId, value); }
    private bool _customCallSign;
    public bool CustomCallSign { get => _customCallSign; set => SetProperty(ref _customCallSign, value); }
    public string CallSign { get => _callSign; set => SetProperty(ref _callSign, value); }
    public string RecordedPackSummary => T("C.New.PacksFound", RecordedPacks.Count);
    public bool HasRecordedPacks => RecordedPacks.Count > 0;
    public string SyntheticPackSummary => T("C.New.PacksFound", TextPacks.Count);
    /// <summary>Where the installed mission script (everywhere_all.json) lives, inside its own package folder of Community.</summary>
    private string _missionFolderPath = string.Empty;
    public string MissionFolderPath { get => _missionFolderPath; private set { if (SetProperty(ref _missionFolderPath, value)) OnPropertyChanged(nameof(MissionFolderDisplay)); } }
    public string MissionFolderDisplay => MissionFolderPath.Length > 0 ? MissionFolderPath : T("C.Mission.Missing");
    private ICommand? _openMissionFolder;
    public ICommand OpenMissionFolderCommand => _openMissionFolder ??= new RelayCommand(() => OpenFolder(MissionFolderPath), () => Directory.Exists(MissionFolderPath));
    public string CommunitySummary => T(HasCommunity ? "C.New.FolderReady" : "C.Path.SelectCommunity");
    /// <summary>The Companion works only with the H145 and its Action Pack: both are looked for by their package folders (and the base version marker) in the Community folder.</summary>
    public bool HasH145Requirements => _helicopter is { Installed: true, ActionPackInstalled: true };
    public string H145RequirementText => _helicopter is null ? string.Empty
        : _helicopter.Installed ? T(_helicopter.ActionPackInstalled ? "C.Setup.H145.Ok" : "C.Setup.H145.NoActionPack", _helicopter.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?")
        : T("C.Setup.H145.Missing");
    public string H145ActionHint => _helicopter is { IsVersion500OrLater: true } ? T("C.New.H145LayoutOnly")
        : _helicopter is { Installed: true, ActionPackInstalled: false } ? T("C.New.H145BaseOnly") : T("C.New.H145Hint");
    public bool IsUpdatingH145 => _helicopterCancellation is not null;
    public string CommunityPath => _settings.CommunityPath;
    public string StoragePath => string.IsNullOrEmpty(_settings.AudioStoragePath) ? CompanionStoragePaths.DefaultRoot : _settings.AudioStoragePath;
    public string StorageWarning
    {
        get
        {
            try { CompanionStoragePaths.ValidateRoot(StoragePath, CommunityPath); return string.Empty; }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { return T("C.Storage.Unsafe") + Environment.NewLine + error.Message; }
        }
    }
    public string PreviousStoragePaths => string.Join(Environment.NewLine, _settings.PreviousAudioStoragePaths ?? []);
    public bool HasStorageWarning => StorageWarning.Length > 0;
    public bool HasPreviousStorage => PreviousStoragePaths.Length > 0;
    public string WorkPath { get => _workPath; private set { if (SetProperty(ref _workPath, value)) { _settings.WorkFolderPath = value; _store.Save(_settings); OnPropertiesChanged(nameof(WorkFolderDisplay), nameof(WorkFolderHint), nameof(HasWorkFolderHint), nameof(SelectedWorkFolder), nameof(SetupWorkFolderMissing), nameof(WorldWorkFolderMissing)); RefreshWorkFileViews(); RefreshCommands(); } } }
    public string WorkFolderDisplay => string.IsNullOrWhiteSpace(WorkPath) ? T("C.Tools.WorkFolderEmpty") : WorkPath;
    /// <summary>When no work folder is selected and the search found none: where it looked, what does not exist and what was left out as a link. Empty otherwise.</summary>
    public bool HasWorkFolderHint => WorkFolderHint.Length > 0;
    public string WorkFolderHint
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(WorkPath) || CompanionWorkFolderService.LastDiscovery is not { Found.Count: 0 } discovery) return string.Empty;
            static string List(IReadOnlyList<string> items) => items.Count == 0 ? "-" : string.Join("; ", items);
            var text = T("C.Work.NotFoundDetail", List(discovery.Searched), List(discovery.Missing), List(discovery.Refused));
            // The package is there but the mission has not run yet: the simulator creates the work folder at the first flight with the mission.
            return CompanionWorkFolderService.LastPackagesWithoutWork is { Count: > 0 } pending ? T("C.Work.NotCreatedYet", string.Join("; ", pending)) + " " + text : text;
        }
    }
    public string Status { get => _status; private set { if (SetProperty(ref _status, value)) ScheduleStatusReset(); } }

    private int _statusStamp;
    /// <summary>
    /// A message in the bottom bar describes a moment (a function refused in this phase, a result): it is not kept for ever.
    /// After 20 seconds, if nothing newer replaced it and no operation is running, the bar goes back to Ready.
    /// </summary>
    private async void ScheduleStatusReset()
    {
        var stamp = ++_statusStamp;
        if (_status == T("C.Status.Ready")) return;
        try { await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(true); } catch (OperationCanceledException) { return; }
        if (stamp != _statusStamp || IsBusy || _verifyingAddons) return;
        StatusColor = "#9EB5C7"; Status = T("C.Status.Ready");
    }
    public string Detail { get => _detail; private set => SetProperty(ref _detail, value); }
    public string StatusColor { get => _statusColor; private set => SetProperty(ref _statusColor, value); }
    public string Prerequisites { get => _prerequisites; private set => SetProperty(ref _prerequisites, value); }
    /// <summary>The mission with its own name, so the page never shows a bare number (the program is not only for Random &amp; Everywhere).</summary>
    public string MissionVersionLabel => MissionVersion == T("C.Mission.Missing") || MissionVersion == T("C.Mission.Unknown") ? MissionVersion : MissionName + " " + MissionVersion;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "WPF binds instance properties.")]
    public string MissionName => "Random & Everywhere";
    public string PageTitle => Section switch { "Mission" => T("C.Home.TileMission"), "Audio" => T("C.Home.Sound"), _ => string.Empty };
    public string MissionVersion { get => _missionVersion; private set { if (SetProperty(ref _missionVersion, value)) OnPropertiesChanged(nameof(MissionVersionColor), nameof(MissionVersionLabel), nameof(HomeMissionStatus)); } }
    public string MissionVersionColor => MissionVersion == T("C.Mission.Missing") || MissionVersion == T("C.Mission.Unknown") ? "#F3BF5B" : "#8ACBA6";
    public string InventorySummary { get => _inventorySummary; private set => SetProperty(ref _inventorySummary, value); }
    public double Progress { get => _progress; private set { if (SetProperty(ref _progress, value)) OnPropertyChanged(nameof(IsIndeterminate)); } }
    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) { OnPropertiesChanged(nameof(CanEditAudio), nameof(CanAdjustRecordedVolume), nameof(ShowProgress), nameof(IsIndeterminate), nameof(AudioAvailabilityHint)); RefreshCommands(); } } }
    public bool IsRunning
    {
        get => _running;
        private set
        {
            if (!SetProperty(ref _running, value)) return;
            if (!value) _simulatorConnected = false;
            OnPropertiesChanged(nameof(CanEditAudio), nameof(SimulatorConnectionStatus), nameof(SimulatorConnectionColor));
            RefreshCommands();
        }
    }
    public bool IsMsfs2020 { get => (_pendingSimulator ?? _settings.Simulator) == SimulatorType.Msfs2020; set { if (value) SetSimulator(SimulatorType.Msfs2020); } }
    public bool IsMsfs2024 { get => (_pendingSimulator ?? _settings.Simulator) == SimulatorType.Msfs2024; set { if (value) SetSimulator(SimulatorType.Msfs2024); } }
    public LanguageOptionViewModel? Language { get => _language; set { if (SetProperty(ref _language, value) && value is not null) { _localization.SetCulture(value.Culture); _settings.Culture = value.Culture; _settings.CultureChosen = true; _store.Save(_settings); } } }
    public string VoiceLanguage
    {
        get => _voiceLanguage;
        set
        {
            if (!_loading && value != _voiceLanguage && !TryLeaveAudioEdits()) { OnPropertyChanged(nameof(VoiceLanguage)); return; }
            if (!SetProperty(ref _voiceLanguage, value)) return;
            if (!_loading) BuildActors();
            ActorVoiceChoices.Refresh();
            OnPropertiesChanged(nameof(HasMatchingVoiceLanguage), nameof(AudioAvailabilityHint));
        }
    }
    public CompanionChoice? RecordedPack
    {
        get => _recordedPack;
        set
        {
            if (SetProperty(ref _recordedPack, value))
            {
                if (!_loading) BuildRecordedSounds();
                OnPropertyChanged(nameof(SelectedPackName)); RefreshCommands();
            }
        }
    }
    public CompanionChoice? TextPack { get => _textPack; set { if (SetProperty(ref _textPack, value)) { OnPropertyChanged(nameof(SelectedPackName)); RefreshCommands(); } } }
    public CompanionChoice? RecordedDevice { get => _recordedDevice; set => SetProperty(ref _recordedDevice, value); }
    public CompanionChoice? HeadsetDevice { get => _headsetDevice; set => SetProperty(ref _headsetDevice, value); }
    public CompanionChoice? ExternalDevice { get => _externalDevice; set => SetProperty(ref _externalDevice, value); }
    public CompanionChoice? CatalogVoice { get => _catalogVoice; set { if (SetProperty(ref _catalogVoice, value)) { StopCatalogPreview(); RefreshCommands(); } } }

    public ICommand NavigateCommand { get; }
    public ICommand ContinueCommand { get; }
    public ICommand BrowseCommunityCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand TestCommand { get; }
    public ICommand CustomPreviewCommand { get; }
    public ICommand RemoveVoiceCommand { get; }
    public ICommand PreviewActorCommand { get; }
    public ICommand PreviewRadioCommand { get; }
    private bool CanPreviewSynthetic => !IsBusy && !HasPendingAudioEdits && IsSyntheticMode && CanPreviewAudio;
    public ICommand ToggleRecordedMuteCommand { get; }
    public ICommand RegisterRecordedCommand { get; }
    public ICommand ReloadRecordedCommand { get; }
    public ICommand ForgetRecordedCommand { get; }
    public ICommand PreviewRecordedSoundCommand { get; }
    public ICommand CopyRuntimeLogCommand { get; }
    public ICommand SaveAudioCommand { get; }
    public ICommand ImportPackCommand { get; }
    public ICommand CatalogCommand { get; }
    public ICommand InstallVoiceCommand { get; }
    public ICommand RecommendedCommand { get; }
    public ICommand ExportProfileCommand { get; }
    public ICommand ImportProfileCommand { get; }
    // "276 recordings" plus the warnings of the pack, when it has any.
    private string PackDetail(JsonElement pack)
    {
        var warnings = string.Join("; ", pack.GetProperty("Warnings").EnumerateArray().Select(warning => warning.GetString()));
        return T("C.Audio.MappingCount", pack.GetProperty("Mappings").GetInt32()) + (warnings.Length > 0 ? " · " + warnings : string.Empty);
    }
    public ICommand InstallCommand { get; }
    public ICommand InstallVoicePacksCommand { get; }
    public ICommand UpdateMissionCommand { get; }
    public ICommand MaintainCommand { get; }
    public ICommand BrowseWorkCommand { get; }
    public ICommand BrowseStorageCommand { get; }
    public ICommand DefaultStorageCommand { get; }
    public ICommand PruneCacheCommand { get; }
    public ICommand PurgeCacheCommand { get; }
    public bool AutoPruneCache
    {
        get => _settings.AutoPruneCache;
        set
        {
            if (value == _settings.AutoPruneCache) return;
            _settings.AutoPruneCache = value;
            _store.Save(_settings);
            OnPropertyChanged(nameof(AutoPruneCache));
        }
    }
    public ICommand ImportSimConnectCommand { get; }
    public ICommand OpenCommunityCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand CheckAppUpdateCommand { get; }
    public ICommand UseDetectedCommunityCommand { get; }
    public ICommand OpenOptionsCommand { get; }
    public ICommand OpenAudioOptionsCommand { get; }
    public ICommand OpenMaintenanceCommand { get; }
    public ICommand UpdateH145Command { get; }
    public ICommand CancelH145Command { get; }

    private Task? _initializationTask;
    private readonly CancellationTokenSource _initializationCancellation = new();
    private bool _isInitializing;
    public bool IsInitializing { get => _isInitializing; private set => SetProperty(ref _isInitializing, value); }
    internal Action<string>? InitializationCheck { get; set; }
    internal Func<SimulatorType, CancellationToken, Task<string?>>? CommunityDiscovery { get; set; }
    internal void CancelInitialization() => _initializationCancellation.Cancel();
    public Task InitializeAsync() => _initializationTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        IsInitializing = true;
        Status = T("C.Status.Starting");
        if (_settings.WelcomeShown) Section = "Loading";
        try
        {
            await Task.Yield(); // Paint the shell before starting any I/O.
            // A returning user sees the app at once with every tab usable; the addons are verified in the background and the page is never replaced afterwards.
            var configuredCommunity = CommunityPath;
            var early = _settings.WelcomeShown && configuredCommunity.Length > 0 &&
                await StartupPhase.RunAsync("startup/community-exists", () => Directory.Exists(configuredCommunity), _initializationCancellation.Token).ConfigureAwait(true);
            if (early && !_disposed)
            {
                _entered = true;
                OnPropertyChanged(nameof(HasEntered));
                if (_settings.SetupCompleted) Section = "Home"; else { SetupStep = 1; Section = "Setup"; }
            }
            SetVerifyingAddons(true);
            try
            {
                var data = DataStoragePath; var audio = StoragePath;
                await StartupPhase.RunAsync("startup/backup-consolidation", () =>
                {
                    InitializationCheck?.Invoke("backups");
                    _initializationCancellation.Token.ThrowIfCancellationRequested();
                    try { CompanionWorkFolderService.ConsolidateBackups(data, audio); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { /* originals remain in place */ }
                    return true;
                }, _initializationCancellation.Token).ConfigureAwait(true);
                if (_disposed) return;
                await InitializeInventoryAsync().ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_initializationCancellation.IsCancellationRequested) { throw; }
            catch (Exception exception) { ShowError(exception); }
            finally { SetVerifyingAddons(false); }
            if (_disposed || _initializationCancellation.IsCancellationRequested) return;
            _inventoryFailed = !_inventoryReady && StatusColor == "#F01B3B";
            if (_settings.WelcomeShown) { if (early) await CompleteBackgroundStartAsync().ConfigureAwait(true); else await EnterCompanionAsync().ConfigureAwait(true); }
            if (!_disposed) _soundTimer?.Start();
        }
        catch (OperationCanceledException) when (_initializationCancellation.IsCancellationRequested) { }
        finally { IsInitializing = false; }
    }

    private bool _verifyingAddons;
    /// <summary>The installed addons are being read in the background: tabs stay usable, operations that need the result wait.</summary>
    public bool IsVerifyingAddons => _verifyingAddons;
    private void SetVerifyingAddons(bool value)
    {
        _verifyingAddons = value;
        if (value) { Status = T("C.Status.VerifyingAddons"); StatusColor = "#72BEFF"; }
        OnPropertyChanged(nameof(IsVerifyingAddons));
        RefreshCommands();
    }

    /// <summary>After the background verification: keep the page the user is on, only say what is missing, look for updates.</summary>
    private async Task CompleteBackgroundStartAsync()
    {
        if (!_inventoryReady) { Section = "Community"; return; }
        var target = CompanionStartupPolicy.Resolve(HasCommunity, InstalledPackages.Select(package => package.Result).ToArray());
        if (target == CompanionStartupDestination.SelectCommunity) { Section = "Community"; return; }
        if (!_inventoryFailed) { Status = T("C.Status.Ready"); Detail = string.Empty; StatusColor = "#9EB5C7"; }
        if (target == CompanionStartupDestination.InstallPackages && _settings.SetupCompleted) { Status = T("C.Status.RequiredAddonMissing"); StatusColor = "#E2BD7D"; }
        StartQuietUpdateCheck();
        if (Section == "Home") await TryAutoConnectAsync().ConfigureAwait(true);
    }

    private readonly AsyncLocal<bool> _quietScope = new();
    private Task? _quietCheck;
    /// <summary>Looks for a new program, mission and voice packs without busying the window.</summary>
    private void StartQuietUpdateCheck()
    {
        if (_updatesChecked || _disposed || !HasCommunity || !_settings.UpdateAutoCheck) return;
        _updatesChecked = true;
        _quietCheck = RunQuietUpdateCheckAsync();
    }

    private async Task RunQuietUpdateCheckAsync()
    {
        _quietScope.Value = true;
        try { await CheckAllUpdatesAsync().ConfigureAwait(true); }
        catch (Exception error) when (error is not OperationCanceledException) { System.Diagnostics.Trace.TraceWarning("Quiet update check failed: {0}", error); }
    }
    private async Task InitializeInventoryAsync()
    {
        var configuredCommunity = CommunityPath;
        if (!await StartupPhase.RunAsync("startup/community-path", () => Directory.Exists(configuredCommunity), _initializationCancellation.Token).ConfigureAwait(true))
        {
            DetectedCommunities.Clear();
            // Right after a setup launch the profile folders can still be busy: look a second time before giving up.
            for (var attempt = 0; attempt < 2 && DetectedCommunities.Count == 0; attempt++)
            {
                if (attempt > 0) await Task.Delay(2000, _initializationCancellation.Token).ConfigureAwait(true);
                foreach (var simulator in new[] { SimulatorType.Msfs2024, SimulatorType.Msfs2020 })
                {
                    var path = await Task.Run(() => StartupPhase.Measure("startup/discovery/" + simulator,
                        () => (CommunityDiscovery ?? _engine.DetectCommunityPathAsync)(simulator, _initializationCancellation.Token)), _initializationCancellation.Token).ConfigureAwait(true);
                    if (path is not null && await StartupPhase.RunAsync("startup/detected-path", () => Directory.Exists(path), _initializationCancellation.Token).ConfigureAwait(true) && !DetectedCommunities.Any(choice => choice.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                        DetectedCommunities.Add(new CommunityChoice(simulator, path));
                }
            }
            if (DetectedCommunities.Count == 0)
            {
                _problem = T("C.Community.NotFound", string.Join(Environment.NewLine, new[] { SimulatorType.Msfs2024, SimulatorType.Msfs2020 }.Select(InstallerEngine.DescribeCommunitySearch)));
                OnPropertiesChanged(nameof(Problem), nameof(HasProblem));
            }
            if (DetectedCommunities.Count == 1)
            {
                SetCommunityState(DetectedCommunities[0].Path, DetectedCommunities[0].Simulator, save: false);
                await StartupPhase.RunAsync("startup/save-detected-community", () => { _store.Save(_settings); return true; }, _initializationCancellation.Token).ConfigureAwait(true);
            }
            DetectedCommunity = DetectedCommunities.FirstOrDefault();
            OnPropertyChanged(nameof(HasDetectedCommunities));
        }
        await ReadInventoryAsync().ConfigureAwait(true);
    }

    private async Task EnterCompanionAsync()
    {
        if (!_settings.WelcomeShown)
        {
            _settings.WelcomeShown = true;
            try { _store.Save(_settings); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Acceptance is not complete until it is durable. Leave Continue retryable.
                _settings.WelcomeShown = false;
                ShowError(exception);
                return;
            }
        }
        _entered = true;
        OnPropertyChanged(nameof(HasEntered));
        // A failed inventory keeps its error (status and details) instead of a reassuring "Ready".
        if (!_inventoryFailed) { Status = T("C.Status.Ready"); Detail = string.Empty; StatusColor = "#9EB5C7"; }
        StartQuietUpdateCheck();
        await RouteAfterCommunityCheckAsync().ConfigureAwait(true);
    }

    private async Task RouteAfterCommunityCheckAsync()
    {
        if (!_inventoryReady) { Section = "Community"; return; }
        var target = CompanionStartupPolicy.Resolve(HasCommunity, InstalledPackages.Select(package => package.Result).ToArray());
        if (target == CompanionStartupDestination.SelectCommunity) { Section = "Community"; return; }
        if (!_settings.SetupCompleted)
        {
            // No saved configuration means a first run: the guided setup asks the preferences, whatever is already installed.
            SetupStep = 1; Section = "Setup"; return;
        }
        if (target == CompanionStartupDestination.InstallPackages)
        {
            Section = "Mission";
            return;
        }
        Section = "Home";
        await TryAutoConnectAsync().ConfigureAwait(true);
    }

    private async Task ShowAudioAsync()
    {
        Section = "Audio";
        await ExecuteAsync(async () => { Status = T("C.Flow.LoadingAudio"); await EnsureRuntimeAsync().ConfigureAwait(true); Status = T("C.Status.Ready"); }, waitsForAddons: false).ConfigureAwait(true);
    }

    private void SetCommunity(string path, SimulatorType simulator) => SetCommunityState(path, simulator, save: true);
    private void SetCommunityState(string path, SimulatorType simulator, bool save)
    {
        _pendingSimulator = null;
        _communityOrigin = null;
        OnPropertyChanged(nameof(CanCancelCommunity));
        var simulatorChanged = _settings.Simulator != simulator;
        _settings.CommunityPath = path; _settings.Simulator = simulator;
        if (simulatorChanged) AlignWorkFolderWithSimulator();
        _problem = string.Empty;
        if (save) _store.Save(_settings);
        RefreshMissionUpdatePresentation();
        OnPropertiesChanged(nameof(CommunityPath), nameof(StoragePath), nameof(StorageWarning), nameof(HasStorageWarning), nameof(HasCommunity), nameof(IsMsfs2020), nameof(IsMsfs2024), nameof(SimulatorName), nameof(CommunitySummary));
    }

    private async Task UseDetectedCommunityAsync()
    {
        if (DetectedCommunity is null) return;
        await ReleaseRuntimeAsync().ConfigureAwait(true);
        SetCommunity(DetectedCommunity.Path, DetectedCommunity.Simulator);
        await RefreshInventoryAsync().ConfigureAwait(true);
        await RouteAfterCommunityCheckAsync().ConfigureAwait(true);
    }
    private string T(string key, params object[] arguments) => _localization.GetText(key, arguments);

    /// <summary>The status line names the real problem in the user's language; the raw message stays in the detail and the log.</summary>
    internal string ErrorTitle(Exception exception)
    {
        if (PackagePathException.FindTargetChange(exception) is { PreviousTarget: { } previous, CurrentTarget: { } current } changed)
            return T("C.Err.PackageTargetChanged", changed.PackagePath, previous, current);
        if (exception is PackagePathException packageError) return T("C.Err.PackagePath", packageError.PackagePath);
        if (exception is ApplicationUpdateException { Code: "MISSION-TIMEOUT" }) return T("C.MissionUpdate.Timeout");
        if (exception is ApplicationUpdateException { Code: "MISSION-NOT-PUBLISHED" }) return T("C.MissionUpdate.NotPublished");
        var message = exception.Message.Trim();
        var first = message.Split('\n', '\r')[0].Trim();
        if (message.Contains("No playable recorded pack", StringComparison.OrdinalIgnoreCase)) return T("C.Err.NoRecordedPack");
        if (message.StartsWith("Storage path follows a link/reparse point:", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("A runtime path escapes its storage root", StringComparison.OrdinalIgnoreCase)) return T("C.Err.Link");
        if (message.Contains("No speech voice is installed", StringComparison.OrdinalIgnoreCase)) return T("C.Err.NoVoice");
        if (message.Contains("port 5997", StringComparison.OrdinalIgnoreCase)) return T("C.Err.Port");
        if (exception is UnauthorizedAccessException) return T("C.Err.Access", first);
        if (exception is IOException && (exception.HResult & 0xFFFF) == 87) return T("C.Err.WinParam");
        if (exception is System.Net.Http.HttpRequestException || exception is TimeoutException) return T("C.Err.Network");
        return first.Length > 0 ? first : exception.GetType().Name;
    }

    private void ShowError(Exception exception, bool quiet = false, string? during = null)
    {
        var title = ErrorTitle(exception);
        if (quiet) { Status = T("C.Err.Auto", title); StatusColor = "#E2BD7D"; }
        else { Status = during is null ? title : T("C.Err.During", during, title); StatusColor = "#F01B3B"; }
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(exception);
        Detail = DescribeError(exception) + Environment.NewLine + T("C.Err.Log", T("C.Diagnostics.InstallerLogs"));
        if (!quiet) { _problem = Status + Environment.NewLine + Detail; OnPropertiesChanged(nameof(Problem), nameof(HasProblem)); }
    }
    private string _problem = string.Empty;
    private bool _inventoryFailed;
    /// <summary>The last error in full, shown where the user is stuck (the Community page when the inventory cannot be read).</summary>
    public string Problem => _inventoryReady && HasCommunity ? string.Empty : _problem;
    public bool HasProblem => Problem.Length > 0;

    // Operating-system messages alone ("wrong parameter") say nothing: add the kind, the code and where it was raised.
    internal static string DescribeError(Exception exception)
    {
        var root = exception.InnerException ?? exception;
        var frame = new System.Diagnostics.StackTrace(root, false).GetFrames().FirstOrDefault()?.GetMethod();
        var where = frame is null ? string.Empty : $" @ {frame.DeclaringType?.Name}.{frame.Name}";
        return $"{exception.Message} [{root.GetType().Name} 0x{root.HResult:X8}{where}]";
    }

    private async Task ExecuteAsync(Func<Task> operation, string? during = null, bool waitsForAddons = true)
    {
        StopCatalogPreview();
        if (_quietScope.Value)
        {
            // A background check: no busy state, no progress bar, a failure stays a log line.
            try { await operation().ConfigureAwait(true); }
            catch (Exception exception) when (exception is not OperationCanceledException) { System.Diagnostics.Trace.TraceWarning("Background operation failed: {0}", exception); RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] background operation failed; type={exception.GetType().Name}; message={exception.Message}")); }
            return;
        }
        if (IsBusy) return;
        if (_verifyingAddons && waitsForAddons) { Status = T("C.Status.VerifyingAddons"); StatusColor = "#72BEFF"; return; }
        IsBusy = true; Progress = 0; Status = T("C.Status.Working"); StatusColor = "#72BEFF";
        try { await operation().ConfigureAwait(true); Progress = 100; if (Status == T("C.Status.Working")) Status = T("C.Status.Done"); if (StatusColor == "#72BEFF") StatusColor = "#38D985"; }
        catch (OperationCanceledException)
        {
            Status = T("Status.Cancelled"); Detail = string.Empty; StatusColor = "#72BEFF";
        }
        catch (Exception exception)
        {
            // The automatic connection at launch is not something the user asked for: a failure there stays a quiet hint.
            ShowError(exception, _autoConnecting, during);
        }
        finally { IsBusy = false; }
    }

    private async Task NavigateAsync(string? section)
    {
        if (section is null || !_entered) return;
        if (section is "Home" or "Mission" or "Community" or "Recorded" or "Synthetic" && !TryLeaveAudioEdits()) return;
        if (section is "Recorded" or "Synthetic")
        {
            _settings.AudioMode = section == "Recorded" ? CompanionAudioMode.Recorded : CompanionAudioMode.Synthetic;
            _store.Save(_settings);
            OnPropertiesChanged(nameof(ManageVoicesSuffix), nameof(IsRecordedMode), nameof(IsSyntheticMode), nameof(CanAdjustRecordedVolume), nameof(AudioModeName), nameof(SelectedPackName), nameof(AudioAvailabilityHint), nameof(AudioEditsHint));
            RefreshCommands();
            Section = "Audio";
            await ExecuteAsync(async () =>
            {
                await EnsureRuntimeAsync().ConfigureAwait(true);
                ApplySnapshot(await _runtime!.RequestAsync("stop").ConfigureAwait(true), false);
                Status = T("C.Status.Ready");
            }).ConfigureAwait(true);
        }
        else if (section == "Community")
        {
            if (Section == "Community") return;
            _communityOrigin = Section;
            _pendingSimulator = null;
            OnPropertyChanged(nameof(CanCancelCommunity));
            Section = "Community";
            RefreshCommands();
        }
        else if (section == "Audio") await ShowAudioAsync().ConfigureAwait(true);
        else if (section == "Mission") Section = "Mission";
        else if (section == "Home") Section = "Home";
    }

    /// <summary>
    /// A saved work folder that belongs to the other simulator is replaced by the one of the simulator now chosen, when this PC has one.
    /// A folder picked by hand (an edition that cannot be told) or one of the right simulator is left alone.
    /// </summary>
    private void AlignWorkFolderWithSimulator()
    {
        var current = WorkPath.Length == 0 ? null : CompanionWorkFolderService.EditionOf(WorkPath);
        if (WorkPath.Length > 0 && (current is null || current == _settings.Simulator)) return;
        if (CompanionWorkFolderService.FirstFor(_findWorkFolders(), _settings.Simulator) is { } own) WorkPath = own;
        else if (WorkPath.Length > 0) { WorkPath = string.Empty; OnPropertiesChanged(nameof(WorkFolderHint), nameof(HasWorkFolderHint)); }
        RefreshWorkFolders();
    }

    private void EnsureWorkFolder()
    {
        if (string.IsNullOrEmpty(WorkPath))
        {
            var workFolders = _findWorkFolders();
            // Two simulators on one PC: the work folder of the chosen one comes first, whatever was written last (issue 82).
            WorkPath = CompanionWorkFolderService.FirstFor(workFolders, _settings.Simulator) ?? (workFolders.Count > 0 ? workFolders[0] : string.Empty);
            OnPropertiesChanged(nameof(WorkFolderHint), nameof(HasWorkFolderHint)); // the path may stay empty: the hint then says where the search looked
        }
    }

    private async Task BrowseCommunityAsync()
    {
        var selected = _folders.PickFolder(CommunityPath, T("C.Path.Community"));
        if (selected is null) return;
        SetCommunity(selected, _pendingSimulator ?? _settings.Simulator);
        await ReleaseRuntimeAsync().ConfigureAwait(true);
        await RefreshInventoryAsync().ConfigureAwait(true);
        if (_entered) await RouteAfterCommunityCheckAsync().ConfigureAwait(true);
    }

    /// <summary>The package_version of the installed folder's manifest, empty when the package is missing or unreadable.</summary>
    private static string ReadPackageVersion(string community, PackageScanResult item)
    {
        if (item.Roots.Count == 0) return string.Empty;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(community, item.Roots[0].FolderName, "manifest.json")));
            return document.RootElement.TryGetProperty("package_version", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return string.Empty; }
    }

    private Task RefreshInventoryAsync() => ExecuteAsync(ReadInventoryAsync);
    private async Task ReadInventoryAsync()
    {
        _inventoryReady = false;
        OnPropertyChanged(nameof(ShowAllAddonsOk));
        InventorySummary = T("C.Status.VerifyingAddons");
        InstalledPackages.Clear();
        _helicopter = null;
        var community = CommunityPath; var simulator = _settings.Simulator;
        var exists = await StartupPhase.RunAsync("inventory/path", () => Directory.Exists(community), _initializationCancellation.Token).ConfigureAwait(true);
        if (_disposed || _initializationCancellation.IsCancellationRequested) return;
        if (!exists) { Prerequisites = T("C.Path.SelectCommunity"); MissionVersion = T("C.Mission.Missing"); InventorySummary = string.Empty; Status = T("C.Path.SelectCommunity"); OnPropertiesChanged(nameof(H145ActionHint), nameof(HasH145Requirements), nameof(H145RequirementText)); RefreshCommands(); return; }
        T Read<T>(string phase, Func<T> read) => StartupPhase.Measure("inventory/" + phase, () => { InitializationCheck?.Invoke(phase); _initializationCancellation.Token.ThrowIfCancellationRequested(); return read(); });
        var snapshot = await StartupPhase.RunAsync("inventory/total", () =>
        {
            var packages = Read("packages", () => _engine.InspectCommunityPackages(community, simulator));
            var versions = Read("versions", () => packages.Select(item => !string.IsNullOrEmpty(item.DetectedVersion) ? item.DetectedVersion : ReadPackageVersion(community, item)).ToArray());
            var aircraft = Read("aircraft", () => _engine.DetectH145(community));
            var maps = Read("maps-sounds", () => InspectMapAndSoundStatus(community));
            var missionInfo = Read("mission", () => _engine.DetectAndrewPackage(community));
            var version = Read("mission-version", () => missionInfo.CumulativeTargetPresent ? _engine.InspectAndrewUpdate(missionInfo.CumulativeTargetPath).Version?.Display : null);
            return (Packages: packages, Versions: versions, Aircraft: aircraft, Maps: maps, Mission: missionInfo, MissionVersion: version);
        }, _initializationCancellation.Token).ConfigureAwait(true);
        if (_disposed || _initializationCancellation.IsCancellationRequested) return;
        var inventory = snapshot.Packages;
        for (var index = 0; index < inventory.Count; index++)
        {
            var item = inventory[index];
            InstalledPackages.Add(new PackageStatusViewModel(item, T("PackageState." + item.State), T(item.Definition.Required ? "Package.Required" : "Package.Optional"), snapshot.Versions[index], orAboveText: T("C.Pkg.OrAbove"), verificationWarningText: T("Package.VerificationWarning"), verificationDetailText: T("Package.VerificationDetail"), outdatedWarningText: T("Package.Outdated"), outdatedDetailText: T("Package.OutdatedDetail")));
        }
        if (_appRow is not null) RefreshAddonRows();
        var h145 = snapshot.Aircraft;
        _helicopter = h145;
        OnPropertiesChanged(nameof(H145ActionHint), nameof(HasH145Requirements), nameof(H145RequirementText));
        ApplyMapAndSoundStatus(snapshot.Maps);
        Prerequisites = h145.Installed ? T("C.Prerequisites.Version", h145.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?", T(h145.ActionPackInstalled ? "C.Prerequisites.Ready" : "C.Prerequisites.ActionMissing")) : T("C.Prerequisites.H145Missing");
        var mission = snapshot.Mission;
        MissionFolderPath = mission.CumulativeTargetPresent ? Path.GetDirectoryName(mission.CumulativeTargetPath) ?? string.Empty : mission.Installed ? mission.PackagePath : string.Empty;
        MissionVersion = mission.CumulativeTargetPresent ? snapshot.MissionVersion ?? T("C.Mission.Unknown") : T(mission.Installed ? "C.Mission.Unknown" : "C.Mission.Missing");
        RefreshMissionTextLanguages();
        await ReapplyMissionTextAsync().ConfigureAwait(true);
        var objects = inventory.Where(p => PackageScopes.Includes(PackageScope.Mission, p.Definition)).ToArray();
        InventorySummary = T("Packages.Summary", objects.Count(p => p.Definition.Required && p.RequirementSatisfied), objects.Count(p => p.Definition.Required), objects.Count(p => !p.Definition.Required && p.RequirementSatisfied), objects.Count(p => !p.Definition.Required));
        _inventoryReady = true;
        MissionAddonList.Refresh();
        OnPropertyChanged(nameof(ShowAllAddonsOk));
        OnPropertiesChanged(nameof(MandatoryAddonsMissing), nameof(MandatoryAddonsText));
        await RefreshLegacyDataAsync().ConfigureAwait(true);
        if (_disposed || _initializationCancellation.IsCancellationRequested) return;
        _soundNextCheck = DateTime.MinValue;
        OnPropertiesChanged(SetupViewProperties);
        Status = T("C.Status.Ready"); Detail = CommunityPath;
        OnPropertyChanged(nameof(HasCommunity)); RefreshCommands();
    }

    private async Task EnsureRuntimeAsync()
    {
        if (StorageWarning.Length > 0)
        {
            OpenOptionsPage("General");
            throw new IOException(StorageWarning);
        }
        if (_runtime is { IsStarted: true }) return;
        _runtime ??= new CompanionRuntimeClient(StoragePath, BackupsPath, _diagnosticRecovery?.Root);
        var state = await _runtime.RequestAsync("scan", new { CommunityPath }, cancellationToken: _initializationCancellation.Token).ConfigureAwait(true);
        if (_disposed) return;
        ApplySnapshot(state, true);
        if (_settings.AutoPruneCache && _runtime is { IsStarted: true })
        {
            try { await _runtime.RequestAsync("cache-prune", cancellationToken: _initializationCancellation.Token).ConfigureAwait(true); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Auto-prune cache: {0}", ex.Message); }
        }
    }

    private async Task PruneCacheAsync()
    {
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var reply = await _runtime!.RequestAsync("cache-prune").ConfigureAwait(true);
            var pruned = reply.GetProperty("Pruned").GetInt32();
            Status = T("C.Storage.PruneSuccess", pruned);
            _dialogs.ShowInformation(T("C.Storage.PruneTitle"), T("C.Storage.PruneDone", pruned));
        }).ConfigureAwait(true);
    }

    private async Task PurgeCacheAsync()
    {
        if (!_dialogs.Confirm(T("C.Storage.PurgeTitle"), T("C.Storage.PurgeConfirm"))) return;
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var reply = await _runtime!.RequestAsync("cache-purge").ConfigureAwait(true);
            var files = reply.GetProperty("Files").GetInt32();
            var bytes = reply.GetProperty("BytesFreed").GetInt64();
            Status = T("C.Storage.PurgeSuccess", files, FormatBytes(bytes));
            _dialogs.ShowInformation(T("C.Storage.PurgeTitle"), T("C.Storage.PurgeDone", files, FormatBytes(bytes)));
        }).ConfigureAwait(true);
    }

    private object Configuration(string? mode = null) => new
    {
        Mode = mode ?? (IsRecordedMode ? "recorded" : "synthetic"),
        WorldDataRevision = WorldRevisionForSession(),
        RecordedVolume,
        RecordedMasterMuted,
        RecordedRadioEffects = _radioFxPacks.ToArray(),
        SyntheticVolume,
        RecordedMuted = RecordedSounds.Where(s => !s.Enabled).Select(s => s.Variable).ToArray(),
        RecordedDevice = RecordedDevice?.Id ?? "",
        RecordedPack = RecordedPack?.Id ?? "",
        HeadsetDevice = HeadsetDevice?.Id ?? "",
        ExternalDevice = ExternalDevice?.Id ?? "",
        Language = VoiceLanguage,
        TextPack = TextPack?.Id ?? "",
        AudioInhibit,
        MissionVolumes,
        HeadsetLevel,
        ExternalLevel,
        NotifyLevel,
        DispatchAlertLevel,
        RadioQuality,
        RadioBeep,
        RadioNoise,
        BeepLevel,
        RadioTail,
        CrewRadioNoise,
        ExtRadioNoise,
        AmbientOn,
        AmbientLevel,
        ExtRadioQuality,
        ExtRadioBeep,
        ExtBeepLevel,
        ExtRadioTail,
        Variety,
        Names = NamesMode,
        CallSignMode = CustomCallSign ? "custom" : "airline",
        CallSign,
        OverlapMode,
        AttenCamInside,
        AttenCamOutside,
        ReadyAnnounce,
        SharedAutoSync,
        SharedDbPatch,
        CrewNames = Actors.Where(a => a.CanName && a.CrewName.Trim().Length > 0).ToDictionary(a => CrewNameRoles[a.Actor - 1], a => a.CrewName.Trim())
    };

    // Coalesce live level changes without stopping playback or locking the editor.
    private async Task PushRecordedVolumeAsync()
    {
        if (_recordedVolumePushInProgress || _runtime is not { IsStarted: true }) return;
        var runtime = _runtime;
        _recordedVolumePushInProgress = true;
        try
        {
            while (!_disposed && ReferenceEquals(runtime, _runtime) && runtime.IsStarted)
            {
                var volume = RecordedVolume;
                var muted = RecordedMasterMuted;
                _ = await runtime.RequestAsync("recorded-volume", new { Volume = volume, Muted = muted }).ConfigureAwait(true);
                await Task.Delay(100).ConfigureAwait(true);
                if (volume == RecordedVolume && muted == RecordedMasterMuted) break;
            }
        }
        catch (Exception exception)
        {
            if (!_disposed && ReferenceEquals(runtime, _runtime))
            {
                ShowError(exception);
            }
        }
        finally { _recordedVolumePushInProgress = false; }
    }

    private Task SaveAudioAsync() => ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        if (IsSyntheticMode)
            _ = await _runtime!.RequestAsync("actors", new { Language = VoiceLanguage, Actors = Actors.Select(a => new { a.Actor, Voice = a.Voice?.Id ?? "", a.Speed, a.Random, a.Pool }).ToArray() }).ConfigureAwait(true);
        ApplySnapshot(await _runtime!.RequestAsync("configure", Configuration()).ConfigureAwait(true), false);
        _store.Save(_settings);
        CaptureAudioDraft();
    });
    private Task StartAudioAsync() => ExecuteAsync(async () =>
    {
        var community = CommunityPath;
        if (!await StartupPhase.RunAsync("audio/mission", () => Directory.Exists(community) && _engine.DetectAndrewPackage(community).Installed, _initializationCancellation.Token).ConfigureAwait(true))
            throw new InvalidOperationException(T("C.Mission.Missing"));
        await EnsureRuntimeAsync().ConfigureAwait(true);
        _ = await _runtime!.RequestAsync("configure", Configuration(), cancellationToken: _initializationCancellation.Token).ConfigureAwait(true);
        var state = await _runtime.RequestAsync("start", cancellationToken: _initializationCancellation.Token).ConfigureAwait(true);
        if (_disposed) return;
        ApplySnapshot(state, false);
        _poll.Start(); Status = SimulatorConnectionStatus; StatusColor = SimulatorConnectionColor;
        await SendLatestMissionAsync().ConfigureAwait(true);
        NotifyHome();
    });
    private Task StopAudioAsync() => ExecuteAsync(async () =>
    {
        if (_runtime is { IsStarted: true }) ApplySnapshot(await _runtime.RequestAsync("stop").ConfigureAwait(true), false);
        _poll.Stop(); IsRunning = false; Status = T("C.Audio.Stopped");
    });
    private Task PreviewActorAsync(ActorVoiceViewModel actor) => ExecuteAsync(async () =>
    {
        var number = actor.Actor;
        var speed = actor.Speed;
        var language = VoiceLanguage;
        try
        {
            Status = T("C.ActorPreview.Requesting");
            var choice = actor.ChoosePreviewVoice(Voices.Where(IsVoiceOfLanguage));
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var state = await _runtime!.RequestAsync("test-actor", new { Actor = number, VoiceId = choice?.Id ?? "", Speed = speed, Language = language }).ConfigureAwait(true);
            ApplySnapshot(state.GetProperty("State"), false);
            // The fixed status line at the bottom of the page says which voice was queued (it clears itself); a line inside the row would move the rows below it.
            Status = T("C.ActorPreview.Queued", state.GetProperty("PreviewVoice").GetString() ?? "");
        }
        catch
        {
            Status = T("C.ActorPreview.Failed");
            throw;
        }
    });

    private Task RuntimeActionAsync(string action, object? payload = null) => ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        if (action is "test" or "recorded-preview" && !IsRunning) _ = await _runtime!.RequestAsync("configure", Configuration()).ConfigureAwait(true);
        ApplySnapshot(await _runtime!.RequestAsync(action, payload, new Progress<RuntimeProgress>(p => { Progress = p.Percent; Detail = p.Message; })).ConfigureAwait(true), false);
        if (action is "test" or "recorded-preview") _poll.Start();
    });

    /// <summary>Drops the voice worker (the Community changed). The reference goes first so the poll cannot write into a pipe that is closing, and a poll already in flight is waited for.</summary>
    private async Task ReleaseRuntimeAsync()
    {
        var runtime = _runtime; _runtime = null;
        for (var i = 0; i < 100 && _polling; i++) await Task.Delay(50).ConfigureAwait(true);
        if (runtime is not null) await runtime.DisposeAsync().ConfigureAwait(true);
    }

    private async Task PollAsync()
    {
        if (_polling || IsBusy || _runtime is null || _disposed) return;
        _polling = true;
        var polledRuntime = _runtime;
        try
        {
            var polled = await _runtime.RequestAsync("state").ConfigureAwait(true);
            ApplySnapshot(polled, false);
            // The mission chose another crew with L:CREW_PROFILE: load its names and voices (never over edits the user has not saved).
            if (polled.TryGetProperty(nameof(CrewProfile), out var polledCrew) && polledCrew.GetInt32() != CrewProfile && !HasPendingAudioEdits)
                ApplySnapshot(await _runtime.RequestAsync("crew-profile").ConfigureAwait(true), true);
            if (IsRunning) { Status = SimulatorConnectionStatus; StatusColor = SimulatorConnectionColor; }
        }
        catch (Exception) when (!ReferenceEquals(polledRuntime, _runtime)) { /* the worker was released on purpose while polling */ }
        catch (Exception exception) { _poll.Stop(); IsRunning = false; ShowError(exception); SimulatorLinkDetail = exception.Message; }
        finally { _polling = false; }
    }

    private void ApplySnapshot(JsonElement snapshot, bool full)
    {
        if (snapshot.TryGetProperty(nameof(RecordedPacks), out _)) _snapshot = snapshot;
        if (snapshot.TryGetProperty(nameof(EngineVersion), out var engine)) EngineVersion = engine.GetString() ?? string.Empty;
        ApplyRecoveryStatus(snapshot.TryGetProperty("DiagnosticRecoveryError", out var recoveryError) ? recoveryError.GetString() ?? "" : "");
        if (snapshot.TryGetProperty("MissionId", out var missionId)) ActiveMissionId = missionId.GetString() ?? string.Empty;
        IsRunning = snapshot.GetProperty("Running").GetBoolean();
        // A running audio worker may still be waiting for the simulator.
        var connected = IsRunning && snapshot.TryGetProperty("SimConnected", out var simConnected) && simConnected.ValueKind == JsonValueKind.True;
        if (SetProperty(ref _simulatorConnected, connected, nameof(SimulatorConnectionStatus)))
        {
            OnPropertyChanged(nameof(SimulatorConnectionColor));
            RefreshAudioSession();
            OnSimulatorLinkChanged(connected);
        }
        Detail = SimulatorLinkDetail = snapshot.GetProperty("SimStatus").GetString() ?? string.Empty;
        var runtimeMessages = snapshot.GetProperty("Logs").EnumerateArray().Select(p => p.GetString() ?? string.Empty).ToArray();
        ArchiveRuntimeLog(runtimeMessages, snapshot.TryGetProperty("LogSeq", out var logSeq) && logSeq.TryGetInt64(out var lastSeq) ? lastSeq : -1);
        ApplyRuntimeLog(runtimeMessages);
        RecordedLastPlayed = snapshot.TryGetProperty(nameof(RecordedLastPlayed), out var lastPlayed) ? lastPlayed.GetString() ?? string.Empty : string.Empty;
        ((AsyncRelayCommand)CopyRuntimeLogCommand).RaiseCanExecuteChanged();
        if (!full) return;
        _loading = true;
        try
        {
            Devices.Clear(); foreach (var device in snapshot.GetProperty(nameof(Devices)).EnumerateArray()) Devices.Add(new CompanionChoice(device.GetString() ?? "", string.IsNullOrEmpty(device.GetString()) ? T("C.Audio.DefaultDevice") : device.GetString()!));
            Voices.Clear(); Voices.Add(new CompanionChoice("", T("C.Voice.Automatic")));
            foreach (var voice in snapshot.GetProperty(nameof(Voices)).EnumerateArray()) Voices.Add(new CompanionChoice(voice.GetProperty("Id").GetString()!, voice.GetProperty("Display").GetString()!,
                Detail: voice.TryGetProperty("Sex", out var sex) ? sex.GetString() ?? string.Empty : string.Empty,
                Family: voice.TryGetProperty("Family", out var family) ? family.GetString() ?? string.Empty : string.Empty,
                Quality: voice.TryGetProperty("Quality", out var quality) ? quality.GetString() ?? string.Empty : string.Empty));
            RecordedPacks.Clear(); foreach (var pack in snapshot.GetProperty(nameof(RecordedPacks)).EnumerateArray()) RecordedPacks.Add(new CompanionChoice(pack.GetProperty("File").GetString()!, RecordedPackDisplayName(pack.GetProperty("Name").GetString()!), PackDetail(pack))); OnPropertiesChanged(nameof(HasRecordedPacks), nameof(RecordedPackSummary), nameof(SetupSoundChoices), nameof(SetupSoundPick), nameof(SetupSoundPickId));
            TextPacks.Clear();
            _installedPackVersions.Clear();
            foreach (var pack in snapshot.GetProperty(nameof(TextPacks)).EnumerateArray())
            {
                var name = pack.GetProperty("Name").GetString();
                var version = pack.GetProperty(nameof(Version)).GetInt32();
                var usable = pack.TryGetProperty("Usable", out var available) ? available.GetBoolean() : !string.IsNullOrWhiteSpace(name) && version > 0;
                if (usable) { TextPacks.Add(new CompanionChoice(name!, name + " v" + version, pack.GetProperty("Check").GetString() ?? string.Empty)); _installedPackVersions.TryAdd(name!, version); }
            }
            var preferences = snapshot.GetProperty("Preferences"); var settings = snapshot.GetProperty("Settings");
            if (settings.TryGetProperty("ActiveCrewProfile", out var activeCrew)) { _crewProfile = Math.Clamp(activeCrew.GetInt32(), 1, CrewProfileCount); OnPropertiesChanged(nameof(CrewProfile), nameof(ManageVoicesCrewText), nameof(ManageVoicesSuffix), nameof(CrewProfile1), nameof(CrewProfile2), nameof(CrewProfile3), nameof(CrewProfile4), nameof(CrewProfile5)); }
            var selectedPath = preferences.GetProperty(nameof(RecordedPack)).GetString();
            RecordedPack = RecordedPacks.FirstOrDefault(p => p.Id.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
            BuildRecordedSounds();
            RecordedDevice = Devices.FirstOrDefault(p => p.Id == preferences.GetProperty(nameof(RecordedDevice)).GetString()) ?? Devices.First();
            // The worker also knows the mission-declared pack; show its effective choice.
            // Keep older snapshots deterministic instead of selecting alphabetical DE.
            var effectivePack = snapshot.TryGetProperty("EffectiveTextPack", out var effective) ? effective.GetString() : null;
            TextPack = FindTextPack(effectivePack)
                ?? FindTextPack(settings.GetProperty("BridgePack").GetString())
                ?? FindTextPack(settings.GetProperty("DefaultLanguage").GetString())
                ?? FindTextPack("EN")
                ?? TextPacks.FirstOrDefault();
            var audio = settings.GetProperty("AudioOut"); var radio = settings.GetProperty("Radio");
            HeadsetDevice = Devices.FirstOrDefault(p => p.Id == audio.GetProperty(nameof(HeadsetDevice)).GetString()) ?? Devices.First();
            ExternalDevice = Devices.FirstOrDefault(p => p.Id == audio.GetProperty(nameof(ExternalDevice)).GetString()) ?? Devices.First();
            RecordedVolume = preferences.GetProperty(nameof(RecordedVolume)).GetInt32(); SyntheticVolume = settings.GetProperty("MasterVolume").GetInt32();
            DispatchAlertLevel = preferences.TryGetProperty(nameof(DispatchAlertLevel), out var alertLevel) ? alertLevel.GetInt32() : 100;
            RecordedMasterMuted = preferences.TryGetProperty(nameof(RecordedMasterMuted), out var masterMuted) && masterMuted.GetBoolean();
            _radioFxPacks.Clear();
            if (preferences.TryGetProperty(nameof(RecordedRadioEffects), out var radioFx) && radioFx.ValueKind == JsonValueKind.Array)
                foreach (var pack in radioFx.EnumerateArray()) if (pack.GetString() is { Length: > 0 } packId) _radioFxPacks.Add(packId);
            OnPropertyChanged(nameof(RecordedRadioEffects));
            HeadsetLevel = audio.GetProperty(nameof(HeadsetLevel)).GetInt32(); ExternalLevel = audio.GetProperty(nameof(ExternalLevel)).GetInt32(); NotifyLevel = audio.GetProperty(nameof(NotifyLevel)).GetInt32();
            VoiceLanguage = settings.GetProperty("DefaultLanguage").GetString() ?? "EN";
            AudioInhibit = settings.GetProperty("AutoAudioInhibit").GetBoolean(); MissionVolumes = settings.GetProperty("UseMissionVolumes").GetBoolean();
            RadioQuality = radio.GetProperty("Quality").GetString()!; RadioBeep = radio.GetProperty("Beep").GetString()!; RadioNoise = radio.GetProperty("NoiseLevel").GetInt32(); BeepLevel = radio.GetProperty(nameof(BeepLevel)).GetInt32(); RadioTail = radio.GetProperty("Tail").GetBoolean();
            CrewRadioNoise = radio.TryGetProperty("RadioNoiseLevel", out var crewNoise) ? crewNoise.GetInt32() : CrewRadioNoise;
            ExtRadioNoise = radio.TryGetProperty("ExtRadioNoiseLevel", out var extNoise) ? extNoise.GetInt32() : ExtRadioNoise;
            ExtRadioQuality = radio.TryGetProperty("ExtQuality", out var extQuality) ? extQuality.GetString() ?? RadioQuality : RadioQuality;
            ExtRadioBeep = radio.TryGetProperty("ExtBeep", out var extBeep) ? extBeep.GetString() ?? "Double beep" : "Double beep";
            ExtBeepLevel = radio.TryGetProperty(nameof(ExtBeepLevel), out var extLevel) ? extLevel.GetInt32() : BeepLevel;
            ExtRadioTail = radio.TryGetProperty("ExtTail", out var extTail) ? extTail.GetBoolean() : RadioTail;
            AmbientOn = radio.TryGetProperty(nameof(AmbientOn), out var ambOn) ? ambOn.GetBoolean() : AmbientOn; AmbientLevel = radio.TryGetProperty(nameof(AmbientLevel), out var ambLv) ? ambLv.GetInt32() : AmbientLevel;
            Variety = settings.GetProperty(nameof(Variety)).GetString()!;
            LoadAdvancedSettings(settings);
            CustomCallSign = settings.GetProperty("CallSignMode").GetString() == "custom";
            CallSign = settings.GetProperty(nameof(CallSign)).GetString() ?? string.Empty;
            OnPropertiesChanged(nameof(CustomCallSign), nameof(CallSign), nameof(RecordedPackSummary), nameof(SyntheticPackSummary));
            foreach (var name in new[] { nameof(RecordedVolume), nameof(SyntheticVolume), nameof(HeadsetLevel), nameof(ExternalLevel), nameof(NotifyLevel), nameof(AudioInhibit), nameof(MissionVolumes), nameof(RadioQuality), nameof(RadioBeep), nameof(RadioNoise), nameof(BeepLevel), nameof(RadioTail), nameof(AmbientOn), nameof(AmbientLevel), nameof(Variety) }) OnPropertyChanged(name);
            BuildActors();
            OnPropertiesChanged(nameof(AudioAvailabilityHint), nameof(HasMatchingVoiceLanguage), nameof(AudioEditsHint));
            OnPropertiesChanged(SetupViewProperties);
            RefreshCommands();
        }
        finally { _loading = false; }
        CaptureAudioDraft();
    }

    private CompanionChoice? FindTextPack(string? name) => TextPacks.FirstOrDefault(pack => pack.Id.Equals(name, StringComparison.OrdinalIgnoreCase));

    // The five crews of the synthetic voices: names, call sign and voices of each one; the mission (L:CREW_PROFILE) or these buttons choose the live one.
    public const int CrewProfileCount = 5;
    private int _crewProfile = 1;
    public int CrewProfile => _crewProfile;
    public bool CrewProfile1 => _crewProfile == 1;
    public bool CrewProfile2 => _crewProfile == 2;
    public bool CrewProfile3 => _crewProfile == 3;
    public bool CrewProfile4 => _crewProfile == 4;
    public bool CrewProfile5 => _crewProfile == 5;
    public string ManageVoicesCrewText => T("C.Crew.Of", _crewProfile);
    public string ManageVoicesSuffix => IsRecordedMode ? string.Empty : ManageVoicesCrewText;
    public ICommand SelectCrewProfileCommand { get; private set; } = null!;
    private async Task SelectCrewProfileAsync(string? number)
    {
        if (!int.TryParse(number, out var index) || index < 1 || index > CrewProfileCount || index == _crewProfile) return;
        if (!TryLeaveAudioEdits()) return;
        await RunDisconnectedAsync(() => ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            ApplySnapshot(await _runtime!.RequestAsync("crew-profile", new { Index = index }).ConfigureAwait(true), true);
        })).ConfigureAwait(true);
    }

    private void BuildActors()
    {
        if (_snapshot.ValueKind != JsonValueKind.Object) return;
        Actors.Clear();
        var names = _snapshot.GetProperty(nameof(Actors)).EnumerateArray().ToArray();
        var settings = _snapshot.GetProperty("Settings").GetProperty(nameof(Languages));
        if (!settings.TryGetProperty(VoiceLanguage, out var language)) return;
        var rows = language.GetProperty(nameof(Actors)).EnumerateArray().ToArray();
        for (var index = 0; index < names.Length; index++)
        {
            var row = new ActorVoiceViewModel(index + 1, T("C.Actor." + (index + 1))) { Voice = Voices.FirstOrDefault(v => v.Id == rows[index].GetProperty("Voice").GetString()) ?? Voices.First(), Speed = rows[index].GetProperty("Speed").GetDouble() };
            row.Random = rows[index].TryGetProperty("Random", out var random) && random.GetBoolean();
            if (rows[index].TryGetProperty("Pool", out var pool) && pool.ValueKind == JsonValueKind.Array)
                row.Pool = pool.EnumerateArray().Select(item => item.GetString()!).ToArray();
            ReadCrewName(row);
            Actors.Add(row);
        }
    }
    private void BuildRecordedSounds()
    {
        var selectedId = RecordedSound?.Id;
        RecordedSounds.Clear();
        RecordedSound = null;
        RecordedDiagnostics = string.Empty;
        OnPropertiesChanged(nameof(RecordedDiagnostics), nameof(DiagnosticText));
        if (_snapshot.ValueKind != JsonValueKind.Object) return;
        if (_snapshot.TryGetProperty("RecordedDiscoveryWarnings", out var warnings))
            RecordedDiagnostics = string.Join(Environment.NewLine, warnings.EnumerateArray().Select(p => p.GetString()));
        OnPropertiesChanged(nameof(RecordedDiagnostics), nameof(DiagnosticText));
        if (RecordedPack is null) return;
        var muted = _snapshot.GetProperty("Preferences").GetProperty("RecordedMuted").EnumerateArray().Select(p => p.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in _snapshot.GetProperty(nameof(RecordedPacks)).EnumerateArray())
        {
            if (pack.GetProperty("File").GetString() != RecordedPack.Id) continue;
            foreach (var sound in pack.GetProperty("Sounds").EnumerateArray())
            {
                var variable = sound.GetProperty("Variable").GetString()!;
                var variants = sound.GetProperty("Variants").GetInt32();
                var detail = T("C.Recorded.Variants", variants) + " · " + T("C.Recorded.Channel." + sound.GetProperty("Channel").GetString()) + Environment.NewLine
                    + sound.GetProperty("DeclaredFiles").GetString();
                var problems = string.Join(Environment.NewLine, sound.GetProperty("Problems").EnumerateArray().Select(p => p.GetString()));
                if (problems.Length > 0) detail += Environment.NewLine + problems;
                var row = new RecordedSoundViewModel(sound.GetProperty("Id").GetInt32(), variable, variants, !muted.Contains(variable), detail,
                    sound.GetProperty("Channel").GetString() ?? string.Empty, sound.GetProperty("DeclaredFiles").GetString() ?? string.Empty, problems);
                row.PropertyChanged += RecordedSoundChanged;
                RecordedSounds.Add(row);
            }
            RecordedSound = RecordedSounds.FirstOrDefault(s => s.Id == selectedId) ?? RecordedSounds.FirstOrDefault();
            break;
        }
    }

    private void RecordedSoundChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_updatingRecordedSounds || args.PropertyName != nameof(RecordedSoundViewModel.Enabled) || sender is not RecordedSoundViewModel changed) return;
        _updatingRecordedSounds = true;
        try
        {
            // Simulator muting is per variable, including every row sharing that counter.
            foreach (var row in RecordedSounds.Where(s => s.Variable.Equals(changed.Variable, StringComparison.OrdinalIgnoreCase))) row.Enabled = changed.Enabled;
        }
        finally { _updatingRecordedSounds = false; }
    }

    // Registration stores paths, never copies or removes pack content.
    public Task RegisterRecordedPathsAsync(IEnumerable<string> paths)
    {
        if (!CanEditAudio || !IsRecordedMode) return Task.CompletedTask;
        return RecordedLibraryActionAsync("recorded-register", new { Paths = paths.ToArray() });
    }

    private async Task RegisterRecordedAsync()
    {
        var picker = new OpenFileDialog { Filter = "Recorded SoundList (*.xml)|*.xml", Multiselect = true, Title = T("C.Recorded.Add"), InitialDirectory = FilePickerLocations.Shared.InitialDirectory("recorded", RecordedPack?.Id) };
        if (picker.ShowDialog() == true)
        {
            FilePickerLocations.Shared.RememberFile("recorded", picker.FileName);
            await RegisterRecordedPathsAsync(picker.FileNames).ConfigureAwait(true);
        }
    }

    private async Task ForgetRecordedAsync()
    {
        if (RecordedPack is null || !_dialogs.Confirm(AppEdition.ProductName, T("C.Recorded.RemoveConfirm", RecordedPack.Name))) return;
        await RecordedLibraryActionAsync("recorded-forget", new { Path = RecordedPack.Id }).ConfigureAwait(true);
    }

    private Task RecordedLibraryActionAsync(string command, object? payload = null) => !TryLeaveAudioEdits() ? Task.CompletedTask : ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        _ = await _runtime!.RequestAsync("configure", Configuration()).ConfigureAwait(true);
        ApplySnapshot(await _runtime.RequestAsync(command, payload).ConfigureAwait(true), true);
        Status = T("C.Recorded.LibraryUpdated");
        Detail = RecordedDiagnostics;
    });

    public Task ImportTextPackAsync(string path) => ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        var replace = _dialogs.Confirm(AppEdition.ProductName, T("C.Pack.ImportConfirm", Path.GetFileName(path)));
        if (!replace) return;
        ApplySnapshot(await _runtime!.RequestAsync("import-pack", new { Path = path, Replace = true }).ConfigureAwait(true), true);
    });
    private async Task ImportPackAsync()
    {
        if (!TryLeaveAudioEdits()) return;
        var picker = new OpenFileDialog { Filter = "Voice pack (*.xml)|*.xml", Title = T("C.Pack.Import"), InitialDirectory = FilePickerLocations.Shared.InitialDirectory("synthetic") };
        if (picker.ShowDialog() == true)
        {
            FilePickerLocations.Shared.RememberFile("synthetic", picker.FileName);
            await ImportTextPackAsync(picker.FileName).ConfigureAwait(true);
        }
    }
    private Task LoadCatalogAsync() => ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        var catalog = await _runtime!.RequestAsync("catalog").ConfigureAwait(true);
        var selectedKey = CatalogVoice?.Id;
        var languageFilter = CatalogLanguage;
        var qualityFilter = CatalogQuality;
        CatalogVoice = null;
        CatalogVoices.Clear();
        foreach (var item in catalog.EnumerateArray())
        {
            var gender = item.TryGetProperty("Gender", out var g) ? g.GetString() : null;
            var genderPart = !string.IsNullOrEmpty(gender) ? " · " + gender : "";
            CatalogVoices.Add(new CompanionChoice(item.GetProperty("Key").GetString()!, item.GetProperty("LangCode").GetString() + " · " + item.GetProperty("Name").GetString() + " · " + item.GetProperty("Quality").GetString() + genderPart, (item.GetProperty("OnnxSize").GetInt64() / 1048576) + " MB · " + item.GetProperty("Source").GetString() + " · " + item.GetProperty("License").GetString() + " · " + item.GetProperty("Note").GetString(), item.GetProperty("LangCode").GetString() ?? string.Empty, item.GetProperty("Quality").GetString() ?? string.Empty, item.GetProperty("Installed").GetBoolean()) { PreviewKey = item.TryGetProperty("PreviewKey", out var preview) ? preview.GetString() : null });
        }
        CatalogLanguages.Clear(); CatalogLanguages.Add(string.Empty);
        foreach (var language in CatalogVoices.Select(voice => voice.Family).Distinct().Order()) CatalogLanguages.Add(language);
        CatalogQualities.Clear(); CatalogQualities.Add(string.Empty);
        foreach (var quality in CatalogVoices.Select(voice => voice.Quality).Distinct().Order()) CatalogQualities.Add(quality);
        CatalogLanguage = CatalogLanguages.Contains(languageFilter) ? languageFilter : string.Empty;
        CatalogQuality = CatalogQualities.Contains(qualityFilter) ? qualityFilter : string.Empty;
        CatalogVoice = FilteredCatalogVoices.Cast<CompanionChoice>().FirstOrDefault(v => v.Id == selectedKey);
    });
    // The list takes several voices at once; the click on Download is the confirmation, so nothing is asked again.
    private List<CompanionChoice> _catalogSelection = [];
    public void SetCatalogSelection(IEnumerable<CompanionChoice> items) { _catalogSelection = items.ToList(); RefreshCommands(); }
    private List<CompanionChoice> VoicesToInstall()
    {
        var chosen = _catalogSelection.Count > 0 ? _catalogSelection : CatalogVoice is null ? [] : [CatalogVoice];
        return chosen.Where(voice => !voice.Installed && FilteredCatalogVoices.Contains(voice)).DistinctBy(voice => voice.Id).ToList();
    }
    private async Task InstallVoiceAsync()
    {
        if (!TryLeaveAudioEdits()) return;
        var selected = VoicesToInstall();
        if (selected.Count == 0) return;
        await ExecuteAsync(async () =>
        {
            var done = 0;
            foreach (var voice in selected)
            {
                var number = done + 1;
                Detail = T("C.Voice.DownloadingOne", number, selected.Count, voice.Name);
                var state = await _runtime!.RequestAsync("install-voice", new { Key = voice.Id }, new Progress<RuntimeProgress>(p => { Progress = p.Percent; Detail = T("C.Voice.DownloadingOne", number, selected.Count, voice.Name) + " - " + p.Message; })).ConfigureAwait(true);
                ApplySnapshot(state, true);
                MarkCatalogVoiceInstalled(voice);
                done++;
            }
            Status = T("C.Voice.DownloadedMany", done);
        }).ConfigureAwait(true);
    }
    private async Task RemoveVoiceAsync()
    {
        if (!TryLeaveAudioEdits() || CatalogVoice is not { Installed: true } selected ||
            !_dialogs.Confirm(AppEdition.ProductName, T("C.Voice.RemoveConfirm", CatalogVoice.Name))) return;
        await ExecuteAsync(async () =>
        {
            ApplySnapshot(await _runtime!.RequestAsync("remove-voice", new { Key = selected.Id }), true);
            selected.MarkInstalled(false);
            RefreshCatalogFilter(); RefreshCommands();
        });
    }
    internal void MarkCatalogVoiceInstalled(CompanionChoice selected)
    {
        if (CatalogVoices.Contains(selected)) selected.MarkInstalled();
        RefreshCatalogFilter();
        RefreshCommands();
    }
    // A first setup that leaves the voices to the user starts with every actor on the same voice, so no actor is left without one; the user changes them afterwards.
    private async Task AssignSameVoiceToEmptyActorsAsync()
    {
        if (Actors.Count == 0 || Actors.Any(actor => actor.Voice is { Id.Length: > 0 })) return;
        var voice = Voices.FirstOrDefault(candidate => candidate.Id.Length > 0 && IsVoiceOfLanguage(candidate));
        if (voice is null) return;
        foreach (var actor in Actors) actor.Voice = voice;
        await RunDisconnectedAsync(SaveAudioAsync).ConfigureAwait(true);
        // The five crews start equal (crew 1 is the live one); the user changes them afterwards.
        await ExecuteAsync(async () => ApplySnapshot(await _runtime!.RequestAsync("crew-profile", new { Fill = true }).ConfigureAwait(true), true)).ConfigureAwait(true);
    }
    private async Task ApplyRecommendedAsync()
    {
        if (!TryLeaveAudioEdits()) return;
        long bytes = 0;
        var ready = false;
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var plan = await _runtime!.RequestAsync("profile-plan").ConfigureAwait(true);
            bytes = plan.GetProperty("Bytes").GetInt64();
            var drive = new DriveInfo(Path.GetPathRoot(StoragePath)!);
            if (drive.AvailableFreeSpace < bytes * 2 + 128L * 1024 * 1024) throw new IOException(T("C.Storage.Insufficient"));
            ready = true;
        }).ConfigureAwait(true);
        if (!ready) return;
        // Nothing to download (voices already present): asking to confirm "0 MB" is noise, so the profile is applied directly.
        if (bytes > 0 && !_dialogs.Confirm(AppEdition.ProductName, T("C.Profile.DownloadConfirm", (bytes + 1048575) / 1048576))) return;
        await ExecuteAsync(async () => ApplySnapshot(await _runtime!.RequestAsync("profile-install", progress: new Progress<RuntimeProgress>(p => { Progress = p.Percent; Detail = p.Message; })).ConfigureAwait(true), true)).ConfigureAwait(true);
    }
    private async Task ExportProfileAsync()
    {
        var picker = new SaveFileDialog { Filter = "Settings profile (*.json)|*.json", FileName = "RE-voice-profile.json", Title = T("C.Profile.Export"), InitialDirectory = FilePickerLocations.Shared.InitialDirectory("profiles") };
        if (picker.ShowDialog() != true) return;
        FilePickerLocations.Shared.RememberFile("profiles", picker.FileName);
        await ExecuteAsync(async () => { await EnsureRuntimeAsync().ConfigureAwait(true); var profile = await _runtime!.RequestAsync("profile-export").ConfigureAwait(true); await File.WriteAllTextAsync(picker.FileName, profile.GetString()!).ConfigureAwait(true); }).ConfigureAwait(true);
    }
    private async Task ImportProfileAsync()
    {
        if (!TryLeaveAudioEdits()) return;
        var picker = new OpenFileDialog { Filter = "Settings profile (*.json)|*.json", Title = T("C.Profile.Import"), InitialDirectory = FilePickerLocations.Shared.InitialDirectory("profiles") };
        if (picker.ShowDialog() != true) return;
        FilePickerLocations.Shared.RememberFile("profiles", picker.FileName);
        await ExecuteAsync(async () =>
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var json = await File.ReadAllTextAsync(picker.FileName).ConfigureAwait(true);
            var inspected = await _runtime!.RequestAsync("profile-inspect", new { Json = json }).ConfigureAwait(true);
            // The shared settings and each crew in the file are offered apart; a crew already customized on this PC starts unticked.
            var choices = new List<DialogChoice> { new("common", T("C.Profile.ImportCommon"), T("C.Profile.ImportCommonHint"), true) };
            foreach (var row in inspected.EnumerateArray())
            {
                if (!row.GetProperty("InFile").GetBoolean()) continue;
                var slot = row.GetProperty("Slot").GetInt32();
                var customized = row.GetProperty("Customized").GetBoolean();
                var incoming = row.GetProperty("Incoming").GetString() ?? string.Empty;
                var current = row.GetProperty("Current").GetString() ?? string.Empty;
                var detail = T("C.Profile.ImportIn", incoming.Length > 0 ? incoming : T("C.Profile.ImportEmpty"))
                    + (customized ? Environment.NewLine + T("C.Profile.ImportKept", current.Length > 0 ? current : T("C.Profile.ImportEmpty")) : string.Empty);
                choices.Add(new DialogChoice("crew" + slot, T("C.Profile.ImportCrew", slot), detail, !customized, customized));
            }
            var picked = _dialogs.Choose(T("C.Profile.Import"), T("C.Profile.ImportConfirm"), choices);
            if (picked is null || picked.Count == 0) return;
            var slots = picked.Where(id => id.StartsWith("crew", StringComparison.Ordinal)).Select(id => int.Parse(id[4..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            ApplySnapshot(await _runtime!.RequestAsync("profile-import", new { Json = json, Slots = slots, Common = picked.Contains("common") }).ConfigureAwait(true), true);
        }).ConfigureAwait(true);
    }
    // A fresh installation starts with the published mission already downloaded and verified: the user only continues.
    private string? _installerPreload;
    public string? TakeInstallerPreload() => _installerPreload;
    private async Task<MissionDownloadCache?> DownloadMissionForInstallAsync()
    {
        MissionUpdateInfo? published = null;
        using var cancellation = new CancellationTokenSource();
        await ExecuteAsync(async () => published = await _missionUpdates.CheckAsync(cancellation.Token).ConfigureAwait(true)).ConfigureAwait(true);
        if (published is null) return null; // offline: the installer still opens and takes files by hand
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Install.MissionConfirm", published.Version.Display))) return null;
        MissionDownloadCache? cache = null;
        var ready = false;
        await ExecuteAsync(async () =>
        {
            cache = MissionDownloadCache.Create(CommunityPath, published.Size, DataStoragePath);
            var progress = new Progress<ApplicationUpdateProgress>(p => { Progress = p.Percent; Detail = $"{p.BytesReceived:N0} / {p.TotalBytes:N0}"; });
            await _missionUpdates.DownloadAsync(published, cache.FilePath, progress, cancellation.Token).ConfigureAwait(true);
            ready = true;
        }).ConfigureAwait(true);
        if (ready) return cache;
        cache?.Dispose(); ReportFailureIfAny();
        return null;
    }

    /// <summary>The package list the installer session shows (voice packs apart from the mission packages).</summary>
    public PackageScope RequestedScope { get; private set; } = PackageScope.All;

    private async Task OpenInstallerAsync(InstallerMode mode, PackageScope scope = PackageScope.All)
    {
        MissionDownloadCache? preload = null;
        string? packagePreload = null;
        // Coming back lands where the user was, not on the mission page.
        var cameFromOptions = IsOptionsPage && _optionsPage is "Audio" or "Voices";
        var cameFrom = Section;
        RequestedScope = scope;
        try
        {
            if (mode == InstallerMode.FullInstallation && scope != PackageScope.Voices && HasCommunity && !_engine.DetectAndrewPackage(CommunityPath).Installed)
            {
                preload = await DownloadMissionForInstallAsync().ConfigureAwait(true);
                if (preload is not null && BasepackInstallDownload is not null)
                {
                    var downloaded = false; var completed = false;
                    await ExecuteAsync(async () =>
                    {
                        var progress = new Progress<InstallerProgress>(value => { Progress = value.OverallPercent; Detail = value.Detail; });
                        downloaded = await RunBasepackOperationAsync(token => BasepackInstallDownload(preload.FilePath, preload.PackageArchivePath, progress, token)).ConfigureAwait(true);
                        completed = true;
                        if (!downloaded) Status = T("C.Sounds.NoSource");
                    }).ConfigureAwait(true);
                    if (!completed) return;
                    if (downloaded) { preload.RegisterPackageArchive(); packagePreload = preload.PackageArchivePath; }
                    else if (StatusColor == "#F01B3B") { ReportFailureIfAny(); return; }
                }
            }
            _installerPreload = packagePreload ?? preload?.FilePath;
            SetupWork(1, "C.Setup.Work.Install");
            if (InstallerRequested is not null) await InstallerRequested(mode).ConfigureAwait(true);
        }
        finally { _installerPreload = null; preload?.Dispose(); }
        if (_disposed) return;
        Status = T("C.Upd.Refreshing");
        SetupWork(2, "C.Setup.Work.Inventory");
        await RefreshInventoryAsync().ConfigureAwait(true);
        if (!_inventoryReady) { Section = "Community"; return; }
        // The mission and the Basepack are in place: the custom script must be there too (fetched if missing, offered if newer).
        SetupWork(3, "C.Setup.Work.Script");
        if (HasCommunity && _engine.DetectAndrewPackage(CommunityPath).Installed) await CheckTrainScriptAsync(true).ConfigureAwait(true);
        // The sound.xml entries are offered right after the files were copied, so the user decides once, in context.
        SetupWork(4, "C.Setup.Work.Sound");
        if (HasCommunity) await CheckSoundIntegrationAsync(true).ConfigureAwait(true);

        SetupWork(5, "C.Setup.Work.Scan");
        if (IsRecordedMode) await RefreshPendingMappingsAsync().ConfigureAwait(true);
        if (_runtime is { IsStarted: true }) await ExecuteAsync(async () => ApplySnapshot(await _runtime.RequestAsync("scan", new { CommunityPath }).ConfigureAwait(true), true)).ConfigureAwait(true);
        if (_setupActive && _installerAbandoned)
        {
            _setupActive = false; _installerAbandoned = false;
            if (_settings.SetupCompleted != _setupWasCompleted) { _settings.SetupCompleted = _setupWasCompleted; _store.Save(_settings); }
            SetupStep = SetupLastStep; Section = "Setup";
            return;
        }
        if (_setupActive)
        {
            await SetupInstallSpeechEngineAsync().ConfigureAwait(true);
            _setupActive = false;

            Section = HasCommunity ? "Home" : "Community";
            if (HasCommunity)
            {
                var missionReady = _engine.DetectAndrewPackage(CommunityPath).Installed;
                // One click ends with the recommended voices and settings (one size confirmation); advanced hands over to the audio customization.
                if (AppHandlesMissionAudio && IsSyntheticMode && missionReady)
                {
                    SetupWork(7, "C.Setup.Work.Voices");
                    if (!SetupAdvanced) await ApplyRecommendedAsync().ConfigureAwait(true);
                    else { await AssignSameVoiceToEmptyActorsAsync().ConfigureAwait(true); await ShowOptionsAsync("Voices").ConfigureAwait(true); return; }
                }
                await TryAutoConnectAsync().ConfigureAwait(true);
            }
            return;
        }
        if (mode == InstallerMode.AndrewUpdateOnly && HasCommunity) { await ShowOptionsAsync("MissionUpdate").ConfigureAwait(true); return; }
        if (HasCommunity && cameFromOptions) { await ShowOptionsAsync(_optionsPage).ConfigureAwait(true); return; }
        Section = HasCommunity ? cameFrom is "Home" or "Mission" or "Audio" ? cameFrom : "Mission" : "Community";
    }
    private async Task MaintainAsync()
    {
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Tools.MaintainConfirm", CommunityPath)))
        {
            Status = T("Status.Cancelled");
            return;
        }
        await ExecuteAsync(async () =>
        {
            var progress = new Progress<InstallerProgress>(p => { Progress = p.OverallPercent; Detail = p.Detail; });
            var count = await _engine.RefreshMissionFilesAsync(CommunityPath, progress, CancellationToken.None).ConfigureAwait(true);
            await ReadInventoryAsync().ConfigureAwait(true);
            Status = T("C.Tools.Refreshed", count);
        }).ConfigureAwait(true);
    }
    private async Task UpdateH145Async()
    {
        var current = _engine.DetectH145(CommunityPath);
        if (!current.Installed) return;
        var sources = InstallerEngine.GetH145UpdateSourceUrls(current);
        var operation = current.IsVersion500OrLater ? T("C.New.H145LayoutOnly") :
            current.ActionPackInstalled ? T("C.New.H145Both") : T("C.New.H145BaseOnly");
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.New.H145Confirm", operation, CommunityPath, string.Join(Environment.NewLine, sources))))
        { Status = T("Status.Cancelled"); return; }
        await ExecuteAsync(async () =>
        {
        using var cancel = new CancellationTokenSource();
        _helicopterCancellation = cancel;
        OnPropertyChanged(nameof(IsUpdatingH145)); RefreshCommands();
        try
        {
            // Release runtime handles before touching aircraft package files.
            if (_runtime is not null) { await _runtime.DisposeAsync().ConfigureAwait(true); _runtime = null; _poll.Stop(); }
            var progress = new Progress<InstallerProgress>(p => { Progress = p.OverallPercent; Detail = p.Detail; });
            _ = await Task.Run(() => _engine.UpdateH145Async(CommunityPath, progress, cancel.Token)).ConfigureAwait(true);
            await ReadInventoryAsync().ConfigureAwait(true);
            Status = T("C.New.H145Done");
        }
        finally { _helicopterCancellation = null; OnPropertyChanged(nameof(IsUpdatingH145)); RefreshCommands(); }
        }).ConfigureAwait(true);
    }

    private void BrowseWork()
    {
        var path = _folders.PickFolder(WorkPath, T("C.Work.Select"));
        if (path is null) return;
        WorkPath = path; RefreshWorkFolders();
        // A folder the program will not read or clean (not named work, or behind a link) is said so now, not later as "not found" on every row.
        if (CompanionWorkFolderService.Reject(path) is { Length: > 0 } reason) { Status = T("C.Work.Rejected", reason); StatusColor = "#E2BD7D"; Detail = Status; }
    }
    private async Task BrowseStorageAsync()
    {
        var path = _folders.PickFolder(StoragePath, T("C.Storage.Title"));
        if (path is null) return;
        await ExecuteAsync(() => ChangeStorageAsync(Path.Combine(path, "RandomEverywhereCompanionAudio"))).ConfigureAwait(true);
    }
    // Changing storage is explicit and non-destructive. Preserve the old root for recovery.
    internal async Task ChangeStorageAsync(string candidate)
    {
        if (!TryLeaveAudioEdits()) return;
        candidate = CompanionStoragePaths.ValidateRoot(candidate, CommunityPath);
        var previous = StoragePath;
        if (candidate.Equals(previous.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        if (!_dialogs.Confirm(T("C.Storage.Title"), T("C.Storage.ChangeConfirm", previous, candidate))) return;
        if (RandomEverywhereInstaller.Infrastructure.WorldData.WorldDataService.HasPendingRecovery(Path.Combine(previous, "WorldData")))
            throw new IOException(T("C.Data.Recovery", Path.Combine(previous, "WorldData", "recovery")));
        if (_runtime is not null) { await _runtime.DisposeAsync().ConfigureAwait(true); _runtime = null; }
        StopCatalogPreview(); _poll.Stop();
        using var migrationCancellation = new CancellationTokenSource();
        _dataMigrationCancellation = migrationCancellation;
        OnPropertyChanged(nameof(IsDataMigrationActive)); RefreshCommands();
        DataMigrationResult migration;
        try
        {
            Status = T("C.Data.Copying");
            _dataMigrationCopy = Task.Run(() => VerifiedDataMigration.CopyAudio(previous, candidate, migrationCancellation.Token,
                allowMissingSource: string.IsNullOrWhiteSpace(_settings.AudioStoragePath)), migrationCancellation.Token);
            migration = await _dataMigrationCopy.ConfigureAwait(true);
            migrationCancellation.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
        }
        finally { _dataMigrationCancellation = null; OnPropertyChanged(nameof(IsDataMigrationActive)); RefreshCommands(); }
        var savedPath = _settings.AudioStoragePath;
        var savedHistory = _settings.PreviousAudioStoragePaths ?? [];
        _settings.PreviousAudioStoragePaths = savedHistory.Append(previous).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _settings.AudioStoragePath = candidate;
        try { _store.Save(_settings); }
        catch { _settings.AudioStoragePath = savedPath; _settings.PreviousAudioStoragePaths = savedHistory; throw; }
        _snapshot = default;
        RecordedPacks.Clear(); Voices.Clear(); TextPacks.Clear(); CatalogVoices.Clear(); CatalogVoice = null;
        OnPropertiesChanged(nameof(StoragePath), nameof(StorageWarning), nameof(HasStorageWarning), nameof(PreviousStoragePaths), nameof(HasPreviousStorage));
        Status = T("C.Storage.Changed");
        Detail = T("C.Data.Summary", migration.Copied, migration.Reused, previous, candidate) + Environment.NewLine + migration.JournalPath;
        _dialogs.ShowInformation(T("C.Storage.Title"), Detail);
    }
    private async Task ImportSimConnectAsync()
    {
        var picker = new OpenFileDialog { Filter = "SimConnect.dll|SimConnect.dll", Title = T("C.Settings.SimConnect"), InitialDirectory = FilePickerLocations.Shared.InitialDirectory("simconnect", StoragePath) };
        if (picker.ShowDialog() != true) return;
        FilePickerLocations.Shared.RememberFile("simconnect", picker.FileName);
        await ExecuteAsync(async () =>
        {
            if (!Path.GetFileName(picker.FileName).Equals("SimConnect.dll", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Select SimConnect.dll from the MSFS SDK.");
            CompanionStoragePaths.Prepare(StoragePath, CommunityPath);
            var target = CompanionStoragePaths.ManagedPath(StoragePath, "SimConnect.dll");
            if (Path.GetFullPath(picker.FileName).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
            await using var input = File.OpenRead(picker.FileName);
            var temporary = CompanionStoragePaths.ManagedPath(StoragePath, "SimConnect.dll.new");
            await using (var output = File.Create(temporary)) await input.CopyToAsync(output).ConfigureAwait(true);
            File.Move(temporary, target, overwrite: true);
        }).ConfigureAwait(true);
    }
    private void SetSimulator(SimulatorType simulator)
    {
        if (IsBusy || (_pendingSimulator ?? _settings.Simulator) == simulator) return;
        // Simulator choice is provisional until a Community folder is accepted.
        _pendingSimulator = simulator;
        OnPropertiesChanged(nameof(IsMsfs2020), nameof(IsMsfs2024), nameof(SimulatorName));
        RefreshCommands();
    }
    private static void OpenFolder(string path) { if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
    private Task CheckAppUpdateAsync() => ExecuteAsync(async () =>
    {
        void Mirror(object? sender, PropertyChangedEventArgs args)
        {
            Status = _installer.StatusMessage; Detail = _installer.StatusDetail;
            Progress = _installer.ProgressValue; StatusColor = _installer.StatusMessageColor;
        }
        _installer.PropertyChanged += Mirror;
        try { await _installer.CheckForUpdatesAsync().ConfigureAwait(true); }
        finally { _installer.PropertyChanged -= Mirror; Mirror(null, new PropertyChangedEventArgs(null)); }
    });
    private void CultureChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(CrewPresetStatus));
        L.Refresh(); OnPropertyChanged(nameof(SectionTitle));
        RefreshRecoveryPresentation();
        OnPropertiesChanged(nameof(StartupAction), nameof(StartupOn), nameof(StartupStatus));
        RefreshAudioSession();
        OnPropertyChanged(nameof(StorageWarning));
        RefreshMissionUpdatePresentation();
        RelocalizeWorld();
        RelocalizeSpeech();
        RelocalizeHome();
        RelocalizeRings();
        OnPropertyChanged(nameof(RecordedMuteLabel));
        OnPropertiesChanged(nameof(RecordedPackSummary), nameof(SyntheticPackSummary), nameof(CommunitySummary), nameof(H145ActionHint), nameof(H145RequirementText), nameof(MissionVersionLabel), nameof(PageTitle));
        foreach (var actor in Actors) { actor.Name = T("C.Actor." + actor.Actor); actor.PreviewStatus = string.Empty; }
        // Relocalize existing objects; rebuilding a snapshot would discard pending edits.
        foreach (var device in Devices.Where(item => item.Id.Length == 0)) device.RefreshText(T("C.Audio.DefaultDevice"));
        // Issue 154 C11: the closed box of a ComboBox keeps the text it had when the choice was made; selecting the same entry again makes it read the new name.
        if (HeadsetDevice is { Id.Length: 0 } headset) { HeadsetDevice = null; HeadsetDevice = headset; }
        if (ExternalDevice is { Id.Length: 0 } external) { ExternalDevice = null; ExternalDevice = external; }
        if (RecordedDevice is { Id.Length: 0 } recorded) { RecordedDevice = null; RecordedDevice = recorded; }
        foreach (var voice in Voices.Where(item => item.Id.Length == 0)) voice.RefreshText(T("C.Voice.Automatic"));
        foreach (var sound in RecordedSounds) sound.RefreshText(_localization);
        if (_snapshot.ValueKind == JsonValueKind.Object && _snapshot.TryGetProperty(nameof(RecordedPacks), out var packs))
        {
            foreach (var pack in packs.EnumerateArray())
            {
                var item = RecordedPacks.FirstOrDefault(candidate => candidate.Id == pack.GetProperty("File").GetString());
                item?.RefreshText(item.Name, PackDetail(pack));
            }
        }
        OnPropertiesChanged(nameof(AudioEditsHint), nameof(AudioAvailabilityHint), nameof(DiagnosticText), nameof(DiagnosticLevels), nameof(AudioEditsStatus), nameof(WorkFolderDisplay));
        OnPropertiesChanged(nameof(SimulatorConnectionStatus), nameof(ConnectionActionHint), nameof(AudioModeName), nameof(SelectedPackName));
        // Report 154 C01/C10: texts built in code with T(...) stay in the old language unless their change is raised here.
        OnPropertiesChanged(nameof(ManageVoicesCrewText), nameof(ManageVoicesSuffix), nameof(MissionAudioNote), nameof(CallSignState), nameof(RecordedPackStatus), nameof(HomeSoundStatus), nameof(AudioSessionStatus), nameof(SetupStepTitle), nameof(SetupStepText), nameof(SetupProgressText));
        if (!IsBusy && !IsRunning) Status = T("C.Status.Ready");
        for (var index = 0; index < InstalledPackages.Count; index++)
        {
            var item = InstalledPackages[index];
            InstalledPackages[index] = new PackageStatusViewModel(item.Result, T("PackageState." + item.Result.State), T(item.Result.Definition.Required ? "Package.Required" : "Package.Optional"), item.Version, orAboveText: T("C.Pkg.OrAbove"), verificationWarningText: T("Package.VerificationWarning"), verificationDetailText: T("Package.VerificationDetail"), outdatedWarningText: T("Package.Outdated"), outdatedDetailText: T("Package.OutdatedDetail"));
        }
        // Texts built once and kept (old data folders, the sound notice) are built again in the new language.
        OnPropertyChanged(nameof(SoundIntegrationNotice));
        if (_inventoryReady) _ = RefreshLegacyDataAsync();
        // Before the first inventory there is nothing to relocalize by rescanning.
        // A language change must not start a second bootstrap.
        if (_inventoryReady && !IsBusy && !IsRunning) _ = RefreshInventoryAsync();
    }
    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanEditSpeechCalibrationSettings));
        (PreviewActorCommand as AsyncRelayCommandWithParameter<ActorVoiceViewModel>)?.RaiseCanExecuteChanged();
        (PreviewRadioCommand as AsyncRelayCommandWithParameter<string>)?.RaiseCanExecuteChanged();
        RefreshAudioSession();
        OnPropertyChanged(nameof(ConnectionActionHint));
        foreach (var command in GetType().GetProperties().Where(p => typeof(ICommand).IsAssignableFrom(p.PropertyType)).Select(p => p.GetValue(this)))
        {
            // Every command kind, parameterised ones included: the home tiles are parameterised and stayed disabled after startup.
            command?.GetType().GetMethod(nameof(RelayCommand.RaiseCanExecuteChanged), Type.EmptyTypes)?.Invoke(command, null);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        // The log is saved when the application closes.
        try { if (AutoSaveDiagnostics(true, refreshViews: false)) DeleteLogSpills(); } catch (Exception) { }
        StopLogAutoSave();
        _disposed = true; _poll.Stop(); _speechTimer?.Stop(); _latestTimer?.Stop(); _localization.CultureChanged -= CultureChanged;
        _recoveryStatusTimer?.Stop();
        _soundTimer?.Stop(); _soundCancellation.Cancel(); _snapshotTimer?.Stop();
        _initializationCancellation.Cancel();
        _basepackCancellation?.Cancel();
        _dataMigrationCancellation?.Cancel();
        _missionCancellation?.Cancel();
        StopCatalogPreview();
        if (_diagnosticRecovery is not null)
        {
            await _diagnosticRecovery.FlushFinalAsync().ConfigureAwait(false);
            _diagnosticRecovery.Dispose();
        }
        // Discovery observes its own IO faults and checks _disposed before UI work.
        // A slow filesystem read must not extend the bounded recovery shutdown.
        if (_initializationTask is not null) await _initializationTask.ConfigureAwait(false);
        if (_dataMigrationCopy is not null)
        {
            try { await _dataMigrationCopy.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (_soundTask is not null) await _soundTask.ConfigureAwait(false);
        _soundService?.Dispose(); _soundCancellation.Dispose();
        if (_ownsMissionUpdates && _missionUpdates is IDisposable missionService) missionService.Dispose();
        _trainScripts?.Dispose();
        if (_runtime is not null) await _runtime.DisposeAsync().ConfigureAwait(false);
        await RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync().ConfigureAwait(false);
    }
    internal void RequestFatalCancellation()
    {
        _initializationCancellation.Cancel();
        _basepackCancellation?.Cancel();
        _poll.Stop(); _speechTimer?.Stop(); _latestTimer?.Stop();
        _soundTimer?.Stop(); _soundCancellation.Cancel(); _snapshotTimer?.Stop();
        _dataMigrationCancellation?.Cancel();
        _missionCancellation?.Cancel();
        _helicopterCancellation?.Cancel();
        _worldCancellation?.Cancel();
    }
}
