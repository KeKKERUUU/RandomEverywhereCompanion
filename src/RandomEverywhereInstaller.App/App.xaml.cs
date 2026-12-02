using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Localization;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Localization;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App;

public partial class App : Application
{
    private bool _applicationStarted;
    private readonly FatalExitCoordinator _fatalExit = new();
    private CompanionViewModel? _companion;
    private ApplicationInstanceGuard? _instance;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, failure) => RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(failure.Exception, "Host/task");

        try
        {
            var userContext = StartupPhase.Measure("startup/desktop-identity", InteractiveUserContext.Capture);
            if (e.Args.Contains("--verify-user-context", StringComparer.Ordinal))
            {
                // Read-only uninstaller probe: no settings/log/profile access before this result.
                Shutdown(userContext.CanUseProfile(allowElevation: true) ? 0 : InteractiveUserContext.DeniedExitCode);
                return;
            }
            if (e.Args.Contains("--remove-autostart", StringComparer.Ordinal))
            {
                if (!userContext.CanUseProfile(allowElevation: true))
                { Shutdown(InteractiveUserContext.DeniedExitCode); return; }
                var settings = RandomEverywhereInstaller.Infrastructure.Companion.CompanionSettingsStore.CreateDefault().Load();
                RandomEverywhereInstaller.Infrastructure.Companion.SimulatorAutostartService.RemoveEntries((settings.StartupProfileFolders ?? []).Values);
                Shutdown(0);
                return;
            }
            if (!userContext.CanUseProfile())
            {
                var localization = CreateLocalization(); // Embedded resources only; no stored preferences.
                var language = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                localization.SetCulture(localization.SupportedCultures.FirstOrDefault(culture => culture.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase)) ?? "en-US");
                MessageBox.Show(localization.GetText("C.Identity.NormalUserRequired"), AppEdition.ProductName, MessageBoxButton.OK, ErrorNotificationSound.Shared.NextImage());
                Shutdown(InteractiveUserContext.DeniedExitCode);
                return;
            }
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.EnableAutomaticErrors();
            if (ApplicationUpdateBootstrapper.IsApplyRequest(e.Args))
            {
                var exitCode = ApplicationUpdateBootstrapper.ApplyAndRestart(e.Args);
                if (exitCode != 0)
                {
                    DiagnosticLogExport.OfferAfterFailure(FatalTexts.T("C.Fatal.UpdateTitle", "Update error"),
                        FatalTexts.T("C.Fatal.UpdateText", "The application update could not be applied. The current executable was preserved whenever replacement did not complete.") + "\n\n" +
                        ApplicationUpdateBootstrapper.FailureDetails, ApplicationUpdateBootstrapper.FailureDetails);
                }
                Shutdown(exitCode);
                return;
            }

            _instance = ApplicationInstanceGuard.TryAcquire();
            if (_instance is null)
            {
                // The user opened it again: bring the running window forward (minimized or in the tray) instead of complaining.
                // A launch by the simulator stays silent.
                if (!e.Args.Contains("--from-msfs", StringComparer.Ordinal) && !ApplicationInstanceGuard.SignalRunningInstance())
                    MessageBox.Show("Random & Everywhere Companion is already running.", AppEdition.ProductName);
                Shutdown(0);
                return;
            }
            await StartApplicationAsync(e.Args);
        }
        catch (Exception exception)
        {
            if (e.Args.Contains("--verify-user-context", StringComparer.Ordinal) || e.Args.Contains("--remove-autostart", StringComparer.Ordinal))
            { Shutdown(InteractiveUserContext.DeniedExitCode); return; }
            BeginFatalExit(exception, true);
        }
    }

    static App()
    {
        CompanionViewModel.SystemUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        // exe.xml of the simulators declares windows-1252; .NET needs the code page provider to read it (Start with MSFS failed without it).
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    private async Task StartApplicationAsync(IReadOnlyCollection<string> arguments)
    {
        var localization = CreateLocalization();
        var window = StartupPhase.Measure("startup/window", () => new CompanionWindow(localization));
        MainWindow = window;
        var fromSimulator = arguments.Contains("--from-msfs", StringComparer.Ordinal);
        if (!fromSimulator) window.Show();
        await StartupPhase.RunAsync("startup/update-cleanup", () => { ApplicationUpdateBootstrapper.CleanupPreviousExecutable(); return true; });
        if (window.IsClosed) return;
        var loaded = await StartupPhase.RunAsync("startup/settings", () =>
        {
            var store = CompanionSettingsStore.CreateDefault();
            return (Store: store, Settings: store.Load());
        });
        if (window.IsClosed) return;
        var engine = new InstallerEngine(AppEdition.RuntimeDirectoryName);
        var updateViewModel = CreateInstaller(localization, engine);
        var companion = StartupPhase.Measure("startup/view-model", () => new CompanionViewModel(localization, engine, updateViewModel,
            settingsStore: loaded.Store, initialSettings: loaded.Settings));
        _companion = companion;
        updateViewModel.IsBuildPinned = () => companion.KeepCurrentBuild;
        updateViewModel.UpdateSetupStarted += companion.RememberUpdateNotes;
        companion.BasepackInstallDownload = (mission, archive, progress, token) =>
            companion.BasepackSoundFactory().DownloadPackageAsync(mission, archive, progress, token, companion.DataStoragePath);
        companion.ConfigureDiagnosticRecovery(RandomEverywhereInstaller.Diagnostics.DiagnosticRecovery.DefaultRoot);
        var initialization = companion.InitializeAsync();
        window.AttachViewModel(companion);
        updateViewModel.ExitRequested += (_, _) => window.CloseAfterUpdate();
        companion.InstallerRequested += async mode =>
        {
            var viewModel = CreateInstaller(localization, engine);
            viewModel.IsBuildPinned = () => companion.KeepCurrentBuild;
            try
            {
                await viewModel.PrepareCompanionWorkflowAsync(companion.CommunityPath,
                    companion.IsMsfs2020 ? SimulatorType.Msfs2020 : SimulatorType.Msfs2024, mode, companion.RequestedScope, companion.RequestedExtraPackages);
                if (companion.IsDisposed) return;
                viewModel.IsSetupWizard = companion.IsSetupActive;
                viewModel.BeforeCompletion = () => companion.RunSoundIntegrationBeforeCompletionAsync(viewModel.CommunityPath);
                viewModel.MissionVersionNote = companion.MissionVersionNote;
                viewModel.MissionVersionChecker = companion.CheckMissionVersionNoteAsync;
                _ = viewModel.RefreshMissionVersionNoteAsync();
                if (companion.TakeInstallerPreload() is { } preload) viewModel.AcceptZipDrop([preload]);
                if (mode == InstallerMode.FullInstallation && (companion.IsSetupActive || companion.RequestedScope == PackageScope.Voices))
                {
                    // The wizard ends here: with everything installed there is nothing to wait for; otherwise say what is missing.
                    if (companion.IsSetupActive && viewModel.CommunityComplete) { companion.NoteSetupNothingToInstall(); return; }
                    if (!viewModel.CommunityComplete) viewModel.ShowSetupIntro(string.Empty);
                }
                await window.ShowInstallerAsync(viewModel);
                companion.NoteInstallerOutcome(viewModel.ReachedCompletion);
            }
            catch (Exception exception)
            {
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(exception);
                MessageBox.Show(exception.Message, AppEdition.ProductName, MessageBoxButton.OK, ErrorNotificationSound.Shared.NextImage());
            }
            finally { viewModel.Dispose(); }
        };
        MainWindow = window;
        companion.MissionUpdateReady += async file =>
        {
            using var viewModel = CreateInstaller(localization, engine);
            viewModel.IsBuildPinned = () => companion.KeepCurrentBuild;
            await viewModel.PrepareCompanionWorkflowAsync(companion.CommunityPath,
                companion.IsMsfs2020 ? SimulatorType.Msfs2020 : SimulatorType.Msfs2024, InstallerMode.AndrewUpdateOnly);
            await viewModel.ReviewDownloadedMissionAsync(file);
            if (companion.IsDisposed) return;
            // The user already confirmed once: the verified update installs without the second summary page.
            var shown = window.ShowInstallerAsync(viewModel);
            if (await viewModel.InstallReviewedAsync().ConfigureAwait(true)) viewModel.RequestExit();
            await shown;
        };
        companion.LaunchedFromMsfs = arguments.Contains("--from-msfs", StringComparer.Ordinal);
        var tray = new TrayIconService(window, localization.GetText("C.Tray.Open"), localization.GetText("Action.Exit"), AppEdition.ProductName, window.ExitApplication);
        companion.TrayIconChanged += on => { if (on) tray.Show(); else tray.Hide(); };
        companion.ExitRequested += () => window.Dispatcher.Invoke(window.ExitApplication);
        window.HiddenToTray += () => tray.Notify(AppEdition.ProductName, localization.GetText("C.Tray.Hidden"));
        companion.PoolEditorRequested += model =>
            new RandomVoicesWindow(model, key => localization.GetText(key)) { Owner = window }.ShowDialog() == true;
        companion.MissionSettingsRequested += request =>
            new MissionSettingsWindow(request.Model, key => localization.GetText(key), request.SimulatorRunning, request.Save, request.ExportFile, request.ImportFile) { Owner = window }.ShowDialog();
        companion.SpeechTrainingRequested += () =>
            new SpeechTrainingWindow(companion) { Owner = window }.ShowDialog() == true;
        companion.MappingPicker += rows =>
            new MappingPacksWindow(rows, key => localization.GetText(key)) { Owner = window }.ShowDialog() == true;
        if (companion.TrayIcon) tray.Show();
        _instance?.ListenForActivation(tray.Restore);
        window.Closed += (_, _) => { tray.Dispose(); updateViewModel.Dispose(); engine.Dispose(); };
        if (companion.ShouldStartHidden)
        {
            // Started by the simulator: the program waits in the notification area instead of covering the sim.
            window.ShowInTaskbar = false; window.WindowState = WindowState.Minimized; window.Show(); window.Hide();
        }
        else if (!window.IsVisible) window.Show();
        await initialization;
        if (!window.IsClosed) window.EnableInstalledChangelog(companion, fromSimulator, tray, CompanionViewModel.RunningBuildKey);
        _applicationStarted = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }

    private static JsonLocalizationService CreateLocalization()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return new JsonLocalizationService(culture => assembly.GetManifestResourceStream(
            $"RandomEverywhereInstaller.App.Localization.{culture}.json")
            ?? throw new InvalidOperationException($"Missing localization resource: {culture}"));
    }

    private static MainWindowViewModel CreateInstaller(ILocalizationService localization, InstallerEngine engine) =>
        new(localization, new WizardState(), new WindowsFolderPickerService(),
            new WindowsDialogService(localization), engine, ApplicationUpdateServiceFactory.Create(), ownsEngine: false);

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        BeginFatalExit(e.Exception, !_applicationStarted);
    }

    private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            BeginFatalExit(exception, !_applicationStarted, showDialog: false);
            // The CLR may terminate immediately after this handler returns.
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync().GetAwaiter().GetResult();
        }
    }

    private void BeginFatalExit(Exception exception, bool startup, bool showDialog = true)
    {
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write("[ERROR] Fatal application error: " + exception);
        RandomEverywhereInstaller.App.ViewModels.CompanionViewModel.SaveLogForFatalExit();
        _ = _fatalExit.RunAsync(
            () => { if (showDialog) ReportFatalStartupError(exception, startup); else CaptureFatalDiagnostics(exception); },
            () =>
            {
                if (!Dispatcher.CheckAccess())
                    return Dispatcher.InvokeAsync(CleanupAfterFatalAsync).Task.Unwrap();
                return CleanupAfterFatalAsync();
            },
            () => Shutdown(1));
    }

    private async Task CleanupAfterFatalAsync()
    {
        if (MainWindow is CompanionWindow window) await window.PrepareFatalExitAsync();
        else if (_companion is not null)
        {
            _companion.RequestFatalCancellation();
            await _companion.DisposeAsync();
        }
        await RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync().ConfigureAwait(false);
    }

    private static void ReportFatalStartupError(Exception exception, bool startup = true)
    {
        var details = CaptureFatalDiagnostics(exception);
        DiagnosticLogExport.OfferAfterFailure(startup ? FatalTexts.T("C.Fatal.StartupTitle", "Startup error") : FatalTexts.T("C.Fatal.RuntimeTitle", "Unexpected application error"),
            (startup ? FatalTexts.T("C.Fatal.StartupText", "{0} could not start.", AppEdition.ProductName) : FatalTexts.T("C.Fatal.RuntimeText", "{0} encountered an unexpected runtime error.", AppEdition.ProductName)) + "\n\n" +
            FatalTexts.T("C.Fatal.Detail", "Error: {0}\n\nThe application will close automatically within {1} seconds. Recovery backups are retained. ", exception.Message, FatalExitCoordinator.DeadlineSeconds) +
            (RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.IsConfigured
                ? FatalTexts.T("C.Fatal.ReportsRequested", "Automatic error reports are requested in {0}. Saving is best effort and cannot extend the fatal-exit deadline.", RandomEverywhereInstaller.Diagnostics.DiagnosticTranscript.DefaultRoot)
                : FatalTexts.T("C.Fatal.ReportsUnavailable", "Automatic error capture is unavailable because the user profile has not been verified.")), details);
    }

    internal static string CaptureFatalDiagnostics(Exception exception)
    {
        var details =
            $"TimestampUtc: {DateTime.UtcNow:O}{Environment.NewLine}Version: {AppEdition.DisplayVersion}{Environment.NewLine}" +
            $"OS: {Environment.OSVersion}{Environment.NewLine}" +
            $"ProcessArchitecture: {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}{Environment.NewLine}" +
            $"Framework: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}{Environment.NewLine}" +
            $"BaseDirectory: {AppContext.BaseDirectory}{Environment.NewLine}" +
            ExecutionDiagnostics.Capture() + Environment.NewLine +
            $"FatalExit: cancellation requested; deadline {FatalExitCoordinator.DeadlineSeconds}s; recovery files retained.{Environment.NewLine}" +
            exception;
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(details, "Host/Fatal", true);
        return RandomEverywhereInstaller.Diagnostics.BoundedLogBuffer.Sanitize(details, 65536);
    }
}
