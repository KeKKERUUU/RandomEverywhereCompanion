using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Windows.Data;
using System.Diagnostics;
using System.IO;
using RandomEverywhereInstaller.Infrastructure.Installer;
using System.Windows.Input;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Localization;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// Coordinates localized wizard state and delegates all filesystem work to the engine.
/// </summary>
public sealed record InstallationReviewRow(string Package, string Destination, string Effect);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly ILocalizationService _localization;
    private readonly WizardState _wizard;
    private readonly IFolderPickerService _folderPicker;
    private readonly IUserDialogService _dialogs;
    private readonly IInstallerEngine _engine;
    private readonly bool _ownsEngine;
    private readonly IApplicationUpdateService _applicationUpdates;
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _elapsedTimer;
    private CancellationTokenSource? _operationCancellation;
    private IReadOnlyList<PackageScanResult> _allScanResults = [];
    // An optional addon the user unticked on the download page stays out of the plan; the rows still show every archive that was found.
    private readonly HashSet<string> _unchosenOptional = new(StringComparer.Ordinal), _archiveSeen = new(StringComparer.Ordinal);
    private IReadOnlyList<PackageScanResult> _scanResults => _unchosenOptional.Count == 0 ? _allScanResults : _allScanResults.Where(result => result.Definition.Required || !_unchosenOptional.Contains(result.Definition.Id)).ToArray();
    private IReadOnlyList<PackageScanResult> _communityInventory = [];
    private H145InstallationInfo? _h145;
    private AndrewPackageInfo? _andrewPackage;
    private AndrewUpdateInspection? _andrewUpdate;
    private LanguageOptionViewModel? _selectedLanguage;
    private string _communityPath = string.Empty;
    private SimulatorType _selectedSimulator = SimulatorType.Msfs2024;
    private string _statusMessage;
    private string _statusDetail;
    private string _statusMessageColor = "#F3F7FA";
    private string _elapsedTime = "00:00:00";
    private string _completedSummary = string.Empty;
    private double _progressValue;
    private bool _isBusy;
    private bool _isProgressIndeterminate;
    private bool _completedWithWarnings;
    public bool IsProgressIndeterminate { get => _isProgressIndeterminate; private set => SetProperty(ref _isProgressIndeterminate, value); }
    public string CompletedSummaryColor => _completedWithWarnings ? "#F3BF5B" : "#38D985";
    private bool _allowMissingRequired;
    private bool _inputsScanned;
    private bool _reviewReady;
    private int _inputRevision;
    private int _operationRevision;
    private InstallerMode _installerMode = InstallerMode.FullInstallation;

    public MainWindowViewModel(
        ILocalizationService localization,
        WizardState wizard,
        IFolderPickerService folderPicker,
        IUserDialogService dialogs,
        IInstallerEngine engine,
        IApplicationUpdateService applicationUpdates,
        bool ownsEngine = true)
    {
        _localization = localization;
        _wizard = wizard;
        _folderPicker = folderPicker;
        _dialogs = dialogs;
        _engine = engine;
        _ownsEngine = ownsEngine;
        _applicationUpdates = applicationUpdates;
        _statusMessage = localization.GetText("Status.Ready");
        _statusDetail = localization.GetText("Status.Step.Disclaimer");

        Steps = [];
        RebuildWizardSteps();
        Languages = new ObservableCollection<LanguageOptionViewModel>
        {
            new("en-US", "English", "🇬🇧", "Recommended"),
            new("de-DE", "Deutsch", "🇩🇪", "Automatisch generierte Übersetzung"),
            new("fr-FR", "Français", "🇫🇷", "Traduction générée automatiquement"),
            new("es-ES", "Español", "🇪🇸", "Traducción generada automáticamente"),
            new("it-IT", "Italiano", "🇮🇹", "Traduzione generata automaticamente")
        };
        _selectedLanguage = Languages.First(option => option.Culture == localization.CurrentCulture);

        BackCommand = new RelayCommand(MoveBack, () => _wizard.CanMoveBack && !IsBusy, HandleCommandFailure);
        NextCommand = new AsyncRelayCommand(MoveNextAsync, () => CanMoveNext && !IsBusy, HandleCommandFailure);
        NavigateCommand = new RelayCommand<WizardStepItemViewModel>(NavigateTo, onError: HandleCommandFailure);
        BrowseCommunityCommand = new RelayCommand(BrowseCommunityFolder, () => !IsBusy, HandleCommandFailure);
        ScanAgainCommand = new AsyncRelayCommand(async () => { _ = await ScanPackagesAsync().ConfigureAwait(true); }, () => !IsBusy && ZipArchives.Count > 0, HandleCommandFailure);
        StartInstallationCommand = new AsyncRelayCommand(InstallAsync, () => !IsBusy && CanStartInstallation, HandleCommandFailure);
        CancelCommand = new RelayCommand(CancelOperation, () => IsBusy, HandleCommandFailure);
        OpenLogCommand = new RelayCommand(_engine.OpenLogDirectory, () => !IsBusy, HandleCommandFailure);
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(), () => !IsBusy, HandleCommandFailure);
        OpenDownloadCommand = new RelayCommand<PackageStatusViewModel>(OpenDownloadPage, onError: HandleCommandFailure);
        ExitCommand = new RelayCommand(() => ExitRequested?.Invoke(this, EventArgs.Empty), () => !IsBusy);
        DismissSetupIntroCommand = new RelayCommand(() => SetupIntroVisible = false);
        FixMapsCommand = new AsyncRelayCommand(FixMapsAsync, () => !IsBusy && _mapFixCount > 0, HandleCommandFailure);
        _downloadTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => PollDownloads(), Dispatcher.CurrentDispatcher);
        _downloadTimer.Start();

        _wizard.Changed += OnWizardChanged;
        ZipArchives.CollectionChanged += OnArchivesChanged;
        _localization.CultureChanged += OnCultureChanged;
        _elapsedTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateElapsedTime(), Dispatcher.CurrentDispatcher);
        RefreshWizardState();
    }

    internal Action<string, string> StartVerifiedUpdate { get; set; } = ApplicationUpdateBootstrapper.StartApply;
    internal event Action<ApplicationUpdateInfo>? UpdateSetupStarted;
    public event EventHandler? ExitRequested;
    /// <summary>Runs after a successful installation that included recorded voice packs, before the completed page.</summary>
    public Func<Task>? BeforeCompletion { get; set; }
    private static readonly string[] VoicePackIds = ["BUNDLE_VOICE_PACK", "DUSTIN_VOICE_PACK", "ITALIAN_VOICE_PACK"];

    public ObservableCollection<WizardStepItemViewModel> Steps { get; }
    public ObservableCollection<LanguageOptionViewModel> Languages { get; }
    public ObservableCollection<PackageStatusViewModel> Packages { get; } = [];
    public ObservableCollection<PackageStatusViewModel> CommunityPackages { get; } = [];

    private string _missionVersionNote = string.Empty;
    /// <summary>The Basepack (the mission) is installed from the repository: this line says which version is installed and which one is published.</summary>
    public string MissionVersionNote { get => _missionVersionNote; set { if (SetProperty(ref _missionVersionNote, value)) OnPropertyChanged(nameof(HasMissionVersionNote)); } }
    public bool HasMissionVersionNote => _missionVersionNote.Length > 0;
    /// <summary>Set by the Companion, which owns the mission update check: the line follows the published version without any click.</summary>
    public Func<Task<string>>? MissionVersionChecker { get; set; }
    public async Task RefreshMissionVersionNoteAsync()
    {
        if (MissionVersionChecker is null) return;
        try { MissionVersionNote = await MissionVersionChecker().ConfigureAwait(true); }
        catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or TaskCanceledException) { System.Diagnostics.Trace.TraceWarning("Mission version line not refreshed: {0}", error); }
    }
    public ICollectionView CommunityPackagesForDisplay
    {
        get
        {
            var view = CollectionViewSource.GetDefaultView(CommunityPackages);
            if (view.SortDescriptions.Count == 0)
                view.SortDescriptions.Add(new SortDescription(nameof(PackageStatusViewModel.SortRank), ListSortDirection.Ascending));
            return view;
        }
    }
    public ObservableCollection<ZipArchivePathViewModel> ZipArchives { get; } = [];
    // The list names what is installed (the folder is the tooltip); what the operations do is told once, below the list. The layout and index step is not an item.
    public IReadOnlyList<InstallationReviewRow> ReviewItems => !_reviewReady ? [] : InstallationReview.Build(CommunityPath, _scanResults, _andrewUpdate, _andrewPackage, IsAndrewUpdateOnly)
        .Where(item => item.Operation != ReviewOperation.Metadata).GroupBy(item => item.Package)
        .Select(group => new InstallationReviewRow(group.Key, string.Join(Environment.NewLine, group.Select(item => item.Destination).Distinct()), _localization.GetText("Review." + group.First().Operation))).ToArray();
    public string ReviewSafety => _localization.GetText("Review.Safety");
    public string ReviewNotes => _reviewReady && ReviewItems.Count == 0 ? _localization.GetText("Installation.NothingHint") : string.Join(Environment.NewLine, (!_reviewReady ? [] : InstallationReview.Build(CommunityPath, _scanResults, _andrewUpdate, _andrewPackage, IsAndrewUpdateOnly)
        .Select(item => item.Operation).Distinct().Select(operation => "• " + _localization.GetText("Review.Note" + operation))).Append("• " + ReviewSafety));
    public string ReturnToMissionLabel => _localization.GetText("Review.Return");
    private bool _isSetupWizard;
    /// <summary>The page was opened from the guided setup: its Back sits in the footer like the other pages of the wizard, not in the header.</summary>
    public bool IsSetupWizard { get => _isSetupWizard; set => SetProperty(ref _isSetupWizard, value); }
    private AndrewUpdateVersion? _reviewInstalledVersion;
    private AndrewUpdateVersion? _reviewNewVersion;
    public string ReviewVersions => _reviewNewVersion is null
        ? (_reviewInstalledVersion is null ? string.Empty : _localization.GetText("Review.VersionsKept", _reviewInstalledVersion.Display))
        : _localization.GetText("Review.Versions", _reviewInstalledVersion?.Display ?? _localization.GetText("Review.Unknown"), _reviewNewVersion.Display);

    public ICommand BackCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand NavigateCommand { get; }
    public ICommand BrowseCommunityCommand { get; }
    public ICommand ScanAgainCommand { get; }
    public ICommand StartInstallationCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand OpenDownloadCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand DismissSetupIntroCommand { get; }
    public ICommand FixMapsCommand { get; }
    private int _mapFixCount;
    /// <summary>H145/H160 map files that still use the OpenStreetMap servers (they stopped answering): offered for repair after the packages are in place.</summary>
    public int MapFixCount => _mapFixCount;
    public bool HasMapFix => _mapFixCount > 0;
    public string MapFixText => _localization.GetText("C.Maps.Offer", _mapFixCount);
    public string MapFixLabel => _localization.GetText("C.Maps.Fix");
    internal void RefreshMapFix()
    {
        try { _mapFixCount = string.IsNullOrEmpty(CommunityPath) ? 0 : RandomEverywhereInstaller.Infrastructure.Companion.MapTilePatchService.Find(CommunityPath).Count; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { _mapFixCount = 0; SetStatus(_localization.GetText("C.Maps.CheckFailed"), error.Message); }
        OnPropertiesChanged(nameof(MapFixCount), nameof(HasMapFix), nameof(MapFixText));
    }
    private async Task FixMapsAsync()
    {
        if (!_dialogs.Confirm(AppTitle, _localization.GetText("C.Maps.Confirm", _mapFixCount))) return;
        _ = await RunBusyAsync(async (progress, token) =>
        {
            var backups = Path.Combine(_engine.DataStorageRoot, "Backups", "Maps");
            var result = await Task.Run(() => RandomEverywhereInstaller.Infrastructure.Companion.MapTilePatchService.Apply(CommunityPath, backups, token), token).ConfigureAwait(true);
            RefreshMapFix();
            SetStatus(_localization.GetText("C.Maps.Done", result.Files, result.Packages), string.Empty, "#38D985");
        }).ConfigureAwait(true);
    }

    private bool _setupIntroVisible;
    private string _setupIntroMissing = string.Empty;
    private readonly DispatcherTimer _downloadTimer;
    private IReadOnlyList<string>? _downloadFolders;
    /// <summary>The first page of the embedded setup: what is missing and how the next page works (shown instead of a message box).</summary>
    public bool SetupIntroVisible { get => _setupIntroVisible; private set => SetProperty(ref _setupIntroVisible, value); }
    public string SetupIntroTitle => _localization.GetText("C.Setup.IntroTitle");
    public string SetupIntroBody => _localization.GetText("C.Setup.InstallNeeded", _setupIntroMissing);
    public string SetupIntroContinue => _localization.GetText("Action.Continue");
    public void ShowSetupIntro(string missingPackages)
    {
        _setupIntroMissing = missingPackages;
        SetupIntroVisible = true;
        OnPropertiesChanged(nameof(SetupIntroBody), nameof(SetupIntroTitle), nameof(SetupIntroContinue));
    }

    public string AppTitle => _localization.GetText("App.Title");
    public string CurrentTitle => _localization.GetText(IsAndrewUpdateOnly && CurrentStep is WizardStep.ZipFolder or WizardStep.Installation
        ? $"Page.Andrew{CurrentStep}.Title"
        : $"Page.{CurrentStep}.Title");
    public string CurrentDescription => _localization.GetText(IsAndrewUpdateOnly && CurrentStep is WizardStep.ZipFolder or WizardStep.Installation
        ? $"Page.Andrew{CurrentStep}.Description"
        : $"Page.{CurrentStep}.Description");
    public string StatusMessage => _statusMessage;
    public string StatusDetail => _statusDetail;
    public string StatusMessageColor => _statusMessageColor;
    public string BackLabel => _localization.GetText("Action.Back");
    public string NextLabel => CurrentStep == WizardStep.Disclaimer
        ? _localization.GetText("Action.Continue")
        : ShouldExitCurrentStep
            ? _localization.GetText("Action.Exit")
            : _localization.GetText("Action.Next");
    public string BrowseLabel => _localization.GetText("Action.Browse");
    public string ScanAgainLabel => _localization.GetText("Action.ScanAgain");
    public string InstallLabel => _localization.GetText(IsAndrewUpdateOnly ? "Action.InstallAndrewUpdate" : "Action.Install");
    public string DownloadLabel => _localization.GetText("Action.Download");
    public string ZipFolderLabel => _localization.GetText(IsAndrewUpdateOnly ? "AndrewUpdate.DropLabel" : "ZipFolder.Label");
    public string ZipFolderHint => _localization.GetText(IsAndrewUpdateOnly ? "AndrewUpdate.DropHint" : "ZipFolder.Hint");
    public string ZipFolderLocationHint => _localization.GetText(IsAndrewUpdateOnly ? "AndrewUpdate.LocationHint" : "ZipFolder.LocationHint");
    public string ZipFolderEmptyStatus => _localization.GetText(IsAndrewUpdateOnly ? "AndrewUpdate.EmptyStatus" : "ZipFolder.EmptyStatus");
    public string VersionDetectedTitle => _h145 switch
    {
        null => _localization.GetText("H145.NotChecked"),
        { Installed: false } => _localization.GetText("H145.NotFound"),
        { Version: null } => _localization.GetText("H145.UnknownVersion"),
        { Version: int version } => _localization.GetText("H145.DetectedTitle", version)
    };
    public string VersionDetectedDetail => _h145 switch
    {
        { IsVersion500OrLater: true, Version: int version } => _localization.GetText("H145.DetectedDetail", version),
        { Installed: true } => _localization.GetText("H145.UpdateRequired"),
        { Installed: false } => _localization.GetText("H145.NotFound"),
        _ => _localization.GetText("H145.NotChecked")
    };
    public string VersionMarkerText => _h145?.Version is int version ? $"Version_{version}.txt" : "Version_*.txt";
    public string H145StatusColor => _h145?.IsVersion500OrLater == true ? "#38D985" : "#F01B3B";
    public string ActionPackStatus => _h145?.ActionPackInstalled == true
        ? _localization.GetText("H145.ActionPackFound")
        : _localization.GetText("H145.ActionPackMissingBaseOnly");
    public string ActionPackStatusColor => _h145?.ActionPackInstalled == true ? "#38D985" : "#F0B429";
    public string PackageSummary => _localization.GetText(
        "Packages.Summary",
        _scanResults.Count(result => result.Definition.Required && result.RequirementSatisfied),
        _scanResults.Count(result => result.Definition.Required),
        _scanResults.Count(result => !result.Definition.Required && result.RequirementSatisfied),
        _scanResults.Count(result => !result.Definition.Required));
    private PackageScope _packageScope = PackageScope.All;
    /// <summary>True when the Community folder already holds every required package and no file was added: there is nothing to install.</summary>
    public bool CommunityComplete => InstallationFlowPolicy.ShouldExitBeforeAddingInputs(_communityInventory, ZipArchives.Count, InScope, WantedVoice);
    /// <summary>What the page is about to ask for: the required packages that are missing and the voice packs that were asked for.</summary>
    public string MissingPackageNames => string.Join(", ", _communityInventory
        .Where(result => InScope(result) && (result.Definition.Required ? !result.RequirementSatisfied : WantedVoice(result) && result.State != PackageState.Installed))
        .Select(result => result.Definition.DisplayName));
    private HashSet<string> _extraPackageIds = new HashSet<string>();
    private bool InScope(PackageScanResult result) => PackageScopes.Includes(_packageScope, result.Definition) || _extraPackageIds.Contains(result.Definition.Id);
    /// <summary>Optional packages that must be installed for this session: every voice pack of a voices session, or the ones the setup asked for.</summary>
    private bool WantedVoice(PackageScanResult result) => _extraPackageIds.Contains(result.Definition.Id) || (_packageScope == PackageScope.Voices && PackageScopes.IsVoicePack(result.Definition));
    public string CommunityPackageSummary
    {
        get
        {
            var scoped = _communityInventory.Where(InScope).ToArray();
            return _packageScope == PackageScope.Voices
                ? _localization.GetText("C.Pkg.VoiceSummary", scoped.Count(result => result.State == PackageState.Installed), scoped.Length)
                : _localization.GetText(
                    "Packages.Summary",
                    scoped.Count(result => result.Definition.Required && result.State == PackageState.Installed),
                    scoped.Count(result => result.Definition.Required),
                    scoped.Count(result => !result.Definition.Required && result.State == PackageState.Installed),
                    scoped.Count(result => !result.Definition.Required));
        }
    }
    public string ReadyBanner => IsAndrewUpdateOnly && _andrewUpdate is not null
        ? _localization.GetText($"AndrewUpdate.{_andrewUpdate.Kind}.Detected")
        : _reviewReady && ReviewItems.Count == 0 ? _localization.GetText("Installation.NothingBanner") : _localization.GetText("Installation.ReadyBanner");
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\b\w+:\s*)?[A-Za-z]:\\\S.*$", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex PathFragment();
    /// <summary>The completed text without folder paths: they are listed apart and shown on request.</summary>
    public string CompletedSummary => System.Text.RegularExpressions.Regex.Replace(PathFragment().Replace(_completedSummary, string.Empty), @"(\r?\n){3,}", "\n\n").Trim();
    public string CompletedPaths => string.Join(Environment.NewLine, PathFragment().Matches(_completedSummary).Select(match => match.Value.Trim()));
    public bool HasCompletedPaths => PathFragment().IsMatch(_completedSummary);
    private bool _showCompletedPaths;
    public bool ShowCompletedPaths { get => _showCompletedPaths; set { if (SetProperty(ref _showCompletedPaths, value)) OnPropertyChanged(nameof(ShowPathsLabel)); } }
    public string ShowPathsLabel => _localization.GetText(_showCompletedPaths ? "C.Wizard.HidePaths" : "C.Wizard.ShowPaths");
    public string ActionLabel => _localization.GetText("Chrome.Action");
    public string CancelLabel => _localization.GetText("Chrome.Cancel");
    public string SafetyMessage => _localization.GetText("Chrome.SafetyMessage");
    public string TranslationNotice => _localization.GetText("Language.TranslationNotice");
    public string ElapsedTime { get => _elapsedTime; private set => SetProperty(ref _elapsedTime, value); }

    public WizardStep CurrentStep => _wizard.CurrentStep;
    public bool IsInstallingStep => _wizard.CurrentStep == WizardStep.Installation;
    public string GoHomeLabel => _localization.GetText("C.Wizard.GoHome");
    public int CurrentStepNumber => _wizard.GetDisplayNumber(CurrentStep);
    public bool HasArchiveInputs => ZipArchives.Count > 0;
    public bool IsExitAction => ShouldExitCurrentStep;
    public bool CanMoveNext =>
        CurrentStep is not WizardStep.Installation and not WizardStep.Completed &&
        _wizard.CanMoveNext &&
        (CurrentStep != WizardStep.ZipFolder ||
         InstallationFlowPolicy.CanContinueFromArchiveStep(
             _installerMode,
             ZipArchives.Count,
             ShouldExitCurrentStep)) &&
        (CurrentStep != WizardStep.PackageCheck || _installerMode != InstallerMode.FullInstallation || _inputsScanned);
    public bool CanInstall => _scanResults.Count > 0 && _scanResults.Where(InScope).All(result => !result.Definition.Required || result.RequirementSatisfied);
    public bool CanStartInstallation => CurrentStep == WizardStep.Installation && _reviewReady && _inputsScanned && (_installerMode switch
    {
        InstallerMode.FullInstallation =>
            (_scanResults.Any(result => result.CanInstall || result.State == PackageState.Repairable) || _andrewUpdate is not null) &&
            (CanInstall || _allowMissingRequired),
        InstallerMode.AndrewUpdateOnly => _andrewUpdate is not null && _andrewPackage?.Installed == true,
        _ => false
    });
    public bool IsFullInstallation
    {
        get => _installerMode == InstallerMode.FullInstallation;
        set { if (value) SetInstallerMode(InstallerMode.FullInstallation); }
    }
    public bool IsAndrewUpdateOnly
    {
        get => _installerMode == InstallerMode.AndrewUpdateOnly;
        set { if (value) SetInstallerMode(InstallerMode.AndrewUpdateOnly); }
    }
    public bool IsMsfs2020 { get => _selectedSimulator == SimulatorType.Msfs2020; set { if (value) SetSimulator(SimulatorType.Msfs2020); } }
    public bool IsMsfs2024 { get => _selectedSimulator == SimulatorType.Msfs2024; set { if (value) SetSimulator(SimulatorType.Msfs2024); } }

    public LanguageOptionViewModel? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (SetProperty(ref _selectedLanguage, value) && value is not null) _localization.SetCulture(value.Culture);
        }
    }

    public string ZipArchiveCount => _localization.GetText(IsAndrewUpdateOnly ? "AndrewUpdate.SourceCount" : "ZipFolder.Count", ZipArchives.Count);
    public string CommunityPath
    {
        get => _communityPath;
        private set
        {
            if (!SetProperty(ref _communityPath, value)) return;
            InvalidatePlan(WizardStep.Simulator, clearCommunity: true);
            RefreshMapFix();
        }
    }
    public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                if (!value) IsProgressIndeterminate = false;
                RaiseCommandStates();
            }
        }
    }

    // Navigation gates execute detection and validation before exposing later steps.
    public async Task ReviewDownloadedMissionAsync(string file)
    {
        if (!IsAndrewUpdateOnly || CurrentStep != WizardStep.ZipFolder || IsBusy)
            throw new InvalidOperationException("A fresh mission update workflow is required.");
        if (!AcceptZipDrop([file])) throw new InvalidOperationException("The verified mission input could not be loaded.");
        await MoveNextAsync().ConfigureAwait(true);
        if (CurrentStep != WizardStep.Installation) throw new InvalidOperationException("The mission could not reach final review.");
    }

    private async Task MoveNextAsync()
    {
        if (!CanMoveNext || IsBusy) return;
        try
        {
            if (ShouldExitCurrentStep)
            {
                ExitRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            switch (CurrentStep)
            {
                case WizardStep.ZipFolder:
                    if (_installerMode == InstallerMode.AndrewUpdateOnly)
                    {
                        InvalidatePlan(WizardStep.ZipFolder);
                        ValidateAndrewUpdateSource();
                        var sources = ZipArchives.Select(item => item.FullPath).ToArray();
                        IsBusy = true;
                        try
                        {
                            _andrewUpdate = await Task.Run(() => sources.All(IsCumulativeJsonInput)
                                ? _engine.SelectNewestCumulativeUpdate(sources)
                                : _engine.InspectAndrewUpdate(sources.Single())).ConfigureAwait(true);
                        }
                        finally { IsBusy = false; }
                        _inputsScanned = true;
                        SetStatus(
                            _localization.GetText($"AndrewUpdate.{_andrewUpdate.Kind}.Detected"),
                            _andrewUpdate.Version?.Display ?? Path.GetFileName(_andrewUpdate.SourcePath));
                        OnPropertiesChanged(nameof(ReadyBanner), nameof(CanStartInstallation));
                    }
                    else
                    {
                        if (ZipArchives.Count > 0)
                        {
                            if (!_inputsScanned && !await ScanPackagesAsync().ConfigureAwait(true)) return;
                        }
                        else
                        {
                            // The initial Community inventory is informational. Missing
                            // packages are supplied by drag and drop on the next step.
                            _allScanResults = _communityInventory;
                            _allowMissingRequired = false;
                            _inputsScanned = true;
                            RebuildPackageRows();
                            SetStatus(
                                _localization.GetText("Status.PackageScanComplete"),
                                PackageSummary,
                                CanInstall ? "#38D985" : "#F0B429");
                            OnPropertiesChanged(
                                nameof(CanMoveNext),
                                nameof(NextLabel),
                                nameof(IsExitAction),
                                nameof(CanStartInstallation));
                        }
                        if (NextStepIsInstallation)
                        {
                            // The package check is part of this page: the list already shows what was found, so go on to the review.
                            if (InstallationFlowPolicy.ShouldExitAfterScan(_scanResults, _andrewUpdate, _inputsScanned, InScope, WantedVoice))
                            {
                                ExitRequested?.Invoke(this, EventArgs.Empty);
                                return;
                            }
                            if (!CanInstall)
                            {
                                if (!_scanResults.Any(result => result.CanInstall) && _andrewUpdate is null)
                                {
                                    SetStatus(_localization.GetText("C.Pkg.AddFirst"), MissingPackageNamesNow, "#F0B429");
                                    return;
                                }
                                var missing = string.Join(Environment.NewLine, _scanResults
                                    .Where(result => result.Definition.Required && !result.CanInstall)
                                    .Select(result => $"• {result.Definition.DisplayName}"));
                                if (!_dialogs.Confirm(AppTitle, _localization.GetText("Packages.ConfirmProceedAnyway", missing))) return;
                                _allowMissingRequired = true;
                                OnPropertiesChanged(nameof(CanStartInstallation));
                                RaiseCommandStates();
                            }
                        }
                    }
                    break;
                case WizardStep.Simulator:
                    IsBusy = true;
                    try { await EnsureCommunityAndH145Async().ConfigureAwait(true); }
                    finally { IsBusy = false; }
                    if (string.IsNullOrEmpty(CommunityPath)) return;
                    break;
                case WizardStep.PackageCheck:
                    if (!CanInstall)
                    {
                        if (!_scanResults.Any(result => result.CanInstall) && _andrewUpdate is null)
                        {
                            _dialogs.ShowError(AppTitle, _localization.GetText("Packages.NoValid"));
                            return;
                        }
                        var unavailable = string.Join(Environment.NewLine, _scanResults
                            .Where(result => result.Definition.Required && !result.CanInstall)
                            .Select(result => $"• {result.Definition.DisplayName}"));
                        if (!_dialogs.Confirm(AppTitle, _localization.GetText("Packages.ConfirmProceedAnyway", unavailable))) return;
                        _allowMissingRequired = true;
                        OnPropertiesChanged(nameof(CanStartInstallation));
                        RaiseCommandStates();
                    }
                    break;
            }

            if (CurrentStep == WizardStep.PackageCheck || CurrentStep == WizardStep.ZipFolder && (IsAndrewUpdateOnly || NextStepIsInstallation))
            {
                var revision = _inputRevision;
                IsBusy = true;
                try
                {
                var versions = await Task.Run(() =>
                {
                    var installed = _andrewPackage is null ? null : InstallerEngine.ReadInstalledAndrewVersion(_andrewPackage);
                    var next = _andrewUpdate?.Version;
                    var primary = _scanResults.FirstOrDefault(item => item.CanInstall && item.Definition.Id == "ANDREW_MISSION_PACK");
                    if (next is null && primary?.ArchivePath is { } source)
                    {
                        try { next = _engine.InspectAndrewUpdate(source).Version; }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InstallerException) { }
                    }
                    return (installed, next);
                }).ConfigureAwait(true);
                if (revision != _inputRevision) return;
                (_reviewInstalledVersion, _reviewNewVersion) = versions;
                _reviewReady = true;
                }
                finally { IsBusy = false; }
            }
            _wizard.MoveNext();
        }
        catch (Exception exception) when (CommandFailure.IsRecoverable(exception))
        {
            InvalidatePlan(CurrentStep == WizardStep.Simulator ? WizardStep.Simulator : WizardStep.ZipFolder);
            HandleCommandFailure(exception);
        }
    }

    public async Task PrepareCompanionWorkflowAsync(string communityPath, SimulatorType simulator, InstallerMode mode, PackageScope scope = PackageScope.All, IReadOnlyCollection<string>? extraPackageIds = null)
    {
        _packageScope = scope;
        _extraPackageIds = new HashSet<string>(extraPackageIds ?? [], StringComparer.Ordinal);
        SetInstallerMode(mode);
        _selectedSimulator = simulator;
        CommunityPath = communityPath;
        IsBusy = true;
        try { await EnsureCommunityAndH145Async().ConfigureAwait(true); }
        finally { IsBusy = false; }
        if (_installerMode == InstallerMode.AndrewUpdateOnly && _andrewPackage?.Installed != true)
            throw new InstallerException("ANDREW-003", _localization.GetText("AndrewUpdate.PrimaryMissing", communityPath));
        _wizard.BeginCompanionWorkflow();
        RebuildWizardSteps();
        RefreshWizardState();
    }

    private void MoveBack() => _wizard.MoveBack();

    private void NavigateTo(WizardStepItemViewModel? item)
    {
        if (!IsBusy && item is not null) _wizard.NavigateTo(item.Step);
    }

    private bool NextStepIsInstallation
    {
        get
        {
            var route = _wizard.Route.ToList();
            var index = route.IndexOf(CurrentStep);
            return index >= 0 && index + 1 < route.Count && route[index + 1] == WizardStep.Installation;
        }
    }

    private string MissingPackageNamesNow => MissingPackageNames;

    /// <summary>A drop or Browse: add the files and check them at once, so the list shows which packages now have their archive.</summary>
    public bool AcceptZipDropAndScan(IReadOnlyCollection<string> droppedPaths)
    {
        if (!AcceptZipDrop(droppedPaths)) return false;
        if (IsFullInstallation && ZipArchives.Count > 0) _ = ScanPackagesAsync();
        return true;
    }

    /// <summary>Looks in the download folders of the browsers for the archives of the missing packages and adds them (JSON updates are never picked up this way).</summary>
    private void PollDownloads()
    {
        if (IsBusy || CurrentStep != WizardStep.ZipFolder || !IsFullInstallation || SetupIntroVisible || _communityInventory.Count == 0) return;
        try
        {
            _downloadFolders ??= DownloadedArchiveFinder.DownloadFolders();
            var wanted = _communityInventory
                .Where(result => InScope(result) && result.State != PackageState.Installed)
                .Select(result => result.Definition.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (wanted.Count == 0) return;
            var known = ZipArchives.Select(item => item.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fresh = DownloadedArchiveFinder.Find(_downloadFolders, _selectedSimulator, wanted).Where(path => !known.Contains(path)).ToArray();
            if (fresh.Length > 0) AcceptZipDropAndScan(fresh);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    public bool AcceptZipDrop(IReadOnlyCollection<string> droppedPaths)
    {
        if (IsBusy || droppedPaths.Count == 0) return false;

        var candidates = new List<string>();
        foreach (var droppedPath in droppedPaths)
        {
            if (Directory.Exists(droppedPath))
            {
                candidates.AddRange(EnumerateDroppedFiles(droppedPath)
                    .Where(path => IsAndrewUpdateOnly ? IsSupportedAndrewUpdate(path) : IsSupportedInstallationInput(path)));
            }
            else if (File.Exists(droppedPath) && (IsAndrewUpdateOnly ? IsSupportedAndrewUpdate(droppedPath) : IsSupportedInstallationInput(droppedPath)))
            {
                candidates.Add(droppedPath);
            }
        }

        if (candidates.Count == 0)
        {
            _dialogs.ShowError(AppTitle, _localization.GetText(IsAndrewUpdateOnly ? "Error.AndrewSingleSource" : "Error.ZipDropInvalid"));
            return false;
        }

        var distinctCandidates = candidates.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (IsAndrewUpdateOnly &&
            distinctCandidates.Length != 1 &&
            !distinctCandidates.All(IsCumulativeJsonInput))
        {
            _dialogs.ShowError(AppTitle, _localization.GetText("Error.AndrewSingleSource"));
            return false;
        }

        var existing = ZipArchives.Select(item => item.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (IsAndrewUpdateOnly)
        {
            var canAccumulateCumulativeFiles =
                distinctCandidates.All(IsCumulativeJsonInput) &&
                ZipArchives.All(item => IsCumulativeJsonInput(item.FullPath));
            if (!canAccumulateCumulativeFiles)
            {
                ZipArchives.Clear();
                existing.Clear();
            }
        }
        foreach (var candidate in candidates.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (existing.Add(candidate)) ZipArchives.Add(new ZipArchivePathViewModel(candidate));
        }

        // Also invalidate a re-added path: its bytes may have been replaced even
        // though collection identity and filename did not change.
        InvalidatePlan(WizardStep.ZipFolder);
        OnPropertiesChanged(
            nameof(ZipArchiveCount),
            nameof(HasArchiveInputs),
            nameof(PackageSummary),
            nameof(CanInstall),
            nameof(CanStartInstallation),
            nameof(CanMoveNext),
            nameof(NextLabel),
            nameof(IsExitAction));
        SetStatus(_localization.GetText("Status.ZipFilesAdded", candidates.Count), ZipArchiveCount);
        RaiseCommandStates();
        return true;
    }

    private static bool IsSupportedArchive(string path)
    {
        string[] extensions = [".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz", ".lz", ".lzip", ".zst", ".zstd", ".tzst", ".arj", ".arc"];
        return extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsSupportedAndrewUpdate(string path) =>
        IsSupportedArchive(path) || IsCumulativeJsonInput(path);

    private bool IsSupportedInstallationInput(string path) =>
        IsSupportedArchive(path) || IsCumulativeJsonInput(path);

    private bool IsCumulativeJsonInput(string path)
    {
        if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return _engine.InspectAndrewUpdate(path).Kind == AndrewUpdateKind.Cumulative;
        }
        catch (InstallerException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateDroppedFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var file in files) yield return file;

            IEnumerable<string> directories;
            try
            {
                directories = Directory.EnumerateDirectories(current).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (var directory in directories)
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(directory);
                }
                catch (IOException)
                {
                    // Ignore directories that disappear while a dropped tree is being inspected.
                }
            }
        }
    }

    private void BrowseCommunityFolder()
    {
        var selected = _folderPicker.PickFolder(CommunityPath, _localization.GetText("Simulator.SelectCommunity"));
        if (string.IsNullOrWhiteSpace(selected)) return;
        CommunityPath = selected;
        InvalidatePlan(WizardStep.Simulator, clearCommunity: true);
        _h145 = _engine.DetectH145(selected);
        _andrewPackage = _engine.DetectAndrewPackage(selected);
        _communityInventory = _engine.InspectCommunityPackages(selected, _selectedSimulator);
        _allScanResults = _communityInventory;
        _inputsScanned = false;
        RebuildCommunityPackageRows();
        RebuildPackageRows();
        RefreshH145Properties();
        OnPropertiesChanged(nameof(CanMoveNext), nameof(NextLabel), nameof(IsExitAction));
        SetStatus(_localization.GetText("Status.CommunitySelected"), selected);
    }

    private async Task EnsureCommunityAndH145Async()
    {
        if (string.IsNullOrWhiteSpace(CommunityPath) || !Directory.Exists(CommunityPath))
        {
            SetStatus(_localization.GetText("Status.DetectingCommunity"), string.Empty);
            CommunityPath = await _engine.DetectCommunityPathAsync(_selectedSimulator, CancellationToken.None).ConfigureAwait(true) ?? string.Empty;
            if (string.IsNullOrEmpty(CommunityPath))
            {
                BrowseCommunityFolder();
            }
        }

        if (!string.IsNullOrEmpty(CommunityPath))
        {
            InvalidatePlan(WizardStep.Simulator, clearCommunity: true);
            var community = CommunityPath;
            var simulator = _selectedSimulator;
            var revision = _inputRevision;
            var inspected = await Task.Run(() =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var h145 = _engine.DetectH145(community);
                var mission = _engine.DetectAndrewPackage(community);
                var packages = _engine.InspectCommunityPackages(community, simulator);
                System.Diagnostics.Trace.TraceInformation("Mission installer inventory finished; elapsedMs={0}", timer.ElapsedMilliseconds);
                return (h145, mission, packages);
            }).ConfigureAwait(true);
            if (_inputRevision != revision || CommunityPath != community || _selectedSimulator != simulator)
                throw new InvalidOperationException("The Community selection changed during inspection. Try again.");
            _h145 = inspected.h145;
            _andrewPackage = inspected.mission;
            _communityInventory = inspected.packages;
            _allScanResults = _communityInventory;
            _inputsScanned = false;
            RebuildCommunityPackageRows();
            RebuildPackageRows();
            RefreshH145Properties();
            OnPropertiesChanged(nameof(CanMoveNext), nameof(NextLabel), nameof(IsExitAction));
            SetStatus(
                _localization.GetText("Status.H145Checked"),
                CommunityPath,
                _h145.IsVersion500OrLater ? "#38D985" : "#F0B429");
        }
    }

    private async Task<bool> ScanPackagesAsync()
    {
        if (IsBusy) return false;
        InvalidatePlan(WizardStep.ZipFolder);
        var revision = _inputRevision;
        var succeeded = await RunBusyAsync(async (progress, token) =>
        {
            // Invalidate the previous plan before touching inputs that may have
            // disappeared. Publish a replacement only after the scan succeeds.
            ValidateZipSource();
            var archivePaths = ZipArchives
                .Select(item => item.FullPath)
                .Where(IsSupportedArchive)
                .ToArray();
            var cumulativePaths = ZipArchives
                .Select(item => item.FullPath)
                .Where(IsCumulativeJsonInput)
                .ToArray();
            var andrewUpdate = cumulativePaths.Length == 0
                ? null
                : _engine.SelectNewestCumulativeUpdate(cumulativePaths);
            IReadOnlyList<PackageScanResult> scanResults = _communityInventory;
            if (archivePaths.Length > 0)
            {
                var archiveResults = await _engine.ScanPackagesAsync(archivePaths, _selectedSimulator, progress, token).ConfigureAwait(true);
                scanResults = archiveResults
                    .Select(archiveResult =>
                    {
                        if (archiveResult.CanInstall) return archiveResult;
                        var installed = _communityInventory.FirstOrDefault(result =>
                            result.Definition.Id == archiveResult.Definition.Id &&
                            result.State is PackageState.Installed or PackageState.RepairRequired or PackageState.Repairable or PackageState.Incomplete);
                        return installed ?? archiveResult;
                    })
                    .ToArray();
            }
            if (andrewUpdate is not null)
            {
                var primaryAvailable = _andrewPackage?.Installed == true ||
                    scanResults.Any(result =>
                        result.Definition.Id == "ANDREW_MISSION_PACK" &&
                        result.CanInstall);
                if (!primaryAvailable)
                {
                    throw new InstallerException(
                        "ANDREW-003",
                        _localization.GetText(
                            "AndrewUpdate.PrimaryMissing",
                            Path.Combine(CommunityPath, "hpg-airbus-h145-z-andrew-mission-pack")));
                }
            }
            token.ThrowIfCancellationRequested();
            if (revision != _inputRevision) throw new OperationCanceledException("Installation inputs changed during the scan.");
            _andrewUpdate = andrewUpdate;
            _allScanResults = scanResults;
            _inputsScanned = true;
            RebuildPackageRows();
            RebuildCommunityPackageRows();
            SetStatus(_localization.GetText("Status.PackageScanComplete"), PackageSummary, CanInstall ? "#38D985" : "#F0B429");
        }).ConfigureAwait(true);
        OnPropertiesChanged(nameof(CanMoveNext), nameof(NextLabel), nameof(IsExitAction), nameof(CanStartInstallation));
        return succeeded;
    }

    private async Task InstallAsync()
    {
        if (!CanStartInstallation) return;
        try { if (ZipArchives.Count > 0) ValidateZipSource(); }
        catch (Exception exception) when (CommandFailure.IsRecoverable(exception))
        {
            InvalidatePlan(WizardStep.ZipFolder);
            HandleCommandFailure(exception);
            return;
        }
        if (_installerMode == InstallerMode.AndrewUpdateOnly)
        {
            var update = _andrewUpdate ?? throw new InstallerException("ANDREW-001", _localization.GetText("Error.AndrewUpdateMissing"));
            _ = await RunBusyAsync(async (progress, token) =>
            {
                var result = await Task.Run(() => _engine.InstallAndrewUpdateAsync(new AndrewUpdateRequest(CommunityPath, update), progress, token), token).ConfigureAwait(true);
                _completedSummary = _localization.GetText(
                    "Completed.AndrewUpdateSummary",
                    _localization.GetText($"AndrewUpdate.Kind.{result.Kind}"),
                    result.UpdatedLayouts,
                    result.LogDirectory);
                PresentInstallationWarnings(result.Success, result.Warnings);
                OnPropertiesChanged(nameof(CompletedSummary), nameof(CompletedPaths), nameof(HasCompletedPaths));
                _wizard.MoveNext();
            }).ConfigureAwait(true);
            return;
        }

        var request = new InstallationRequest(
            _selectedSimulator,
            CommunityPath,
            _scanResults,
            _allowMissingRequired,
            _andrewUpdate);
        var installsVoicePack = _scanResults.Any(result => result.CanInstall && VoicePackIds.Contains(result.Definition.Id));
        _ = await RunBusyAsync(async (progress, token) =>
        {
            var result = await Task.Run(() => _engine.InstallAsync(request, progress, token), token).ConfigureAwait(true);
            _completedSummary = _localization.GetText("Completed.RealSummary", result.InstalledPackages, result.UpdatedLayouts, result.LogDirectory);
            PresentInstallationWarnings(result.Success, result.Warnings);
            OnPropertiesChanged(nameof(CompletedSummary), nameof(CompletedPaths), nameof(HasCompletedPaths));
            RefreshMapFix();
            // Voice packs bring sound.xml entries: the audio integration runs (with its own question) before the completed page.
            if (result.Success && installsVoicePack && BeforeCompletion is not null) await BeforeCompletion().ConfigureAwait(true);
            _wizard.MoveNext();
        }).ConfigureAwait(true);
    }

    /// <summary>Metadata from the last successful check, not authorization to install a current or older build.</summary>
    public ApplicationReleaseNotes? LastApplicationReleaseNotes { get; private set; }

    /// <summary>Asks the release channel whether a newer program build exists; no dialog, no download.</summary>
    internal Func<bool>? IsBuildPinned { get; set; }

    public async Task<ApplicationUpdateInfo?> QueryApplicationUpdateAsync(CancellationToken token)
    {
        LastApplicationReleaseNotes = null;
        if (IsBuildPinned?.Invoke() == true) return null;
        var currentVersion = Version.TryParse(AppEdition.Version, out var parsedVersion) ? parsedVersion : new Version(0, 0, 0);
        try
        {
            var update = await _applicationUpdates.CheckForUpdateAsync(currentVersion, ApplicationUpdateBootstrapper.UpdateAssetName, token).ConfigureAwait(true);
            LastApplicationReleaseNotes = update is not null
                ? new ApplicationReleaseNotes(update.Version, update.TagName, update.Notes)
                {
                    Channel = update.Channel, BuildId = update.BuildId,
                    ReleaseTag = update.ReleaseTag, Sequence = update.Sequence
                }
                : (_applicationUpdates as IApplicationReleaseNotesSource)?.LastReleaseNotes;
            return update;
        }
        catch (ApplicationUpdateException exception)
        {
            throw new InstallerException(exception.Code, LocalizeUpdateError(exception), exception); // the original cause stays attached (issue 124)
        }
    }

    /// <summary>Installs the reviewed input without a second click; true when the wizard reached its completed page.</summary>
    public async Task<bool> InstallReviewedAsync()
    {
        if (!CanStartInstallation || IsBusy) return false;
        await InstallAsync().ConfigureAwait(true);
        return CurrentStep == WizardStep.Completed;
    }

    public void RequestExit() => ExitRequested?.Invoke(this, EventArgs.Empty);
    /// <summary>The session ended on its completed page; any other end means the user went back out of it.</summary>
    public bool ReachedCompletion => CurrentStep == WizardStep.Completed;

    /// <param name="confirmed">An update the user already agreed to: it is downloaded and applied without asking again.</param>
    public Task CheckForUpdatesAsync(ApplicationUpdateInfo? confirmed = null) =>
        ApplyApplicationUpdateAsync(confirmed, _applicationUpdates);

    internal async Task<bool> ApplyApplicationUpdateAsync(ApplicationUpdateInfo? confirmed, IApplicationUpdateService source, Action? beforeSetup = null)
    {
        ApplicationUpdateInfo? update = confirmed;
        string? downloadedExecutable = null;
        var completed = await RunBusyAsync(async (_, token) =>
        {
            SetStatus(_localization.GetText("Update.Checking"), string.Empty);

            if (confirmed is null)
            {
                update = await QueryApplicationUpdateAsync(token).ConfigureAwait(true);

                if (update is null)
                {
                    var message = _localization.GetText(IsBuildPinned?.Invoke() == true ? "C.Upd.KeepBuild" : "Update.UpToDate");
                    SetStatus(message, AppEdition.UiVersion, "#38D985");
                    _dialogs.ShowInformation(AppTitle, message);
                    return;
                }

                if (!_dialogs.Confirm(
                        _localization.GetText("Update.DialogTitle"),
                        _localization.GetText(ApplicationUpdateBootstrapper.UpdateAssetName == AppEdition.SetupAssetName
                            ? "Update.SetupConfirm" : "Update.AvailableConfirm", AppEdition.UpdateLabel(update), AppEdition.UiVersion)))
                {
                    SetStatus(_localization.GetText("Status.Cancelled"), string.Empty);
                    update = null;
                    return;
                }
            }

            var chosen = update ?? throw new InvalidOperationException("No update was selected.");
            var updateDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppEdition.RuntimeDirectoryName,
                "Updates",
                chosen.CacheIdentity);
            var revision = _operationRevision;
            var downloadProgress = new Progress<ApplicationUpdateProgress>(value =>
            {
                if (!IsBusy || revision != _operationRevision) return;
                ProgressValue = value.Percent;
                SetStatus(
                    _localization.GetText("Update.Downloading", AppEdition.UpdateLabel(chosen)),
                    value.TotalBytes is > 0
                        ? $"{value.BytesReceived / 1024 / 1024} MB / {value.TotalBytes.Value / 1024 / 1024} MB"
                        : $"{value.BytesReceived / 1024 / 1024} MB");
            });

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                downloadedExecutable = await source
                    .DownloadAsync(chosen, updateDirectory, downloadProgress, deadline.Token)
                    .ConfigureAwait(true);
            }
            catch (ApplicationUpdateException exception)
            {
                throw new InstallerException(exception.Code, LocalizeUpdateError(exception), exception); // the original cause stays attached (issue 124)
            }

            ProgressValue = 100;
            SetStatus(_localization.GetText(ApplicationUpdateBootstrapper.UpdateAssetName == AppEdition.SetupAssetName
                ? "Update.OpeningSetup" : "Update.Restarting"), AppEdition.UpdateLabel(chosen), "#38D985");
        }).ConfigureAwait(true);

        if (!completed || update is null || downloadedExecutable is null)
        {
            return false;
        }

        try
        {
            beforeSetup?.Invoke();
            StartVerifiedUpdate(downloadedExecutable, update.Sha256);
            UpdateSetupStarted?.Invoke(update);
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception exception) when (CommandFailure.IsRecoverable(exception))
        {
            HandleError(new InstallerException("UPDATE-APPLY", _localization.GetText(
                ApplicationUpdateBootstrapper.UpdateAssetName == AppEdition.SetupAssetName ? "Update.SetupFailed" : "Update.ApplyFailed"), exception));
            return false;
        }
    }

    private string LocalizeUpdateError(ApplicationUpdateException exception) => exception.Code switch
    {
        "UPDATE-PRIVATE" => _localization.GetText("Update.RepositoryUnavailable"),
        "UPDATE-NO-RELEASE" => _localization.GetText("Update.NoStableRelease"),
        "UPDATE-TEST-NO-RELEASE" => _localization.GetText("Update.NoTestRelease"),
        "UPDATE-CONFIG" => _localization.GetText("Update.TestNotConfigured"),
        "UPDATE-TEST-BUILD-UNKNOWN" => _localization.GetText("Update.TestBuildUnknown"),
        "UPDATE-ASSET" => _localization.GetText("Update.AssetMissing", ApplicationUpdateBootstrapper.UpdateAssetName),
        "UPDATE-HASH" or "UPDATE-SIZE" => _localization.GetText("Update.IntegrityFailed"),
        "UPDATE-DOWNLOAD" => _localization.GetText("Update.DownloadFailed"),
        _ => _localization.GetText("Update.CheckFailed")
    };

    private async Task<bool> RunBusyAsync(Func<IProgress<InstallerProgress>, CancellationToken, Task> operation)
    {
        if (IsBusy) return false;
        IsBusy = true;
        ProgressValue = 0;
        IsProgressIndeterminate = true;
        SetStatus(_localization.GetText("Install.Phase.Preparing"), string.Empty, "#2997FF");
        _operationCancellation = new CancellationTokenSource();
        _stopwatch.Restart();
        _elapsedTimer.Start();
        var revision = ++_operationRevision;
        var progress = new Progress<InstallerProgress>(value =>
        {
            // Progress<T> posts to the dispatcher: a queued report from a failed
            // operation must not overwrite its error (or a later retry's status).
            if (IsBusy && revision == _operationRevision) UpdateProgress(value);
        });
        try
        {
            await operation(progress, _operationCancellation.Token).ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            SetStatus(_localization.GetText("Status.Cancelled"), _engine.LogDirectory);
            return false;
        }
        catch (Exception exception) when (CommandFailure.IsRecoverable(exception))
        {
            HandleError(exception);
            return false;
        }
        finally
        {
            _stopwatch.Stop();
            _elapsedTimer.Stop();
            _operationCancellation.Dispose();
            _operationCancellation = null;
            IsBusy = false;
        }
    }

    private void UpdateProgress(InstallerProgress value)
    {
        ProgressValue = Math.Clamp(value.OverallPercent, 0, 100);
        IsProgressIndeterminate = IsBusy && value.Total <= 0;
        var color = value.Phase.Equals("Completed", StringComparison.OrdinalIgnoreCase) || value.OverallPercent >= 100
            ? "#38D985"
            : "#2997FF";
        SetStatus(InstallerPhaseText.Get(_localization, value), value.Detail, color);
    }

    private void PresentInstallationWarnings(bool success, IReadOnlyList<string> warnings)
    {
        _completedWithWarnings = !success || warnings.Count > 0;
        if (_completedWithWarnings)
        {
            if (!success) _completedSummary = _localization.GetText("Install.Incomplete") + "\n" + _completedSummary;
            _completedSummary += "\n\n" + string.Join("\n", warnings);
        }
        ProgressValue = 100;
        IsProgressIndeterminate = false;
        SetStatus(_localization.GetText(!success ? "Install.Incomplete" : "Install.Phase.Completed"), string.Join("\n", warnings), CompletedSummaryColor);
        OnPropertyChanged(nameof(CompletedSummaryColor));
    }

    private void CancelOperation() => _operationCancellation?.Cancel();

    public void RequestCancellation() => CancelOperation();

    private static void OpenDownloadPage(PackageStatusViewModel? package)
    {
        if (package is null || string.IsNullOrWhiteSpace(package.DownloadUrl)) return;
        Process.Start(new ProcessStartInfo { FileName = package.DownloadUrl, UseShellExecute = true });
    }

    private void ValidateZipSource()
    {
        if (ZipArchives.Count == 0) throw new InstallerException("ZIP-001", _localization.GetText("Error.NoZipFiles"));
        if (ZipArchives.Any(item => !File.Exists(item.FullPath))) throw new InstallerException("ZIP-001", _localization.GetText("Error.ZipFileMissing"));
    }

    private void ValidateAndrewUpdateSource()
    {
        if (ZipArchives.Count == 0 ||
            (ZipArchives.Count > 1 && !ZipArchives.All(item => IsCumulativeJsonInput(item.FullPath))))
        {
            throw new InstallerException("ANDREW-001", _localization.GetText("Error.AndrewSingleSource"));
        }
        if (ZipArchives.Any(item => !File.Exists(item.FullPath) || !IsSupportedAndrewUpdate(item.FullPath)))
            throw new InstallerException("ANDREW-001", _localization.GetText("Error.AndrewUpdateMissing"));
    }

    private void RebuildPackageRows()
    {
        Packages.Clear();
        foreach (var result in _scanResults)
        {
            Packages.Add(new PackageStatusViewModel(
                result,
                _localization.GetText($"PackageState.{result.State}"),
                _localization.GetText(result.Definition.Required ? "Package.Required" : "Package.Optional"),
                verificationWarningText: _localization.GetText("Package.VerificationWarning"),
                verificationDetailText: _localization.GetText("Package.VerificationDetail"),
                outdatedWarningText: _localization.GetText("Package.Outdated"),
                outdatedDetailText: _localization.GetText("Package.OutdatedDetail")));
        }
        OnPropertiesChanged(nameof(PackageSummary), nameof(CanInstall), nameof(CanStartInstallation));
        RaiseCommandStates();
    }

    private void RebuildCommunityPackageRows()
    {
        CommunityPackages.Clear();
        var withArchive = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in _communityInventory.Where(InScope))
        {
            // A package that is not installed but has its archive among the added files shows as "archive present".
            var archive = result.State == PackageState.Installed ? null : _allScanResults.FirstOrDefault(scan =>
                scan.Definition.Id == result.Definition.Id && scan.CanInstall && scan.ArchivePath is not null);
            // An archive that was not there before (dropped or browsed) switches the addon on again, even if it was unticked earlier.
            if (archive is not null) { withArchive.Add(result.Definition.Id); if (!_archiveSeen.Contains(result.Definition.Id)) _unchosenOptional.Remove(result.Definition.Id); }
            CommunityPackages.Add(new PackageStatusViewModel(
                result,
                _localization.GetText(archive is null ? $"PackageState.{result.State}" : "C.Pkg.ZipPresent"),
                _localization.GetText(result.Definition.Required ? "Package.Required" : "Package.Optional"),
                string.Empty,
                archive?.ArchivePath is { } path ? Path.GetFileName(path) : string.Empty,
                _localization.GetText("C.Pkg.OrAbove"),
                _localization.GetText("Package.VerificationWarning"),
                !_unchosenOptional.Contains(result.Definition.Id), _localization.GetText("Package.VerificationDetail"),
                _localization.GetText("Package.Outdated"), _localization.GetText("Package.OutdatedDetail")) { ChosenChanged = OptionalChosenChanged });
        }
        _archiveSeen.Clear(); _archiveSeen.UnionWith(withArchive);
        OnPropertyChanged(nameof(CommunityPackageSummary));
    }

    private void OptionalChosenChanged(PackageStatusViewModel row)
    {
        var id = row.Result.Definition.Id;
        if (row.IsChosen) _unchosenOptional.Remove(id); else _unchosenOptional.Add(id);
        RebuildPackageRows();
        OnPropertiesChanged(nameof(CanMoveNext), nameof(NextLabel), nameof(IsExitAction), nameof(CanStartInstallation));
    }

    private void RefreshH145Properties() => OnPropertiesChanged(nameof(VersionDetectedTitle), nameof(VersionDetectedDetail), nameof(VersionMarkerText), nameof(H145StatusColor), nameof(ActionPackStatus), nameof(ActionPackStatusColor));

    private void SetSimulator(SimulatorType simulator)
    {
        if (_selectedSimulator == simulator || IsBusy) return;
        _selectedSimulator = simulator;
        CommunityPath = string.Empty;
        InvalidatePlan(WizardStep.Simulator, clearCommunity: true);
        OnPropertiesChanged(nameof(IsMsfs2020), nameof(IsMsfs2024), nameof(VersionDetectedTitle), nameof(VersionDetectedDetail), nameof(VersionMarkerText), nameof(H145StatusColor), nameof(ActionPackStatus), nameof(ActionPackStatusColor), nameof(CanStartInstallation));
    }

    // Changing mode resets data that belongs to a different workflow route.
    private void SetInstallerMode(InstallerMode mode)
    {
        if (_installerMode == mode || IsBusy) return;
        // Validate the route transition before mutating the view model's mode.
        _wizard.SetMode(mode);
        _installerMode = mode;
        InvalidatePlan(WizardStep.Disclaimer, clearCommunity: true);
        ZipArchives.Clear();
        RebuildWizardSteps();
        OnPropertiesChanged(
            nameof(IsFullInstallation),
            nameof(IsAndrewUpdateOnly),
            nameof(CurrentStepNumber),
            nameof(CanStartInstallation),
            nameof(ZipArchiveCount),
            nameof(HasArchiveInputs),
            nameof(IsExitAction),
            nameof(ZipFolderLabel),
            nameof(ZipFolderHint),
            nameof(ZipFolderLocationHint),
            nameof(ZipFolderEmptyStatus),
            nameof(InstallLabel),
            nameof(CurrentTitle),
            nameof(CurrentDescription),
            nameof(ReadyBanner));
        SetStatus(
            _localization.GetText(mode switch
            {
                InstallerMode.FullInstallation => "Status.Mode.Full",
                InstallerMode.AndrewUpdateOnly => "Status.Mode.AndrewOnly",
                _ => "Status.Ready"
            }),
            string.Empty);
        RefreshWizardState();
    }

    private void RebuildWizardSteps()
    {
        Steps.Clear();
        foreach (var step in _wizard.Route.Where(step => step != WizardStep.Disclaimer))
        {
            Steps.Add(new WizardStepItemViewModel(
                step,
                _wizard.GetDisplayNumber(step),
                $"Step.{step}",
                $"Step.{step}.Description",
                _localization));
        }
    }

    private void OnArchivesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsBusy) CancelOperation();
        InvalidatePlan(WizardStep.ZipFolder);
    }

    private void InvalidatePlan(WizardStep inputStep, bool clearCommunity = false)
    {
        _inputRevision++;
        _inputsScanned = false;
        _reviewReady = false;
        _allowMissingRequired = false;
        _andrewUpdate = null;
        _reviewInstalledVersion = null;
        _reviewNewVersion = null;
        _allScanResults = [];
        _completedSummary = string.Empty;
        if (clearCommunity)
        {
            _h145 = null;
            _andrewPackage = null;
            _communityInventory = [];
            RefreshH145Properties();
        }
        RebuildPackageRows();
        RebuildCommunityPackageRows();
        // Embedded workflows start at archives; simulator input lives in the shell.
        _wizard.InvalidateAfter(_wizard.Route.Contains(inputStep) ? inputStep : WizardStep.ZipFolder);
        OnPropertiesChanged(nameof(ZipArchiveCount), nameof(HasArchiveInputs), nameof(CanStartInstallation),
            nameof(CanMoveNext), nameof(NextLabel), nameof(IsExitAction), nameof(ReviewItems), nameof(ReviewNotes),
            nameof(ReviewVersions), nameof(ReadyBanner), nameof(CompletedSummary), nameof(CompletedPaths), nameof(HasCompletedPaths));
    }

    private void HandleCommandFailure(Exception exception)
    {
        if (exception is OperationCanceledException)
            SetStatus(_localization.GetText("Status.Cancelled"), string.Empty);
        else HandleError(exception);
    }

    private void HandleError(Exception exception)
    {
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(exception, "Installer");
        var code = exception is InstallerException installer ? installer.Code : "APP-001";
        SetStatus($"{code}: {exception.Message}", _engine.LogDirectory, "#F46D75");
        _dialogs.ShowError(AppTitle, $"{code}{Environment.NewLine}{exception.Message}{Environment.NewLine}{Environment.NewLine}{_engine.LogDirectory}");
    }

    private void OnWizardChanged(object? sender, EventArgs e)
    {
        RefreshWizardState();
        if (!IsBusy) SetStatus(_localization.GetText($"Status.Step.{CurrentStep}"), string.Empty);
    }

    private void RefreshWizardState()
    {
        foreach (var item in Steps)
        {
            item.IsActive = item.Step == CurrentStep;
            item.IsComplete = (int)item.Step < (int)CurrentStep;
            item.IsEnabled = _wizard.CanNavigateTo(item.Step);
        }
        OnPropertiesChanged(nameof(CurrentStep), nameof(IsInstallingStep), nameof(CurrentStepNumber), nameof(CurrentTitle), nameof(CurrentDescription), nameof(CanMoveNext), nameof(CanStartInstallation), nameof(NextLabel), nameof(IsExitAction), nameof(ReviewItems), nameof(ReviewNotes), nameof(ReviewVersions));
        RaiseCommandStates();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        foreach (var step in Steps) step.RefreshText();
        if (_scanResults.Count > 0) RebuildPackageRows();
        if (_communityInventory.Count > 0) RebuildCommunityPackageRows();
        OnPropertiesChanged(string.Empty);
    }

    private void UpdateElapsedTime() => ElapsedTime = $"{_stopwatch.Elapsed:hh\\:mm\\:ss}";

    private void SetStatus(string message, string detail, string color = "#2997FF")
    {
        _statusMessage = message;
        _statusDetail = detail;
        _statusMessageColor = color;
        OnPropertiesChanged(nameof(StatusMessage), nameof(StatusDetail), nameof(StatusMessageColor));
    }

    private void RaiseCommandStates()
    {
        ((RelayCommand)BackCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)NextCommand).RaiseCanExecuteChanged();
        ((RelayCommand)BrowseCommunityCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)ScanAgainCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)StartInstallationCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CancelCommand).RaiseCanExecuteChanged();
        ((RelayCommand)OpenLogCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)CheckForUpdatesCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ExitCommand).RaiseCanExecuteChanged();
    }

    private bool ShouldExitCurrentStep =>
        _installerMode == InstallerMode.FullInstallation &&
        (CurrentStep switch
        {
            WizardStep.ZipFolder => InstallationFlowPolicy.ShouldExitBeforeAddingInputs(_communityInventory, ZipArchives.Count, InScope, WantedVoice),
            WizardStep.PackageCheck => InstallationFlowPolicy.ShouldExitAfterScan(_scanResults, _andrewUpdate, _inputsScanned, InScope, WantedVoice),
            _ => false
        });

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wizard.Changed -= OnWizardChanged;
        ZipArchives.CollectionChanged -= OnArchivesChanged;
        _localization.CultureChanged -= OnCultureChanged;
        _elapsedTimer.Stop();
        _downloadTimer.Stop();
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        if (_ownsEngine && _engine is IDisposable disposable) disposable.Dispose();
        if (_applicationUpdates is IDisposable updateDisposable) updateDisposable.Dispose();
        GC.SuppressFinalize(this);
    }
}
