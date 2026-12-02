using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Localization;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    // Fixtures use temporary settings and storage. Native prompts and worker IPC have explicit isolated scenarios.
    private static readonly List<Exception> Unhandled = [];

    private static void MaximizedBounds()
    {
        Check(WindowWorkArea.RelativeBounds(new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040)) == new Rect(0, 0, 1920, 1040), "Bottom taskbar is covered");
        Check(WindowWorkArea.RelativeBounds(new Rect(-1920, 0, 1920, 1080), new Rect(-1880, 0, 1880, 1080)) == new Rect(40, 0, 1880, 1080), "Secondary monitor left taskbar offset was lost");
        Check(WindowWorkArea.RelativeBounds(new Rect(1920, -1440, 2560, 1440), new Rect(1920, -1380, 2560, 1380)) == new Rect(0, 60, 2560, 1380), "Scaled monitor top taskbar offset was lost");
    }

    private static void MissionUpdateEntry()
    {
        var service = new FakeMissionUpdates();
        using var f = new Fixture(savedCommunity: true, missionUpdates: service);
        string? page = null;
        f.Vm.OptionsRequested += value => page = value;
        RunCommand(f.Vm.UpdateMissionCommand);
        Check(page == "MissionUpdate" && service.Checks == 0 && service.Downloads == 0, "Opening updates caused network work or opened the manual picker");
        RunCommand(f.Vm.CheckMissionUpdateCommand);
        Check(service.Checks == 0 && !f.Vm.HasMissionUpdate, "Missing primary was ignored");
        Check(f.Vm.Status == f.Vm.L["C.MissionUpdate.Missing"], "Missing-primary guidance was not shown");
    }

    private static void MissionUpdateConfirmation()
    {
        var service = new FakeMissionUpdates();
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(savedCommunity: true, missionUpdates: service, dialogs: dialogs);
        var package = Path.Combine(f.WorkFolder, "hpg-airbus-h145-z-andrew-mission-pack");
        var mission = Path.Combine(package, "hpgmission", "RANDOM AND EVERYWHERE");
        Directory.CreateDirectory(mission);
        File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(package, "layout.json"), "{}");
        var path = Path.Combine(mission, "everywhere_all.json");
        var original = "{\"id\":\"HEMSRandE\",\"title\":\"HEMS RANDOM AND EVERYWHERE MISSIONS 0.997 169.9\"}";
        File.WriteAllText(path, original);
        RunCommand(f.Vm.CheckMissionUpdateCommand);
        Check(service.Checks == 1 && f.Vm.HasMissionUpdate && f.Vm.MissionUpdateNotes == "Fixture release notes", "Release or notes were lost");
        RunCommand(f.Vm.DownloadMissionUpdateCommand);
        Check(dialogs.Confirmations == 1 && service.Downloads == 0, "Rejected confirmation still downloaded a mission");
        Check(File.ReadAllText(path) == original, "Checking a release changed the installed mission");
    }

    private sealed class WritingMissionUpdates : IMissionUpdateService
    {
        public Task<MissionUpdateInfo> CheckAsync(CancellationToken token) => new FakeMissionUpdates().CheckAsync(token);
        public async Task<string> DownloadAsync(MissionUpdateInfo info, string path, IProgress<ApplicationUpdateProgress>? progress, CancellationToken token)
        { await File.WriteAllTextAsync(path, "{}", token); return "fixture"; }
    }

    private static void FreshInstallPreloadsMission()
    {
        var dialogs = new RejectingDialogs { Result = true };
        using var f = new Fixture(savedCommunity: true, missionUpdates: new WritingMissionUpdates(), dialogs: dialogs);
        string? seen = null; var existed = false;
        f.Vm.InstallerRequested += _ => { seen = f.Vm.TakeInstallerPreload(); existed = seen is not null && File.Exists(seen); return Task.CompletedTask; };
        RunCommand(f.Vm.InstallCommand);
        Check(dialogs.Confirmations == 1, "A fresh installation must ask once before downloading the mission");
        Check(seen is not null && existed, "The verified mission was not handed to the installer");
        Check(f.Vm.TakeInstallerPreload() is null && !File.Exists(seen!), "The downloaded mission was not cleaned up after the installer closed");
    }
    private sealed class FakeMissionUpdates : IMissionUpdateService
    {
        public int Checks, Downloads;
        public Task<MissionUpdateInfo> CheckAsync(CancellationToken token)
        {
            Checks++;
            return Task.FromResult(new MissionUpdateInfo(new("0.997", "169.45", null), "v0.997-169.45", "Fixture release notes",
                new Uri("https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/v0.997-169.45/everywhere_all.json"), 100, null, "Fixture"));
        }
        public Task<string> DownloadAsync(MissionUpdateInfo info, string path, IProgress<ApplicationUpdateProgress>? progress, CancellationToken token)
        { Downloads++; throw new InvalidOperationException("This test must not download."); }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // The tests never use the data folder of the installed program.
        Environment.SetEnvironmentVariable("RE_COMPANION_DATA_ROOT", Path.Combine(Path.GetTempPath(), "re-test-data-" + Guid.NewGuid().ToString("N")[..8]));
        Environment.SetEnvironmentVariable("RE_TEST_SIMULATOR_PROBE", "off");
        try { args = TestRun.Configure(args); }
        catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return 2; }
        if (args is ["--choice-fixture", var title, var accept]) return RunChoiceFixture(title, bool.Parse(accept));
        if (args.Length >= 2 && args[0] is "--fatal-fixture" or "--owned-idle" or "--owned-grandchild") return ExitFixture(args);
        if (args.Contains("--crew-worker-smoke", StringComparer.Ordinal)) return CrewWorkerSmoke().GetAwaiter().GetResult();
        if (args.Contains("--diagnostic-recovery-worker-smoke", StringComparer.Ordinal)) return RecoveryWorkerSmoke().GetAwaiter().GetResult();
        if (args.Contains("--error-transcript-worker-smoke", StringComparer.Ordinal)) return ErrorTranscriptWorkerSmoke().GetAwaiter().GetResult();
        string[] supportedModes = ["--piper-ui-smoke", "--tooltip-ui-smoke", "--sound-integration-ui-smoke", "--installer-progress-tests", "--startup-window-tests", "--startup-worker-tests", "--window-warning-tests", "--attribution-tests", "--build-identity-tests", "--basepack-source-ui-tests", "--diagnostic-recovery-ui-tests", "--error-transcript-ui-tests", "--update-notes-log-tests"];
        var catalogWindow = args is ["--archived-catalog-window", _, _, _, _];
        if (!catalogWindow && (args.Length > 1 || args.Any(arg => !supportedModes.Contains(arg, StringComparer.Ordinal))))
        { Console.Error.WriteLine("Unknown or conflicting test arguments: " + string.Join(" ", args)); return 2; }
        // Do not instantiate the production App: Application queues OnStartup on its
        // dispatcher even without Run(), which would enter the real bootstrapper.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[] { "Colors", "Theme" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/RandomAndEverywhereCompanion;component/Themes/{resource}.xaml", UriKind.Relative)
            });
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        if (catalogWindow) { ArchivedCatalogWindow(args[1], args[2], args[3], args[4]); return 0; }
        if (args.Contains("--piper-ui-smoke", StringComparer.Ordinal)) return PiperUiSmoke(app);
        if (args.Contains("--tooltip-ui-smoke", StringComparer.Ordinal)) return TooltipUiSmoke(app);
        if (args.Contains("--sound-integration-ui-smoke", StringComparer.Ordinal)) return SoundIntegrationUiSmoke(app);
        Dispatcher.CurrentDispatcher.UnhandledException += (_, args) =>
        {
            Unhandled.Add(args.Exception);
            args.Handled = true;
        };
        (string Name, Action Test)[] tests =
        [
            ("Automatic and explicit saves recover from log directory preparation failures", LogPreparationFailureRecovers),
            ("Native choice fallback accepts defaults and cancels in an isolated process", NativeChoiceFallback),
            ("Selected translation updates and archives through the real voice worker", SelectedTranslationUpdatesThroughWorker),
            ("Translated pack commands confirm prerequisites and import only after a refreshed English version", PackUpdateCommandsUseEnglish),
            ("Unanswered speech command is visible until the next acknowledgement in each language", SpeechTimeoutFeedback),
            ("Automatic complete error-report status is readonly and localized", ErrorTranscriptStatusIsReadOnlyAndLocalized),
            ("Worker diagnostic frames retain full text source and timestamps", WorkerTranscriptFramesRetainWholeEntries),
            ("Startup worker phases remain measurable and do not block input", StartupWorkerPhases),
            ("Startup controlled measurements report inventory with runtime deferred", StartupControlledMeasurements),
            ("Every inventory phase yields the dispatcher while the starting page remains visible", StartupInventoryRemainsResponsive),
            ("Closing during initialization cancels and joins work before disposal", StartupCancellationJoinsWork),
            ("Inventory failures keep their error instead of claiming readiness", StartupFailureRemainsVisible),
            ("Bootstrap shell shows Starting before settings are available", StartupBootstrapShell),
            ("First-run and returning profile discovery stay isolated and responsive", StartupDiscoveryIsIsolatedAndResponsive),
            ("Minimum shell layouts retain action and status bars at scaled work areas", MinimumWindowLayouts),
            ("Simultaneous localized warnings cannot consume shell action space", WindowWarningsRetainActionSpace),
            ("Compact warning panel retains localized details and repair commands", CompactWarningsRetainDetailsAndActions),
            ("Mission actions scroll to the last command in short work areas", MissionActionsRemainReachable),
            ("Options overflow scrolls without unbounding voice lists", OptionsOverflowRemainsBounded),
            ("Native min/max handling preserves the current-monitor minimum tracking size", NativeTrackingMinimumIsEnforced),
            ("Options Back retains every main and nested caller", ContextualOptionsBack),
            ("Crew button and computed texts follow crew and language (issue 154)", ManageVoicesButtonFollowsCrewAndLanguage),
            ("Speech culture follows the speech language (issue 150)", SpeechCultureFollowsLanguage),
            ("Choose fallback confirms once without dispatching to itself (issue 122)", ChooseFallbackConfirmsOnce),
            ("The snapshot timer stops when the view model is disposed (issue 123)", SnapshotTimerStopsOnDispose),
            ("The automatic log save survives an unusable data folder (issue 120)", AutomaticLogSaveSurvivesUnusableDataFolder),
            ("A failed application check reads as unreachable and keeps its cause (issue 124)", FailedApplicationCheckReadsAsUnreachable),
            ("A successful sound maintenance closes the real window waiting for the exit (issue 121)", SoundMaintenanceExitClosesTheRealWindow),
            ("A refused close keeps the pending exit request (issue 121)", RefusedCloseKeepsPendingExit),
            ("A disposed view model is collectable (issue 123)", DisposedViewModelIsCollectable),
            ("A corrupt optional language file does not stop the Companion (issue 137)", CorruptOptionalLanguageFileDoesNotStopTheCompanion),
            ("Wizard texts follow a language change (issue 154)", SetupTextsFollowTheLanguage),
            ("Mission settings catalogue, defaults and out-of-list values (issue 153)", MissionSettingsCatalogueAndDefaults),
            ("Mission settings texts are translatable with English fallback (issue 153)", MissionSettingsTextsAreTranslatable),
            ("CICERS OSM is a locked choice of the OpenStreetMap service option (issue 163)", CicersOsmChoiceIsLocked),
            ("Cancel of the voice command switch (issue 149)", CancelSpeechOnlyWhileSwitching),
            ("Default device text follows the language (issue 154 C11)", DefaultDeviceTextFollowsLanguage),
            ("Actor preview selects eligible pool voices without changing the assignment", ActorPreviewUsesEligiblePool),
            ("Unedited audio is not pending and discard clears it (issue 154)", UneditedAudioIsNotPending),
            ("Failed train checks each log one warning and mark the update row", TrainCheckLogsOneWarningPerFailure),
            ("Background mission check ignores pending audio edits", QuietMissionCheckIgnoresPendingAudioEdits),
            ("Main audio sliders share aligned row geometry", SoundLevelRowAlignment),
            ("Recorded packs remain selectable and WAVs fill their viewport", RecordedPackViewport),
            ("Options headings remain larger and bolder than body text", OptionsSectionHierarchy),
            ("Mission sound verification failures stay visible independently of map errors", MissionSoundErrorsRemainVisible),
            ("Map recovery survives cleanup and blocks migration or automatic exit", MapRecoveryLifecycleAndCleanup),
            ("Crew typography and every Audio tab explanation stay consistent", CrewTypographyAndAudioTabGuidance),
            ("Shared commands contain operational failures and preserve retry state", SharedCommandBoundaries),
            ("World revision reloads after counter IO recovery", WorldRevisionReloadsAfterIoRecovery),
            ("Storage recovery runs with optional sound checks disabled", StorageRecoveryIgnoresOptionalChecks),
            ("Storage recovery waits for MSFS before completing automatic exit", StorageRecoveryDefersAutomaticExit),
            ("Storage recovery conflict keeps the app open and supports retry", StorageRecoveryConflictKeepsAppOpen),
            ("Pending storage transactions block data-root migration", StorageRecoveryBlocksMigration),
            ("Unknown world recovery blocks exit and migration visibly", StorageRecoveryUnknownWorldEvidence),
            ("Pending world recovery blocks audio migration", StorageRecoveryBlocksAudioMigration),
            ("Terminal journals allow migration; unresolved sessions block it", StorageRecoveryTerminalSessionMigration),
            ("Wizard input changes revoke downstream review and consent", WizardInputInvalidation),
            ("Wizard rows carry Required/Optional and an empty installation page says nothing to install (issue 110)", WizardRequirementTagsAndNothingToInstall),
            ("Installer progress is immediate localized and responsive during synchronous preparation", InstallerProgressIsImmediateAndResponsive),
            ("Partial installation visibly names untouched files instead of reporting full success", InstallerPartialSummaryIsVisible),
            ("Installer failure and cancellation clear progress without stale success", InstallerProgressFailureAndCancellation),
            ("Wizard picker detection scan and download failures stay recoverable", WizardCommandOperationalFailures),
            ("Overlap snapshots follow worker migration and tolerate invalid numeric input", OverlapSnapshotCompatibility),
            ("Data storage changes preserve old data and block retained recovery", DataStorageChangeSafety),
            ("Interactive identity gates prevent alternate-account profile work", InteractiveUserOwnershipIsEnforced),
            ("Voluntary audio stop does not trigger simulator-exit shutdown", SimulatorExitDoesNotFollowAudioStop),
            ("Crew preset UI confirms destructive actions and preserves unsaved edits", CrewPresetUiConfirmation),
            ("Named crew controls fit all five languages without hiding actor rows", CrewPresetTranslatedLayout),
            ("Sound maintenance delays automatic exit and retains recovery errors", SoundMaintenanceBlocksExit),
            ("Basepack recovery runs with optional sound checks disabled", BasepackRecoveryIgnoresOptionalCheckSwitch),
            ("Basepack recovery defers for the simulator and delays automatic exit", BasepackRecoveryDefersAndBlocksAutomaticExit),
            ("Basepack recovery blocks data migration and survives ordinary backup cleanup", BasepackRecoveryBlocksStorageAndSurvivesCleanup),
            ("Basepack sound updates recover interrupted transactions before planning", BasepackUpdateRecoversBeforePlanning),
            ("Unconfirmed audio stop blocks disconnected mutations", UnconfirmedStopBlocksMutation),
            ("Shared tooltips preserve readable colors and wrapping", TooltipContrast),
            ("Choice identity survives binding subscriptions and translated labels", ChoiceIdentity),
            ("Installed worker sidecars are complete and hash verified without writes", InstalledPayloadIntegrity),
            ("Piper selection survives recycling, filters and completed installs", PiperSelection),
            ("Piper previews restrict paths, bytes and response formats", PiperPreviewValidation),
            ("Fatal exits terminate the owned tree and release file locks", FatalExitReleasesOwnedProcesses),
            ("Duplicate simulator startup is rejected without a stale guard", SingleInstanceGuard),
            ("Simulator autostart requires explicit confirmation", AutostartConfirmation),
            ("Storage cancellation keeps files and settings unchanged", StorageChangeCancelled),
            ("Storage switch preserves both roots and records the old path", StorageChangePreservesExistingData),
            ("Storage cannot be moved inside selected Community", StorageChangeRejectsCommunity),
            ("Community selection never relocates audio storage", CommunityDoesNotSelectAudioStorage),
            ("Installed updates use a verified setup without running it", SetupUpdateRouting),
            ("Storage recovery fits all languages and never starts runtime", StorageRecoveryLayout),
            ("Audio cache prune and purge UI controls and states", AudioCachePruneAndPurgeUi),
            ("Project credits and host metadata identify both Companion developers", ProjectAttribution),
            ("Numeric version and ten-character build identity remain separate", NumericVersionAndTenCharacterBuildIdentity),
            ("Tools discovers a work folder through the real options event", ToolsDiscovery),
            ("Tools preserves an existing work folder", ToolsPreservesFolder),
            ("Persistent synthetic sliders synchronize both ways", VolumeBindings),
            ("Nonlive synthetic editors disable while running and busy", SyntheticEditGates),
            ("One-click update rows and close-to-tray defaults", UpdateRowsAndTray),
            ("Errors name the real problem and the setup steps follow the voice choice", SpecificErrorsAndSetupSteps),
            ("Discard works per tab and the mission audio switch inverts the inhibit", DiscardPerTabAndMissionAudio),
            ("UI review screenshots (only with RE_UI_REVIEW)", UiReviewShots),
            ("Variant drafts require confirmation before discard", VariantDraftSafety),
            ("Welcome persistence failure is recoverable and retryable", WelcomeFailure),
            ("Welcome acceptance persists and skips the next notice", WelcomeSuccess),
            ("Synchronous shutdown is deferred and runs once", SynchronousShutdown),
            ("Asynchronous shutdown waits and contains cleanup failure", AsynchronousShutdown),
            ("Community cancellation preserves the selected simulator and path", CommunityCancellation),
            ("Embedded installer keeps file drop visible beside a full inventory", EmbeddedInstallerLayout),
            ("Audio output and radio controls fit all translated pages", AudioEditorsLayout),
            ("Audio forms stay compact, aligned and render without a runtime", CompactAudioForms),
            ("The setup sound list survives every pick and has no Andrew next to Basepack", SetupSoundListSurvivesEveryPick),
            ("Connection and audio session states remain distinct", AudioSessionStates),
            ("Actor voice list follows the voice language (issue 109)", ActorVoiceListFollowsLanguage),
            ("Shell status read-only bindings load and update at startup", ShellStatusBindings),
            ("Compiled companion shell constructs without running startup", CompanionShellConstruction),
            ("Invalid Basepack mappings show localized repair guidance", InvalidSoundMappingIsVisible),
            ("Personal speech calibration records, validates and saves only on explicit action", SpeechCalibrationWorkflow),
            ("Accepted different package versions show warnings in both inventories", AcceptedInventoryWarningIsVisible),
            ("Accepted different package versions do not flag mandatory add-on as missing", AcceptedInventoryWarningDoesNotFlagMandatoryAddonMissing),
            ("Add-ons and Updates presentation agree across all supported languages", AddonsAndUpdatesPresentationAgreeAcrossLanguages),
            ("Recovery folders are accessible without cleanup deleting their files", RecoveryFoldersAreAccessibleAndPreserved),
            ("Mission snapshots and application logs are copied for sharing", MissionLogsAreCopiedForSharing),
            ("A mission log copy held by the receiver does not block the next drag and failures are explained", MissionLogDragSurvivesAHeldCopyAndExplainsFailures),
            ("Setup final step names its work; advanced settings sit in the right column; Diagnostica has a second door (issues 87, 89)", SetupSettingsAndDiagnosticsLayoutIssues87To89),
            ("Voice commands page lists every contract action once by phase with a live indicator (issue 85)", SpeechCommandsPageListsEveryActionOnceByPhase),
            ("The application log is saved by button, by drag, on error (one minute apart) and the notices column follows the dotted tab", AppLogIsSavedAutomaticallyAndNoticesFollowTheDot),
            ("Translated audio terminology distinguishes text packs and crew presets", AudioTerminologyDistinguishesConcepts),
            ("No page renders a control type name; voice sources are two buttons", NoPageRendersTypeNames),
            ("Simulator and audio states fit beside Connect in every language", AudioConnectionBarLayout),
            ("Audio level labels receive bounded property updates", AudioLevelNotifications),
            ("Rejected maintenance does not enter the operation engine", RejectedMaintenance),
            ("Embedded navigation exposes only actions applicable to each step", EmbeddedNavigation),
            ("Recording search filters display without changing clips or mute state", RecordingSearch),
            ("Diagnostics explains empty state and retains complete discovery warnings", DiagnosticPresentation),
            ("High-volume diagnostics stay bounded in RAM until explicit export", MemoryLogDisplayAndExplicitSave),
            ("A saved log covers the whole session (2 MB), not the four-minute tail of the snapshots", RuntimeLogArchiveCoversTheSession),
            ("Saved log references survive both startup routes without changing snapshots", SavedLogSurvivesRestart),
            ("Recovered diagnostics remain separate localized and explicitly exportable", RecoveredDiagnosticsAreSeparateAndLocalized),
            ("Unavailable recovery preserves data and cannot block shutdown", RecoveryUnavailableDoesNotBreakShutdown),
            ("Installed changelog follows the running build after update or channel change", InstalledChangelogFollowsRunningBuild),
            ("Simulator launch defers the changelog until explicit tray restore", InstalledChangelogDefersSimulatorLaunch),
            ("Offline changelog checks resource size and exact build identity", InstalledChangelogValidatesBundledIdentity),
            ("App mission and pack release notes share selectable plain-text controls", UnifiedReleaseNotesAreSelectable),
            ("Release notes never leak across versions communities failures or empty bodies", UnifiedReleaseNotesFollowTheirTarget),
            ("Current app release notes do not enable reinstall or survive failed rechecks", CurrentReleaseNotesDoNotOfferReinstall),
            ("Application update notes require the exact installed test build", TestReleaseNotesRequireCurrentBuildIdentity),
            ("Catalog decline preserves settings and the selected build stays pinned after reload", CatalogDeclineAndPin),
            ("Application update metadata and confirmation distinguish same-version test builds", SameVersionTestUpdatePreservesMetadataAndConfirmation),
            ("Application HTTP 503 preserves the localized row and diagnostic cause", ApplicationUpdateHttpFailureReachesRowAndDiagnostics),
            ("Application update configuration and unknown-build failures remain explicit", ApplicationUpdateFailuresStayExplicit),
            ("Application update factory never falls back between stable and test", ApplicationUpdateFactoryDoesNotFallBackBetweenChannels),
            ("Release channel starts on stable and changes only after the warning is accepted", ReleaseChannelNeedsConfirmation),
            ("Explicit release-note languages preserve shared text and ignore code fences", ReleaseNotesLanguages),
            ("Synthetic language mismatch is explicit and never affects recorded mode", VoiceLanguageWarning),
            ("Installer completion after shell disposal does not restart inventory", DisposedInstallerSession),
            ("Runtime labels relocalize without replacing pending audio edits", RelocalizeAudioPresentation),
            ("Catalogue filters combine locally and clear hidden download targets", CatalogueFilters),
            ("Pending audio edits require an explicit decision and preserve live levels", PendingAudioEdits),
            ("Themed prompts default to cancellation and expose their full message", SafeOperationPrompt),
            ("File picker locations are purpose-specific and never create folders", PickerLocationHistory),
            ("Diagnostic severity filtering preserves continuation details", DiagnosticSeverityFiltering),
            ("Maximized bounds respect taskbars and secondary monitor origins", MaximizedBounds)
            ,("Mission update opening and missing primary never trigger a download", MissionUpdateEntry)
            ,("Mission release confirmation gates download and preserves Community", MissionUpdateConfirmation)
            ,("Mission update shared progress cancellation and installer handoff", MissionUpdateProgressAndCancel)
            ,("Mission update header never overlaps tabs across languages and widths", MissionUpdateHeaderLayout)
            ,("Mission update preparation keeps inventory and inspection off UI", MissionUpdatePreparationResponsive)
            ,("Package errors keep path context and host error sounds are rate limited", PackageErrorAndSoundBurst)
            ,("A fresh installation preloads the verified mission", FreshInstallPreloadsMission)
            ,("First installation hands off the complete repository Basepack", FreshInstallUsesBasepackArchive)
            ,("Basepack first-install cancellation resets state and retries", BasepackDownloadCanCancelAndRetry)
            ,("Missing Basepack source is a localized nonfatal state", MissingBasepackSourceIsLocalized)
            ,("World data opens without runtime and keeps edits local until confirmed", WorldDataEntry)
        ,("Mission page shows the mission folder and reaches the world data", MissionPageEntries)
            ,("World editor fits translated forms without overlapping controls", WorldDataLayout)
            ,("Hospital database tab names the hospital and the pad separately (issue 88)", HospitalDatabaseTabNamesTheHospital)
            ,("World revision reaches both audio modes without starting runtime", WorldRevisionConfiguration)
            ,("Synthetic pack fallback respects saved choice language and English", TextPackFallbackSelection)
            ,("Synthetic pack selection follows the worker and excludes unusable packs", TextPackRuntimeSelection)
            ,("Missing archive scan errors are recoverable and retryable", CommandErrorsAreRecoverable)
,("Package list shows required first, archives marked, installed last", PackageListOrderIsRequiredFirstInstalledLast)
            ,("Windows display language selects a supported language until the user chooses", WindowsLanguageSelection)
            ,("Random voices window sorts, checks, copies and rejects foreign clipboard text", RandomVoicesEditor)
            ,("Home page is a main page and the section strip hides on it", HomePageNavigation)
            ,("The REFRESH animation is embedded and has several frames", RefreshAnimationIsEmbedded)
        ];
        if (args.Contains("--installer-progress-tests", StringComparer.Ordinal))
            tests = tests.Where(item => item.Test == (Action)InstallerProgressIsImmediateAndResponsive ||
                item.Test == (Action)InstallerPartialSummaryIsVisible || item.Test == (Action)InstallerProgressFailureAndCancellation).ToArray();
        if (args.Contains("--startup-window-tests", StringComparer.Ordinal))
            tests = tests.Where(item => item.Test == (Action)StartupWorkerPhases || item.Test == (Action)StartupInventoryRemainsResponsive ||
                item.Test == (Action)StartupCancellationJoinsWork || item.Test == (Action)StartupFailureRemainsVisible ||
                item.Test == (Action)StartupBootstrapShell || item.Test == (Action)StartupDiscoveryIsIsolatedAndResponsive || item.Test == (Action)MinimumWindowLayouts ||
                item.Test == (Action)MissionActionsRemainReachable || item.Test == (Action)OptionsOverflowRemainsBounded ||
                item.Test == (Action)NativeTrackingMinimumIsEnforced).ToArray();
        if (args.Contains("--startup-worker-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)StartupWorkerPhases).ToArray();
        if (args.Contains("--window-warning-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)WindowWarningsRetainActionSpace || item.Test == (Action)CompactWarningsRetainDetailsAndActions || item.Test == (Action)ShellStatusBindings).ToArray();
        if (args.Contains("--attribution-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)ProjectAttribution || item.Test == (Action)StorageRecoveryLayout).ToArray();
        if (args.Contains("--build-identity-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)NumericVersionAndTenCharacterBuildIdentity).ToArray();
        if (args.Contains("--basepack-source-ui-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)FreshInstallUsesBasepackArchive || item.Test == (Action)BasepackDownloadCanCancelAndRetry || item.Test == (Action)MissingBasepackSourceIsLocalized).ToArray();
        if (args.Contains("--diagnostic-recovery-ui-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)RecoveredDiagnosticsAreSeparateAndLocalized || item.Test == (Action)RecoveryUnavailableDoesNotBreakShutdown).ToArray();
        if (args.Contains("--error-transcript-ui-tests", StringComparer.Ordinal)) tests = tests.Where(item => item.Test == (Action)ErrorTranscriptStatusIsReadOnlyAndLocalized || item.Test == (Action)WorkerTranscriptFramesRetainWholeEntries || item.Test == (Action)FatalExitReleasesOwnedProcesses).ToArray();
        if (args.Contains("--update-notes-log-tests", StringComparer.Ordinal))
            tests = tests.Where(item => item.Test == (Action)MemoryLogDisplayAndExplicitSave || item.Test == (Action)SavedLogSurvivesRestart ||
                item.Test == (Action)UnifiedReleaseNotesAreSelectable || item.Test == (Action)UnifiedReleaseNotesFollowTheirTarget ||
                item.Test == (Action)CurrentReleaseNotesDoNotOfferReinstall || item.Test == (Action)ReleaseNotesLanguages).ToArray();
        tests = tests.Where(item => TestRun.Matches(item.Name)).ToArray();
        if (tests.Length == 0) { Console.Error.WriteLine("No scenarios matched the selection; no successful test run is claimed."); return 2; }
        var failures = 0;
        foreach (var (name, test) in tests)
        {
            Unhandled.Clear();
            var timer = Stopwatch.StartNew();
            var passed = false;
            try { test(); Check(Unhandled.Count == 0, "Unhandled dispatcher exception: " + string.Join(Environment.NewLine, Unhandled)); passed = true; }
            catch (Exception error) { failures++; Console.Error.WriteLine(name + ": " + error); }
            finally { TestRun.Record(name, timer, passed); }
        }
        TestRun.ReportTimings();
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed; {failures} failed.");
        return failures == 0 ? 0 : 1;
    }

    private static void DiagnosticSeverityFiltering()
    {
        const string log = "10:00:00 Ready\n10:00:01 [WARN] missing clip\nclip path\n10:00:02 [ERROR] failure\nstack detail\n10:00:03 recovered";
        Check(DiagnosticLogFilter.Apply(log, "all") == log, "All filter changed the raw log");
        var warnings = DiagnosticLogFilter.Apply(log, "warnings");
        Check(warnings.Contains("clip path") && warnings.Contains("stack detail") && !warnings.Contains("recovered"), "Warnings filter lost context or included unrelated entries");
        var errors = DiagnosticLogFilter.Apply(log, "errors");
        Check(errors.Contains("failure") && errors.Contains("stack detail") && !errors.Contains("clip path"), "Error filter mixed entry severities");
        using var f = new Fixture();
        typeof(CompanionViewModel).GetProperty("RuntimeLog")!.SetValue(f.Vm, "10:00:00 Ready");
        f.Vm.DiagnosticLevel = "errors";
        Check(f.Vm.DiagnosticText == f.Vm.L["C.Diagnostics.NoMatches"] && !f.Vm.CopyRuntimeLogCommand.CanExecute(null), "Empty filtered result has misleading content");
    }

    private static void PickerLocationHistory()
    {
        using var f = new Fixture();
        var history = new FilePickerLocations();
        var expected = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        Check(history.InitialDirectory("recorded") == expected, "Picker defaults to the launcher folder");
        Directory.CreateDirectory(f.WorkFolder);
        history.RememberFile("recorded", Path.Combine(f.WorkFolder, "selected.xml"));
        Check(history.InitialDirectory("recorded") == f.WorkFolder, "Accepted parent folder was not remembered");
        Check(history.InitialDirectory("profiles") == expected, "Unrelated picker purposes share history");
        var missing = Path.Combine(f.WorkFolder, "missing");
        Check(history.InitialDirectory("profiles", missing) == expected && !Directory.Exists(missing), "Lookup creates or selects nonexistent directories");
        Directory.Delete(f.WorkFolder);
        Check(history.InitialDirectory("recorded") == expected, "Removed remembered folder was reused");
        Check(f.Vm.WorkFolderDisplay == f.Vm.L["C.Tools.WorkFolderEmpty"], "Missing work folder has no guidance");
    }

    private static void SafeOperationPrompt()
    {
        var prompt = new OperationPrompt("Review operation", "Target: fixture only\nNo operation is executed by this test.", "Continue", "Cancel", true);
        var cancel = (Button)prompt.FindName("CancelAction");
        var accept = (Button)prompt.FindName("AcceptAction");
        Check(cancel.IsDefault && cancel.IsCancel && !accept.IsDefault, "Enter/Escape can accidentally approve a prompt");
        bool? decision = null;
        prompt.Decision += value => decision = value;
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(decision == false, "Cancel did not reject the action");
        accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(decision == true, "Explicit acceptance did not return true");
        prompt.Measure(new Size(640, 440)); prompt.Arrange(new Rect(0, 0, 640, 440)); prompt.UpdateLayout();
        Check(((TextBox)prompt.FindName("Message")).IsReadOnly && cancel.ActualHeight >= 36, "Prompt readability/control sizing regressed");
        // a long text (the notes of the installed build) scrolls inside the prompt: the Close button must stay inside the window, never pushed out of it
        var longPrompt = new OperationPrompt("Installed build notes", string.Join(Environment.NewLine, Enumerable.Range(1, 60).Select(i => "- line " + i + " of the release notes")), "", "Close", false);
        var longWindow = new Window { Content = longPrompt, Width = 680, Height = 460, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        longWindow.Show(); longWindow.UpdateLayout();
        var close = (Button)longPrompt.FindName("CancelAction");
        var closeBottom = close.TranslatePoint(new Point(0, close.ActualHeight), longPrompt).Y;
        longWindow.Close();
        Check(closeBottom <= 460 && close.ActualHeight >= 36, "A long prompt message pushes the Close button out of the window (bottom " + closeBottom + ")");
        var information = new OperationPrompt("Information", "Details", "", "Close", false);
        Check(((Button)information.FindName("AcceptAction")).Visibility == Visibility.Collapsed, "Information has an unnecessary apply action");
    }

    private static void PendingAudioEdits()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        Check(!f.Vm.HasPendingAudioEdits, "Fresh editor starts dirty");
        f.Vm.SyntheticVolume = 42;
        Check(f.Vm.HasPendingAudioEdits && !f.Vm.TestCommand.CanExecute(null) && !f.Vm.StartCommand.CanExecute(null),
            "Pending settings can be applied implicitly through playback/connect");
        Check(!f.Vm.TryLeaveAudioEdits() && f.Vm.SyntheticVolume == 42, "Rejecting discard lost edits");
        f.Vm.RecordedVolume = 27;
        dialogs.Result = true;
        Check(f.Vm.TryLeaveAudioEdits() && f.Vm.SyntheticVolume == 100 && f.Vm.RecordedVolume == 27 && !f.Vm.HasPendingAudioEdits,
            "Discard failed or reverted live recording volume");
        var sound = new RecordedSoundViewModel(1, "fixture", 2, true, "detail");
        var actor = new ActorVoiceViewModel(8, "actor") { Speed = 1.2, Pool = ["a"] };
        f.Vm.RecordedSounds.Add(sound); f.Vm.Actors.Add(actor);
        // Accepted runtime-state boundary, without launching a worker or saving files.
        typeof(CompanionViewModel).GetMethod("CaptureAudioDraft", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        sound.Enabled = false; actor.Speed = 2; actor.Pool = ["b"];
        Check(f.Vm.HasPendingAudioEdits, "Row edits were not tracked");
        Check(f.Vm.TryLeaveAudioEdits() && sound.Enabled && actor.Speed == 1.2 && actor.Pool.SequenceEqual(["a"]),
            "Discard did not restore row values");
        f.Vm.CallSign = "draft";
        f.Vm.CallSign = string.Empty;
        Check(!f.Vm.HasPendingAudioEdits, "Undoing the last edit leaves a false pending warning");
    }

    private static void CatalogueFilters()
    {
        using var f = new Fixture();
        var english = new CompanionChoice("a", "en_US · Alice", "25 MB · MIT", "en_US", "high", true);
        var german = new CompanionChoice("b", "de_DE · Eva", "10 MB · CC0", "de_DE", "low", false);
        var other = new CompanionChoice("c", "en_US · Bob", "15 MB · MIT", "en_US", "low", false);
        f.Vm.CatalogVoices.Add(english); f.Vm.CatalogVoices.Add(german); f.Vm.CatalogVoices.Add(other);
        f.Vm.CatalogVoice = german;
        f.Vm.CatalogLanguage = "en_US";
        Check(f.Vm.CatalogVoice is null && !f.Vm.InstallVoiceCommand.CanExecute(null), "Hidden voice remains a download target");
        f.Vm.CatalogQuality = "high";
        f.Vm.CatalogInstalledOnly = true;
        f.Vm.CatalogSearch = "mit";
        Check(f.Vm.FilteredCatalogVoices.Cast<CompanionChoice>().SequenceEqual([english]), "Combined filters did not use catalogue metadata");
        f.Vm.CatalogSearch = "CC0";
        Check(f.Vm.FilteredCatalogVoices.IsEmpty, "Search ignored active filters");
        f.Vm.CatalogLanguage = string.Empty; f.Vm.CatalogQuality = string.Empty;
        f.Vm.CatalogInstalledOnly = false; f.Vm.CatalogSearch = string.Empty;
        Check(f.Vm.FilteredCatalogVoices.Cast<CompanionChoice>().SequenceEqual([german, english, other]), "Reset did not restore a sorted catalogue");
        Check(f.Vm.CatalogVoices.Count == 3 && !german.Installed, "Filtering mutated installation metadata");
    }

    private static void ChoiceIdentity()
    {
        var choice = new CompanionChoice("id", "Name");
        var hash = choice.GetHashCode();
        var lookup = new HashSet<CompanionChoice> { choice };
        System.ComponentModel.PropertyChangedEventHandler handler = (_, _) => { };
        choice.PropertyChanged += handler;
        Check(choice.GetHashCode() == hash && lookup.Contains(choice), "WPF subscriptions changed item identity");
        choice.RefreshText("Translated", "New detail");
        Check(choice.GetHashCode() == hash && lookup.Contains(choice), "Display text changed item identity");
        choice.PropertyChanged -= handler;
        Check(lookup.Remove(choice), "Item cannot be removed after unbinding");
    }

    private static void RelocalizeAudioPresentation()
    {
        using var f = new Fixture();
        var device = new CompanionChoice("", f.Vm.L["C.Audio.DefaultDevice"]);
        var voice = new CompanionChoice("", f.Vm.L["C.Voice.Automatic"]);
        f.Vm.Devices.Add(device);
        f.Vm.Voices.Add(voice);
        f.Vm.RecordedDevice = device;
        f.Vm.HeadsetDevice = device;
        var actor = new ActorVoiceViewModel(8, "Dispatcher") { Voice = voice, Speed = 1.8, Random = true, Pool = ["keep"] };
        f.Vm.Actors.Add(actor);
        var sound = new RecordedSoundViewModel(7, "L:FIXTURE", 2, false, "old text", "Crew", "fixture.wav", "raw warning");
        f.Vm.RecordedSounds.Add(sound);
        f.Vm.RecordedSound = sound;
        f.Vm.RecordedSearch = "fixture";
        foreach (var culture in new[] { "de-DE", "it-IT", "en-US" })
        {
            f.Localization.SetCulture(culture);
            Pump();
            Check(device.Name == f.Vm.L["C.Audio.DefaultDevice"] && voice.Name == f.Vm.L["C.Voice.Automatic"],
                "Cached choice label retained the old language");
            Check(sound.Detail.Contains(f.Vm.L["C.Recorded.Channel.Crew"]) && sound.Detail.Contains("fixture.wav") && sound.Detail.Contains("raw warning"),
                "Recorded presentation was stale or lost raw metadata");
            Check(ReferenceEquals(f.Vm.RecordedDevice, device) && ReferenceEquals(f.Vm.HeadsetDevice, device) && ReferenceEquals(actor.Voice, voice),
                "Relocalization replaced selected choice objects");
            Check(actor.Speed == 1.8 && actor.Random && actor.Pool.SequenceEqual(["keep"]) && !sound.Enabled &&
                ReferenceEquals(f.Vm.RecordedSound, sound) && f.Vm.RecordedSearch == "fixture", "Relocalization discarded pending edits");
        }
    }

    private static void DisposedInstallerSession()
    {
        using var f = new Fixture(savedCommunity: true, missionUpdates: new FakeMissionUpdates(), dialogs: new RejectingDialogs());
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = false;
        f.Vm.InstallerRequested += _ => { entered = true; return completion.Task; };
        f.Vm.InstallCommand.Execute(null);
        Pump();
        Check(entered, "Installer session did not begin");
        var section = f.Vm.Section;
        f.Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        f.Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        completion.SetResult();
        for (var attempt = 0; attempt < 10; attempt++) { Pump(); Thread.Sleep(1); }
        Check(f.Vm.IsDisposed && f.Vm.Section == section && !f.Vm.IsBusy,
            "A disposed shell resumed inventory/navigation");
        f.Installer.Dispose();
        f.Installer.Dispose();
    }

    private static void VoiceLanguageWarning()
    {
        using var f = new Fixture(dialogs: new RejectingDialogs { Result = true });
        f.Vm.Voices.Add(new CompanionChoice("", "Automatic"));
        f.Vm.Voices.Add(new CompanionChoice("win:it", "Italian voice", Family: "it"));
        Check(!f.Vm.HasMatchingVoiceLanguage && f.Vm.AudioAvailabilityHint.Contains("EN"),
            "Missing English voice is not explained");
        f.Vm.VoiceLanguage = "IT";
        Check(f.Vm.HasMatchingVoiceLanguage && f.Vm.AudioAvailabilityHint.Length == 0,
            "Matching installed voice still shows a warning");
        f.Vm.VoiceLanguage = "DE";
        Check(f.Vm.AudioAvailabilityHint.Contains("DE"), "Language change retained an obsolete warning");
        var settings = (CompanionSettings)typeof(CompanionViewModel)
            .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.AudioMode = CompanionAudioMode.Recorded;
        f.Vm.RecordedPacks.Add(new CompanionChoice("recorded.xml", "Recorded pack"));
        Check(f.Vm.AudioAvailabilityHint.Length == 0, "Synthetic voice availability leaked into recorded mode");
        Check(f.Vm.Voices.Count == 2, "Warning changed installed voices");
    }

    private static void DiagnosticPresentation()
    {
        using var f = new Fixture();
        Check(f.Vm.DiagnosticText == f.Vm.L["C.Diagnostics.Empty"] && !f.Vm.CopyRuntimeLogCommand.CanExecute(null),
            "Empty diagnostics is unexplained or allows copying placeholder text");
        var warning = "A long discovery warning" + Environment.NewLine + "with its complete file path and detail";
        typeof(CompanionViewModel).GetProperty("RecordedDiagnostics")!.SetValue(f.Vm, warning);
        typeof(CompanionViewModel).GetProperty("RuntimeLog")!.SetValue(f.Vm, "Runtime message");
        Check(f.Vm.DiagnosticText.Contains(warning) && f.Vm.DiagnosticText.Contains("Runtime message"),
            "Diagnostics truncated discovery or runtime details");
        Check(f.Vm.CopyRuntimeLogCommand.CanExecute(null), "Populated diagnostics cannot be copied");
        var sound = new RecordedSoundViewModel(1, "fixture", 1, true, warning);
        Check(!sound.Summary.Contains('\n') && sound.Detail == warning, "Compact summary changed the full detail");
    }

    private static void RecordingSearch()
    {
        using var f = new Fixture();
        var radio = new RecordedSoundViewModel(1, "RADIO_DISPATCH", 3, true, "dispatcher.wav");
        var cabin = new RecordedSoundViewModel(2, "CABIN_READY", 2, false, "doctor-ready.wav");
        f.Vm.RecordedSounds.Add(radio);
        f.Vm.RecordedSounds.Add(cabin);
        f.Vm.RecordedSearch = "  DOCTOR  ";
        Check(f.Vm.FilteredRecordedSounds.Cast<RecordedSoundViewModel>().SequenceEqual([cabin]), "Filename search failed");
        f.Vm.RecordedSearch = "radio";
        Check(f.Vm.FilteredRecordedSounds.Cast<RecordedSoundViewModel>().SequenceEqual([radio]), "Variable search failed");
        f.Vm.RecordedSearch = "absent";
        Check(f.Vm.FilteredRecordedSounds.IsEmpty, "Unknown query did not produce an empty view");
        f.Vm.RecordedSearch = string.Empty;
        Check(f.Vm.FilteredRecordedSounds.Cast<RecordedSoundViewModel>().SequenceEqual([radio, cabin]), "Clearing search lost clips");
        Check(f.Vm.RecordedSounds.Count == 2 && radio.Enabled && !cabin.Enabled && radio.Variants == 3,
            "Search mutated the underlying sound configuration");
    }

    private static void RejectedMaintenance()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs, savedCommunity: true);
        var before = Directory.GetFileSystemEntries(f.WorkFolder, "*", SearchOption.AllDirectories);
        RunCommand(f.Vm.MaintainCommand);
        Check(dialogs.Confirmations == 1 && dialogs.Message.Contains(f.WorkFolder), "Maintenance omitted its target confirmation");
        Check(f.Vm.Status == f.Vm.L["Status.Cancelled"] && !f.Vm.IsBusy, "Rejected maintenance did not return idle");
        Check(Directory.GetFileSystemEntries(f.WorkFolder, "*", SearchOption.AllDirectories).SequenceEqual(before),
            "Rejected maintenance changed the fixture Community");
    }

    private static void EmbeddedNavigation()
    {
        using var f = new Fixture();
        f.Wizard.BeginCompanionWorkflow();
        var view = new InstallerView { DataContext = f.Installer };
        var back = (Button)view.FindName("PreviousButton");
        var next = (Button)view.FindName("ContinueButton");
        var close = (Button)view.FindName("ReturnButton");
        Pump();
        Check(back.Visibility == Visibility.Collapsed && close.IsEnabled, "Files has no clean exit");
        f.Wizard.MoveNext();
        Pump();
        Check(back.Visibility == Visibility.Visible, "Review has no return to files");
        f.Wizard.MoveNext();
        Pump();
        Check(next.Visibility == Visibility.Collapsed, "Installation exposes a redundant Next");
        f.Wizard.MoveNext();
        Pump();
        Check(next.Visibility == Visibility.Collapsed && back.Visibility == Visibility.Collapsed && close.IsEnabled,
            "Completed exposes obsolete navigation");
    }

    private sealed class RejectingDialogs : IUserDialogService
    {
        public int Confirmations { get; private set; }
        public string Message { get; private set; } = string.Empty;
        public bool Result { get; set; }
        public bool Confirm(string title, string message) { Confirmations++; Message = message; return Result; }
        public void ShowError(string title, string message) => throw new InvalidOperationException(message);
        public bool AllowInformation { get; set; }
        public int InformationCount { get; private set; }
        public string LastInformation { get; private set; } = "";
        public void ShowInformation(string title, string message)
        {
            if (!AllowInformation) throw new InvalidOperationException(message);
            InformationCount++;
            LastInformation = message;
        }
    }

    private static void AudioLevelNotifications()
    {
        using var f = new Fixture();
        var changed = new HashSet<string>();
        f.Vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName ?? string.Empty);
        foreach (var name in new[] { "HeadsetLevel", "ExternalLevel", "NotifyLevel", "RadioNoise", "BeepLevel" })
        {
            var property = typeof(CompanionViewModel).GetProperty(name)!;
            property.SetValue(f.Vm, 37);
            Check(changed.Contains(name), name + " did not notify its numeric label");
            property.SetValue(f.Vm, 120);
            Check((int)property.GetValue(f.Vm)! == 100, name + " exceeded 100%");
            property.SetValue(f.Vm, -4);
            Check((int)property.GetValue(f.Vm)! == 0, name + " became negative");
        }
    }

    private static void AudioEditorsLayout()
    {
        using var f = new Fixture();
        var view = f.Options();
        view.SelectPage("Voices");
        var tabs = (TabControl)view.FindName("SyntheticTabs");
        foreach (var scale in new[] { 1d, 1.25, 1.5 })
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
        foreach (var pair in new[] { ("TextPackTab", "ActorVoicesList"), ("OutputTab", "ExternalOutputGroup"), ("RadioTab", "RadioScroll") })
        {
            f.Localization.SetCulture(culture);
            VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
            Check(VisualTreeHelper.GetDpi(view).DpiScaleX == scale, "WPF did not accept the test DPI");
            tabs.SelectedItem = view.FindName(pair.Item1);
            view.InvalidateMeasure();
            view.Measure(new Size(1000, 460));
            view.Arrange(new Rect(0, 0, 1000, 460));
            view.UpdateLayout();
            Pump();
            var editor = (FrameworkElement)view.FindName(pair.Item2);
            var origin = editor.TranslatePoint(new Point(), view);
            var save = (FrameworkElement)view.FindName("AudioFooter");
            var saveOrigin = save.TranslatePoint(new Point(), view);
            Check(editor.ActualHeight > 0 && origin.Y >= 0 && origin.Y + editor.ActualHeight <= saveOrigin.Y,
                culture + " " + pair.Item2 + " is clipped or overlaps Save: " + origin + " / " + editor.RenderSize);
            Check(origin.X >= 0 && origin.X + editor.ActualWidth <= 1000,
                culture + " " + pair.Item2 + " exceeds the page width");
        }
    }

    private static void EmbeddedInstallerLayout()
    {
        using var f = new Fixture();
        f.Wizard.BeginCompanionWorkflow();
        for (var index = 0; index < 13; index++)
        {
            var definition = new PackageDefinition("fixture-" + index, "Installed package with a long descriptive name " + index,
                true, index, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, "https://example.invalid/download");
            f.Installer.CommunityPackages.Add(new PackageStatusViewModel(
                new PackageScanResult(definition, index % 3 == 1 ? PackageState.RequiredMissing : PackageState.Installed, null, [], null), "Fixture state", "Required"));
        }
        var sorted = f.Installer.CommunityPackagesForDisplay.Cast<PackageStatusViewModel>().ToArray();
        Check(sorted.Take(4).All(p => p.ShowDownload) && sorted.Skip(4).All(p => !p.ShowDownload), "Missing package downloads are not grouped first");
        var view = new InstallerView { DataContext = f.Installer };
        foreach (var scale in new[] { 1d, 1.25, 1.5 })
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
        {
            f.Localization.SetCulture(culture);
            VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
            Check(VisualTreeHelper.GetDpi(view).DpiScaleX == scale, "WPF did not accept the test DPI");
            view.InvalidateMeasure();
            view.Measure(new Size(1000, 520));
            view.Arrange(new Rect(0, 0, 1000, 520));
            view.UpdateLayout();
            Pump();
            var drop = (FrameworkElement)view.FindName("FileDropArea");
            var origin = drop.TranslatePoint(new Point(), view);
            var inventory = (FrameworkElement)view.FindName("CommunityPackageList");
            Check(Math.Abs(inventory.TranslatePoint(new Point(), view).Y - origin.Y) < 1 && Math.Abs(inventory.ActualHeight - drop.ActualHeight) < 1,
                culture + ": inventory and file-drop panels do not align");
            Check(drop.ActualHeight >= 180 && drop.ActualWidth >= 400,
                culture + ": file drop is too small: " + drop.RenderSize);
            Check(origin.Y >= 0 && origin.Y + drop.ActualHeight <= 520,
                culture + ": file drop was pushed outside the viewport");
            Check(f.Installer.CurrentStep == WizardStep.ZipFolder && !f.Installer.BackCommand.CanExecute(null),
                "Embedded UI exposed previous onboarding");
        }
    }

    private static void CommunityCancellation()
    {
        using var f = new Fixture();
        RunCommand(f.Vm.ContinueCommand);
        Check(!f.Vm.CanCancelCommunity, "First-run folder selection can be bypassed");
        f.Vm.NavigateCommand.Execute("Mission");
        Pump();
        var before = File.ReadAllText(f.SettingsPath);
        var simulator2020 = f.Vm.IsMsfs2020;
        f.Vm.NavigateCommand.Execute("Community");
        Pump();
        Check(f.Vm.Section == "Community" && f.Vm.CanCancelCommunity, "No return route");
        if (simulator2020) f.Vm.IsMsfs2024 = true; else f.Vm.IsMsfs2020 = true;
        Check(File.ReadAllText(f.SettingsPath) == before, "Provisional selection mutated saved settings");
        Check(f.Vm.CancelCommunityCommand.CanExecute(null), "Back command is disabled");
        f.Vm.CancelCommunityCommand.Execute(null);
        Pump();
        Check(f.Vm.Section == "Mission" && f.Vm.IsMsfs2020 == simulator2020,
            "Back did not restore the original context");
        Check(File.ReadAllText(f.SettingsPath) == before && !f.Vm.CanCancelCommunity,
            "Cancellation changed settings or retained a stale return route");
    }

    private static void SynchronousShutdown()
    {
        var disposed = 0;
        var closed = 0;
        WindowCloseCoordinator? coordinator = null;
        coordinator = new(Dispatcher.CurrentDispatcher,
            () => { disposed++; return Task.CompletedTask; },
            () => { Check(coordinator!.CanClose, "Final close is not permitted"); closed++; },
            error => throw new InvalidOperationException("Unexpected cleanup error", error));
        coordinator.Request();
        coordinator.Request();
        Check(disposed == 0 && closed == 0 && !coordinator.CanClose,
            "Cleanup reentered the original Closing event");
        Pump();
        coordinator.Request();
        Pump();
        Check(disposed == 1 && closed == 1, "Repeated close disposed or closed twice");
    }

    private static void AsynchronousShutdown()
    {
        var completion = new TaskCompletionSource();
        var disposed = 0;
        var closed = 0;
        Exception? reported = null;
        var coordinator = new WindowCloseCoordinator(Dispatcher.CurrentDispatcher,
            () => { disposed++; return completion.Task; }, () => closed++, error => reported = error);
        coordinator.Request();
        Pump();
        coordinator.Request();
        Pump();
        Check(disposed == 1 && closed == 0 && !coordinator.CanClose, "Close did not wait for cleanup");
        var fault = new IOException("Fixture cleanup failure");
        completion.SetException(fault);
        Pump();
        Check(ReferenceEquals(reported, fault) && closed == 1 && coordinator.CanClose,
            "Cleanup failure prevented final close or was not reported");
    }

    private static void ToolsDiscovery()
    {
        using var f = new Fixture();
        RunCommand(f.Vm.ContinueCommand);
        var view = f.Options();
        f.Vm.OptionsRequested += view.SelectPage;
        var origin = f.Vm.Section;
        RunCommand(f.Vm.OpenMaintenanceCommand);
        Check(f.DiscoveryCalls == 1, $"Expected discovery once; got {f.DiscoveryCalls}");
        Check(f.Vm.WorkPath == f.WorkFolder, "Discovered path not selected");
        Check(f.Store.Load().WorkFolderPath == f.WorkFolder, "Path not persisted");
        Check(f.Vm.Section == "Options", "Tools not inline");
        f.Vm.ReturnFromOptions();
        Check(f.Vm.Section == origin, "Tools did not return to its actual caller: " + origin);
    }

    private static void ToolsPreservesFolder()
    {
        using var f = new Fixture(savedWorkFolder: true);
        RunCommand(f.Vm.ContinueCommand);
        var view = f.Options();
        f.Vm.OptionsRequested += view.SelectPage;
        RunCommand(f.Vm.OpenMaintenanceCommand);
        Check(f.DiscoveryCalls == 0 && f.Vm.WorkPath == f.WorkFolder, "Existing path replaced");
    }

    private static void VolumeBindings()
    {
        using var f = new Fixture();
        var view = f.Options();
        view.SelectPage("Voices");
        var inline = Descendants(view).OfType<Slider>().Single(s => BoundPath(s, RangeBase.ValueProperty) == "SyntheticVolume");
        var main = new Slider { Minimum = 0, Maximum = 100, DataContext = f.Vm };
        main.SetBinding(RangeBase.ValueProperty, new Binding("SyntheticVolume") { Mode = BindingMode.TwoWay });
        Pump();
        main.SetCurrentValue(RangeBase.ValueProperty, 37d);
        Pump();
        Check(f.Vm.SyntheticVolume == 37 && inline.Value == 37, $"Main -> inline: VM={f.Vm.SyntheticVolume}, inline={inline.Value}");
        inline.SetCurrentValue(RangeBase.ValueProperty, 62d);
        Pump();
        Check(f.Vm.SyntheticVolume == 62 && main.Value == 62, "Inline -> main did not notify");
    }

    private static void VariantDraftSafety()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        var first = new CompanionChoice("one", "One", "Original");
        var second = new CompanionChoice("two", "Two", "Second");
        f.Vm.VariantMessage = first;
        f.Vm.VariantText = "Custom";
        f.Vm.VariantMessage = second;
        Check(f.Vm.VariantMessage == first && f.Vm.VariantText == "Custom", "Changing message lost an unsaved variant");
        Check(!f.Vm.TryLeaveAudioEdits(), "Leaving silently discarded variants");
        dialogs.Result = true;
        Check(f.Vm.TryLeaveAudioEdits() && f.Vm.VariantText == "Original", "Confirmed discard did not restore saved variants");
        Check(!f.Vm.RemoveVoiceCommand.CanExecute(null), "Voice removal enabled without installed selection");
    }

    private static void DiscardPerTabAndMissionAudio()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        Check(vm.UseMissionAudio == !vm.AudioInhibit, "The mission audio switch is not the inverse of the inhibit");
        var before = vm.AudioInhibit;
        vm.ToggleMissionAudioCommand.Execute(null);
        Check(vm.AudioInhibit == !before && vm.UseMissionAudio == before && vm.HasPendingAudioEdits, "Toggling mission audio did not flip the inhibit as an unsaved change");
        vm.DiscardAudioEdits("Output");
        Check(vm.AudioInhibit == before && !vm.HasPendingAudioEdits, "Discarding the output tab kept the mission audio change");
        var level = vm.HeadsetLevel; var noise = vm.RadioNoise;
        vm.HeadsetLevel = level == 40 ? 41 : 40; vm.RadioNoise = noise == 40 ? 41 : 40;
        Check(vm.HasPendingAudioEdits, "Edits were not tracked");
        vm.DiscardAudioEdits("Output");
        Check(vm.HeadsetLevel == level && vm.RadioNoise != noise && vm.HasPendingAudioEdits, "Discarding one tab touched another tab");
        vm.DiscardAudioEdits("Radio");
        Check(vm.RadioNoise == noise && !vm.HasPendingAudioEdits, "Discarding the last tab left a pending edit");
        Check(!vm.ShowShellSave, "No pending edit but the strip offers Save");
    }

    private static void SpecificErrorsAndSetupSteps()
    {
        using var f = new Fixture();
        // Errors name the problem in the user's language instead of one generic title.
        f.Localization.SetCulture("it-IT");
        var noPack = f.Vm.ErrorTitle(new InvalidOperationException("No playable recorded pack is selected."));
        Check(noPack == f.Vm.L["C.Err.NoRecordedPack"] && noPack.Contains("Voci registrate"), "Missing recorded pack was not explained: " + noPack);
        Check(f.Vm.ErrorTitle(new IOException("Storage path follows a link/reparse point: C:\\x")) == f.Vm.L["C.Err.Link"], "Linked storage was not explained");
        Check(f.Vm.ErrorTitle(new InvalidOperationException("Something specific broke.")) == "Something specific broke.", "Unknown errors must show their own message");
        f.Localization.SetCulture("de-DE");
        Check(f.Vm.ErrorTitle(new InvalidOperationException("No playable recorded pack is selected.")).Contains("Stimmen"), "Error text did not follow the language");
        // Guided setup: one-click only with synthetic voices, and the voice-command step names the default key.
        Check(f.Vm.RunSetupCommand.CanExecute(null), "Setup cannot start");
        f.Vm.RunSetupCommand.Execute(null);
        Check(f.Vm.IsSetupStep1, "The guided setup must open on the language");
        for (var step = 1; step < 4; step++) f.Vm.SetupNextCommand.Execute(null);   // language, simulator, folders, then sound: the mission step is gone
        Check(f.Vm.SetupProgressText.Contains('4') && f.Vm.SetupProgressText.Contains('6'), "The progress must count six steps: " + f.Vm.SetupProgressText);
        Check(f.Vm.IsSetupStep5 && f.Vm.IsSyntheticMode && f.Vm.SetupShowSynthNote && f.Vm.SetupShowMode && f.Vm.SetupOneClick && !f.Vm.SetupShowInstall && !f.Vm.SetupShowRecordedPacks, "Step 5 with synthetic voices must offer one click or advanced, and the install button waits for the summary");
        f.Vm.SetupModeCommand.Execute("Advanced");
        Check(f.Vm.SetupAdvanced && !f.Vm.SetupOneClick, "Advanced must replace the one-click choice");
        f.Vm.SetupModeCommand.Execute("OneClick");
        f.Vm.SetupNextCommand.Execute(null);
        Check(f.Vm.IsSetupStep6 && f.Vm.SetupShowPtt && f.Vm.SetupPttText.Contains("Right Ctrl"), "The voice-command step must name the default push-to-talk key: " + f.Vm.SetupPttText);
        f.Vm.SetupNextCommand.Execute(null);
        Check(f.Vm.SetupIsLast && f.Vm.SetupShowInstall && f.Vm.SetupSummary.Contains(f.Vm.StoragePath), "The last step must carry the install button and the summary of the choices");
        Check(!f.Vm.SetupNextCommand.CanExecute(null), "Continue must not be clickable on the last step");
        var shell = new CompanionWindow(f.Vm);
        try
        {
            var panels = Descendants(shell).OfType<StackPanel>().Where(panel =>
                panel.GetBindingExpression(UIElement.VisibilityProperty)?.ParentBinding.Path.Path is "IsSetupStep2" or "IsSetupStep3").ToArray();
            Check(panels.Length == 2, "Wizard folder sections were not found");
            foreach (var key in new[] { "FolderTitle", "FolderPath" })
            {
                var first = new TextBlock { Style = (Style)panels[0].Resources[key] };
                var second = new TextBlock { Style = (Style)panels[1].Resources[key] };
                Check(first.FontSize == second.FontSize && first.FontWeight == second.FontWeight &&
                    ((SolidColorBrush)first.Foreground).Color == ((SolidColorBrush)second.Foreground).Color && first.TextTrimming == second.TextTrimming,
                    "Wizard folder title/path styles differ between steps: " + key);
            }
        }
        finally { shell.CloseAfterUpdate(); Pump(); }
        var options = f.Options();
        options.SelectPage("General");
        var general = (FrameworkElement)options.FindName("GeneralOptions");
        var choices = Descendants(general).OfType<CheckBox>().Select(box =>
            box.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path).ToArray();
        Check(Array.IndexOf(choices, "AutoConnect") >= 0 &&
            Array.IndexOf(choices, "AutoConnect") < Array.IndexOf(choices, "ExitWithSim") &&
            Array.IndexOf(choices, "ExitWithSim") < Array.IndexOf(choices, "StartMinimized"),
            "General settings lost startup, exit, then minimizing order");
    }

    private static void UpdateRowsAndTray()
    {
        using var f = new Fixture();
        Check(f.Vm.UpdateRows.Count >= 2, "Update list must show the program and the mission");
        Check(f.Vm.UpdateRows[0].Title == f.Vm.L["C.Upd.App"] && f.Vm.UpdateRows[1].Title == f.Vm.L["C.Upd.Mission"], "Update rows lost their order");
        Check(!f.Vm.HasAnyUpdate && f.Vm.UpdateAllLabel == f.Vm.L["C.Upd.UpToDate"], "Nothing published yet must read as up to date");
        Check(!f.Vm.UpdateAllCommand.CanExecute(null), "Update-all enabled with nothing to update");
        Check(f.Vm.CloseToTray, "The X button must hide to the notification area by default");
        f.Localization.SetCulture("it-IT");
        Check(f.Vm.UpdateRows[0].Title == f.Vm.L["C.Upd.App"], "Update rows did not relocalize");
        var row = f.Vm.PackUpdates[0];
        row.Published = 100;
        CompanionViewModel.CheckPackRowAsync(row, (_, _) => Task.FromException<RandomEverywhereInstaller.Infrastructure.Updates.PackUpdateInfo?>(new InvalidDataException("fixture"))).GetAwaiter().GetResult();
        Check(row.CheckFailed && !row.HasUpdate && row.Published == 0, "Failed pack check retained a stale downloadable version");
        Check(f.Vm.PackUpdatesSummary == f.Vm.L["C.Upd.CheckFailed"], "Pack failure must not report up to date");
        typeof(CompanionViewModel).GetField("_appChecked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, true);
        typeof(CompanionViewModel).GetMethod("RefreshUpdateRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(f.Vm.UpdatesSummary == f.Vm.L["C.Upd.CheckFailed"] && f.Vm.UpdateRows[2].State == f.Vm.L["C.Upd.StateUnknown"], "Unified update page hid a failed pack check");
        CompanionViewModel.CheckPackRowAsync(row, (_, _) => Task.FromResult<RandomEverywhereInstaller.Infrastructure.Updates.PackUpdateInfo?>(null)).GetAwaiter().GetResult();
        Check(!row.CheckFailed && !row.HasUpdate, "Successful retry must clear the pack failure");
        const string packNotes = "Pack-specific changes\n<text remains plain text>";
        CompanionViewModel.CheckPackRowAsync(row, (_, _) => Task.FromResult<RandomEverywhereInstaller.Infrastructure.Updates.PackUpdateInfo?>(
            new(row.Name, 24, 24, "voicepack-" + row.Name, packNotes, "fixture", [], "fixture"))).GetAwaiter().GetResult();
        typeof(CompanionViewModel).GetMethod("RefreshUpdateRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(f.Vm.UpdateRows[2].Notes == packNotes && f.Vm.UpdateRows[2].HasNotes && f.Vm.UpdateRows[0].Notes == f.Vm.L["C.MissionUpdate.NoNotes"],
            "Text-pack notes must stay on their own row, separate from application version");
        var updateView = f.Options();
        updateView.SelectPage("MissionUpdate");
        updateView.Measure(new Size(1100, 650)); updateView.Arrange(new Rect(0, 0, 1100, 650)); updateView.UpdateLayout(); Pump();
        var (notesToggle, notesText) = NotesControls(updateView, f.Vm.UpdateRows[2]);
        Check(notesToggle.Visibility == Visibility.Visible && notesToggle.Content as string == f.Vm.L["C.MissionUpdate.Notes"],
            "Pack notes button must be visible and localized");
        Check(notesText.IsSelectionEnabled && new System.Windows.Documents.TextRange(notesText.Document.ContentStart, notesText.Document.ContentEnd).Text.Trim().ReplaceLineEndings("\n") == packNotes,
            "Opened notes must display the pack content as read-only plain text");
        var packsDirectory = Directory.CreateDirectory(Path.Combine(f.Vm.StoragePath, "voicepacks")).FullName;
        File.WriteAllText(Path.Combine(packsDirectory, "IT.xml"), "<voicepack name='IT' version='7'/>");
        File.WriteAllText(Path.Combine(packsDirectory, "custom.xml"), "<voicepack name='My_custom_pack' version='2'/>");
        typeof(CompanionViewModel).GetMethod("RefreshUpdateRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        typeof(CompanionViewModel).GetMethod("RefreshUpdateRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(f.Vm.PackUpdates.Count(p => p.Name == "IT") == 1 && !f.Vm.PackUpdates.Any(p => p.Name == "MY_CUSTOM_PACK"),
            "Installed standard translation must add one channel without treating custom packs as upstream channels");
        Check(f.Vm.UpdateRows.Count == f.Vm.PackUpdates.Count + 2, "Dynamic translation rows lost update selection alignment");
        var definition = new PackageDefinition("DE_VEHICLES", "Fixture vehicles", false, 1, ".*", new HashSet<SimulatorType>(), "");
        var package = new PackageStatusViewModel(new PackageScanResult(definition, PackageState.Installed, null, [], null), "Installed fixture", "Optional", "1.5");
        f.Vm.InstalledPackages.Add(package);
        typeof(CompanionViewModel).GetMethod("RefreshAddonRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        var addon = f.Vm.AddonRows.Single(item => item.Title == package.Name);
        Check(addon.Detail == package.InfoLine && addon.Detail.Contains("1.5", StringComparison.Ordinal) && addon.State == package.StateText,
            "Update add-on lost installed version or state");
    }
    private static void SyntheticEditGates()
    {
        using var f = new Fixture();
        var view = f.Options();
        view.SelectPage("Voices");
        var editors = Descendants((DependencyObject)view.FindName("SyntheticOptions"))
            .OfType<Control>().Where(c => c is Slider or ComboBox or CheckBox or TextBox).ToArray();
        Check(editors.Length >= 12, "Synthetic controls were not traversed");
        f.Vm.CustomCallSign = true;
        Pump();
        SetState(f.Vm, "IsRunning", true);
        Check(editors.All(c => c.IsEnabled), "Editors must stay editable while the session runs (it is stopped and restarted around the save)");
        
        SetState(f.Vm, "IsRunning", false);
        Check(editors.All(c => c.IsEnabled), "Editors did not re-enable after disconnect");
        SetState(f.Vm, "IsBusy", true);
        Check(editors.All(c => !c.IsEnabled), "At least one synthetic editor remains enabled while busy");
        SetState(f.Vm, "IsBusy", false);
        Check(editors.All(c => c.IsEnabled), "Editors did not re-enable after operation");
    }

    private static void WelcomeFailure()
    {
        using var f = new Fixture();
        // Real destination fault, independent of the store's temporary filename.
        using var lockedSettings = new FileStream(f.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        RunCommand(f.Vm.ContinueCommand);
        Check(Unhandled.Count == 0, "Welcome save escaped to dispatcher: " + string.Join(Environment.NewLine, Unhandled));
        Check(!f.Vm.HasEntered && f.Vm.Section == "Disclaimer", "Failed save dismissed the notice");
        Check(!f.Store.Load().WelcomeShown, "Acceptance was silently persisted");
        var failure = f.Vm.Status;
        Check(failure.Length > 0 && failure != f.Vm.L["C.Status.Error"] && f.Vm.Detail.Length > 0 && f.Vm.StatusColor == "#F01B3B", "No specific recoverable error shown");
        lockedSettings.Dispose();
        RunCommand(f.Vm.ContinueCommand);
        Check(f.Vm.HasEntered && f.Store.Load().WelcomeShown, "Retry did not persist acceptance");
        Check(f.Vm.Section == "Community", "Retry did not route normally");
        Check(f.Vm.Status != failure && f.Vm.Detail.Length == 0,
            "Successful retry retained the previous persistence error");
    }

    private static void WelcomeSuccess()
    {
        using var f = new Fixture();
        Check(f.Vm.Section == "Disclaimer" && !f.Store.Load().WelcomeShown, "Constructor accepted notice");
        RunCommand(f.Vm.ContinueCommand);
        Check(f.Vm.HasEntered && f.Store.Load().WelcomeShown, "Continue did not persist");
        var next = new CompanionViewModel(f.Localization, f.Engine, f.Installer, f.Store, () => []);
        try { Check(next.Section == "Loading" && !next.HasEntered, "Returning profile flashed Disclaimer"); }
        finally { next.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void SetState(CompanionViewModel vm, string property, bool value)
    {
        // Exercise real property notifications at the runtime-state boundary without a worker.
        typeof(CompanionViewModel).GetProperty(property)!.SetValue(vm, value);
        Pump();
    }

    private static string? BoundPath(DependencyObject target, DependencyProperty property) =>
        BindingOperations.GetBinding(target, property)?.Path.Path;

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in VisualDescendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in Descendants(child)) yield return descendant;
    }

    private static void RunCommand(ICommand command)
    {
        Check(command.CanExecute(null), "Command initially disabled");
        command.Execute(null);
        var clock = Stopwatch.StartNew();
        do
        {
            Pump();
            if (command.CanExecute(null)) return;
            Thread.Sleep(1);
        } while (clock.Elapsed < TimeSpan.FromSeconds(10));
        throw new InvalidOperationException("Command did not complete within 10 seconds");
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WindowsLanguageSelection()
    {
        var supported = new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" };
        Check(CompanionViewModel.DetectWindowsCulture(supported, new System.Globalization.CultureInfo("it-IT")) == "it-IT", "Exact language not detected");
        Check(CompanionViewModel.DetectWindowsCulture(supported, new System.Globalization.CultureInfo("de-AT")) == "de-DE", "Regional variant not mapped to its language");
        Check(CompanionViewModel.DetectWindowsCulture(supported, new System.Globalization.CultureInfo("pt-BR")) is null, "An unsupported language must fall back to the saved one");
    }

    private static void RandomVoicesEditor()
    {
        using var f = new Fixture();
        var rows = new[]
        {
            new PoolVoiceRow("a", "Alpha", "female", "high", string.Empty),
            new PoolVoiceRow("b", "Bravo", "male", "low", "used for Pilot"),
            new PoolVoiceRow("c", "Charlie", "", "medium", string.Empty)
        };
        var editor = new RandomVoicesViewModel("Voices", "EN", rows, ["b"], f.Localization);
        Check(editor.SelectedIds().SequenceEqual(["b"]), "The saved pool was not checked");
        editor.AllCommand.Execute(null);
        Check(editor.SelectedIds().Length == 0, "Everything checked must mean an empty pool (every voice)");
        editor.NoneCommand.Execute(null);
        Check(editor.SelectedIds().Length == 0, "Nothing checked must mean an empty pool (every voice)");
        editor.SortCommand.Execute("Used");
        Check(((PoolVoiceRow)editor.View.GetItemAt(0)).Id == "b", "Used voices must sort first");
        editor.SortCommand.Execute("Quality");
        Check(((PoolVoiceRow)editor.View.GetItemAt(0)).Id == "b", "Quality must sort from low to high");
        var clip = "HPGMC-RANDOM-POOL 1\r\nlang=EN\r\na\tAlpha\r\nzzz\tMissing\r\n";
        var ids = RandomVoicesViewModel.ParseClip(clip);
        Check(ids is not null && ids.SequenceEqual(["a", "zzz"]), "A copied pool was not parsed");
        Check(RandomVoicesViewModel.ParseClip("some other text") is null && RandomVoicesViewModel.ParseClip(null) is null, "Foreign clipboard text was accepted");
    }

    private static void HomePageNavigation()
    {
        using var f = new Fixture();
        var section = typeof(CompanionViewModel).GetProperty("Section")!;
        section.SetValue(f.Vm, "Home");
        Check(f.Vm.IsHomePage && f.Vm.HasMainPage && !f.Vm.ShowSectionStrip, "Home must be a main page without the section strip");
        section.SetValue(f.Vm, "Mission");
        Check(!f.Vm.IsHomePage && f.Vm.ShowSectionStrip, "A section page must show the strip with the way back to Home");
        section.SetValue(f.Vm, "Setup");
        Check(f.Vm.IsSetupPage && !f.Vm.HasMainPage, "Setup is its own page");
        var notifications = 0;
        f.Vm.NavigateCommand.CanExecuteChanged += (_, _) => notifications++;
        var busy = typeof(CompanionViewModel).GetProperty("IsBusy")!;
        busy.SetValue(f.Vm, true);
        Check(!f.Vm.NavigateCommand.CanExecute("Mission") && !f.Vm.NavigateCommand.CanExecute("Audio"), "Busy navigation must be disabled");
        var before = notifications;
        busy.SetValue(f.Vm, false);
        Check(notifications > before && f.Vm.NavigateCommand.CanExecute("Mission") && f.Vm.NavigateCommand.CanExecute("Audio"),
            "Home tiles did not receive the readiness command notification");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "RE-AppTests-" + Guid.NewGuid().ToString("N"));
        public string SettingsPath => Path.Combine(_root, "settings.json");
        public string WorkFolder => Path.Combine(_root, "work");
        public CompanionSettingsStore Store { get; }
        public InstallerEngine Engine { get; } = new("RE-AppTests");
        public JsonLocalizationService Localization { get; }
        public MainWindowViewModel Installer { get; }
        public WizardState Wizard { get; } = new();
        public CompanionViewModel Vm { get; }
        public int DiscoveryCalls { get; private set; }

        public Fixture(bool savedWorkFolder = false, IUserDialogService? dialogs = null, bool savedCommunity = false, IMissionUpdateService? missionUpdates = null, IApplicationUpdateService? applicationUpdates = null)
        {
            // Issue 152 C02: the suite must not depend on a simulator the developer happens to have open.
            typeof(InstallerEngine).GetProperty("SimulatorRunning", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Engine, (Func<bool>)(() => false));
            Directory.CreateDirectory(_root);
            if (savedCommunity) Directory.CreateDirectory(WorkFolder);
            Store = new CompanionSettingsStore(SettingsPath);
            Store.Save(new CompanionSettings { AudioMode = CompanionAudioMode.Synthetic,
                AudioStoragePath = Path.Combine(_root, "audio"),
                DataStoragePath = Path.Combine(_root, "data"),
                WorkFolderPath = savedWorkFolder ? WorkFolder : string.Empty,
                CommunityPath = savedCommunity ? WorkFolder : string.Empty });
            var assembly = typeof(CompanionViewModel).Assembly;
            Localization = new JsonLocalizationService(culture => assembly.GetManifestResourceStream(
                $"RandomEverywhereInstaller.App.Localization.{culture}.json")!);
            Installer = new MainWindowViewModel(Localization, Wizard, new WindowsFolderPickerService(),
                new WindowsDialogService(), Engine, applicationUpdates ?? new GitHubReleaseUpdateService(), ownsEngine: false);
            Vm = new CompanionViewModel(Localization, Engine, Installer, Store, () => { DiscoveryCalls++; return [WorkFolder]; }, dialogs, missionUpdates,
                (_, _, _) => Task.FromResult(new RandomEverywhereInstaller.Infrastructure.Companion.SoundXmlIntegrationResult(
                    RandomEverywhereInstaller.Infrastructure.Companion.SoundXmlIntegrationState.Ready, 0, 0, [])), () => false);
        }

        public CompanionOptionsView Options() => new() { DataContext = Vm };

        public void Dispose()
        {
            var runtime = typeof(CompanionViewModel).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Vm);
            Check(runtime is null, "Test unexpectedly created an audio runtime client");
            // Application.Current is null after the explicit manual UI harness shuts down.
            Check(Application.Current is null || Application.Current.Windows.Count == 0, "Test unexpectedly created a Window");
            Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Installer.Dispose();
            Engine.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
