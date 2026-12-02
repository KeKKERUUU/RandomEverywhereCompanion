using System.Diagnostics;
using System.IO;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.Infrastructure.Localization;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void SharedCommandBoundaries()
    {
        var errors = new List<Exception>();
        var io = new IOException("Fixture source is locked");
        var count = 0;
        var sync = new RelayCommand(() => { if (++count == 1) throw io; }, onError: errors.Add);
        sync.Execute(null);
        Check(errors.SequenceEqual([io]) && sync.CanExecute(null), "Sync IO was not contained locally");
        sync.Execute(null);
        Check(count == 2 && errors.Count == 1, "Sync command could not retry");
        new RelayCommand(() => throw new InvalidOperationException("Disabled command ran"), () => false).Execute(null);
        var parameter = string.Empty;
        var syncParameter = new RelayCommand<string>(value => { parameter = value!; throw new FormatException("Bad input"); }, onError: errors.Add);
        syncParameter.Execute("source");
        Check(parameter == "source" && errors.Last() is FormatException, "Parameterized sync input failure escaped");
        var malformed = new InvalidDataException("Malformed map input");
        new RelayCommand(() => throw malformed, onError: errors.Add).Execute(null);
        Check(ReferenceEquals(errors.Last(), malformed), "Malformed file input escaped the command boundary");

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asyncCount = 0;
        var changed = 0;
        var asyncCommand = new AsyncRelayCommand(async () => { asyncCount++; await completion.Task; }, onError: errors.Add);
        asyncCommand.CanExecuteChanged += (_, _) => changed++;
        var pending = asyncCommand.ExecuteAsync();
        Check(!asyncCommand.CanExecute(null), "Async command did not enter running state");
        AwaitWizardTask(asyncCommand.ExecuteAsync());
        Check(asyncCount == 1, "A running command was re-entered");
        completion.SetException(io);
        AwaitWizardTask(pending);
        Check(asyncCommand.CanExecute(null) && changed == 2 && ReferenceEquals(errors.Last(), io), "Async IO did not restore command state");

        var asyncParameter = new AsyncRelayCommandWithParameter<string>(value =>
            Task.FromException(new UnauthorizedAccessException(value)), onError: errors.Add);
        AwaitWizardTask(asyncParameter.ExecuteAsync("denied fixture"));
        Check(asyncParameter.CanExecute(null) && errors.Last().Message == "denied fixture", "Parameterized async failure lost its input or busy reset");
        var cancelled = new AsyncRelayCommand(() => Task.FromCanceled(new CancellationToken(true)), onError: errors.Add);
        AwaitWizardTask(cancelled.ExecuteAsync());
        Check(cancelled.CanExecute(null) && errors.Last() is OperationCanceledException, "Cancellation did not reset the command");

        var recoveryFailure = new AggregateException("Operation and recovery failed", io,
            new AggregateException(new UnauthorizedAccessException("Recovery target locked"), new OperationCanceledException()));
        var aggregated = new AsyncRelayCommand(() => Task.FromException(recoveryFailure), onError: errors.Add);
        AwaitWizardTask(aggregated.ExecuteAsync());
        Check(aggregated.CanExecute(null) && ReferenceEquals(errors.Last(), recoveryFailure),
            "Operational aggregate lost causes, escaped locally, or retained busy state");
        new RelayCommand(() => throw recoveryFailure, onError: errors.Add).Execute(null);
        Check(ReferenceEquals(errors.Last(), recoveryFailure), "Synchronous recovery aggregate was not retained and reported");
        var mixedFailure = new AggregateException(io, new AggregateException(new InvalidOperationException("Recovery invariant")));
        var mixed = new AsyncRelayCommand(() => Task.FromException(mixedFailure), onError: errors.Add);
        var errorsBeforeMixed = errors.Count;
        try { AwaitWizardTask(mixed.ExecuteAsync()); throw new IOException("Mixed aggregate was swallowed"); }
        catch (AggregateException error) when (ReferenceEquals(error, mixedFailure)) { }
        Check(mixed.CanExecute(null) && errors.Count == errorsBeforeMixed && !CommandFailure.IsRecoverable(new AggregateException()),
            "Mixed/empty aggregate was treated as an ordinary operational failure");

        var programmerFailure = new AsyncRelayCommand(() => throw new InvalidOperationException("Invariant"), onError: errors.Add);
        var before = errors.Count;
        try { AwaitWizardTask(programmerFailure.ExecuteAsync()); throw new IOException("Invariant error was swallowed"); }
        catch (InvalidOperationException error) when (error.Message == "Invariant") { }
        Check(programmerFailure.CanExecute(null) && errors.Count == before, "Programming failures became ordinary user errors");
#pragma warning disable CA2201 // Classification only; never throw or induce a real resource failure.
        Check(!CommandFailure.IsRecoverable(new NullReferenceException()) && !CommandFailure.IsRecoverable(new OutOfMemoryException()),
            "Fatal errors were added to the recoverable boundary");
#pragma warning restore CA2201
        Check(Unhandled.Count == 0, "Ordinary command errors reached the dispatcher");
    }

    // Issue 110: every package row says Required or Optional next to its state; an installation page with nothing to do says so.
    private static void WizardRequirementTagsAndNothingToInstall()
    {
        foreach (var optional in new[] { false, true })
        {
            using var f = new WizardCommandFixture();
            f.Engine.OptionalPackage = optional;
            f.Review();
            var expected = f.Localization.GetText(optional ? "Package.Optional" : "Package.Required");
            Check(f.Vm.Packages.Count > 0 && f.Vm.Packages.All(row => row.RequirementText == expected && expected.Length > 0 && row.Required == !optional),
                "A wizard package row lost its Required/Optional tag (optional=" + optional + ")");
        }
        // The wizard refuses to reach the review when nothing can be installed, so the banner logic is exercised on a ready review with no items.
        using var empty = new WizardCommandFixture();
        typeof(MainWindowViewModel).GetField("_reviewReady", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(empty.Vm, true);
        Check(empty.Vm.ReviewItems.Count == 0, "A ready review of an empty plan must list nothing");
        Check(empty.Vm.ReadyBanner == empty.Localization.GetText("Installation.NothingBanner") && empty.Vm.ReviewNotes == empty.Localization.GetText("Installation.NothingHint"),
            "An empty installation page does not say that there is nothing to install");
        Check(empty.Localization.GetText("Installation.NothingBanner") != empty.Localization.GetText("Installation.ReadyBanner"), "The nothing-to-install banner equals the ready banner");
    }

    private static void WizardInputInvalidation()
    {
        foreach (var change in new[] { "simulator", "community", "add", "remove", "replace", "same-path", "scan-failure", "mode" })
        {
            using var f = new WizardCommandFixture();
            f.Review();
            Check(f.Vm.CanStartInstallation && f.Dialogs.Confirmations == 1 && f.Vm.ReviewItems.Count > 0,
                change + ": fixture did not reach approved review");
            if (change is "simulator" or "community")
                f.State.NavigateTo(WizardStep.Simulator);
            else if (change == "mode") f.State.NavigateTo(WizardStep.Disclaimer);
            else f.State.NavigateTo(WizardStep.ZipFolder);

            switch (change)
            {
                case "simulator": f.Vm.IsMsfs2020 = true; break;
                case "community":
                    f.Picker.Path = f.OtherCommunity;
                    f.Vm.BrowseCommunityCommand.Execute(null);
                    break;
                case "add": f.Vm.AcceptZipDrop([f.OtherArchive]); break;
                case "remove": f.Vm.ZipArchives.RemoveAt(0); break;
                case "replace": f.Vm.ZipArchives[0] = new ZipArchivePathViewModel(f.OtherArchive); break;
                case "same-path":
                    File.WriteAllText(f.Archive, "replacement bytes");
                    f.Vm.AcceptZipDrop([f.Archive]);
                    break;
                case "scan-failure":
                    f.Engine.ScanError = new IOException("scan source locked");
                    AwaitWizardTask(((AsyncRelayCommand)f.Vm.ScanAgainCommand).ExecuteAsync());
                    break;
                case "mode": f.Vm.IsAndrewUpdateOnly = true; break;
            }
            Check(!f.State.CanNavigateTo(WizardStep.Installation) && !f.State.NavigateTo(WizardStep.Installation), change + ": stale reachability survived");
            Check(!f.Vm.CanStartInstallation && f.Vm.ReviewItems.Count == 0 && !f.Vm.IsBusy, change + ": old review survived");
            AwaitWizardTask(((AsyncRelayCommand)f.Vm.StartInstallationCommand).ExecuteAsync());
            Check(f.Engine.Installs == 0, change + ": invalidated plan installed");
            Check(!f.Vm.Steps.First(step => step.Step == WizardStep.Installation).IsEnabled, change + ": sidebar still enabled review");

            if (change == "mode")
            {
                Check(f.Vm.ZipArchives.Count == 0 && f.State.CurrentStep == WizardStep.Disclaimer, "Mode retained sources or later steps");
                f.Vm.IsFullInstallation = true;
            }
            f.Engine.ScanError = null;
            if (f.Vm.ZipArchives.Count == 0) f.Vm.AcceptZipDrop([f.Archive]);
            f.Dialogs.Approve = false;
            f.AdvanceUntilReview();
            Check(f.Dialogs.Confirmations == 2 && !f.Vm.CanStartInstallation,
                change + ": old missing-package consent survived a new scan");
            f.Dialogs.Approve = true;
            AwaitWizardTask(((AsyncRelayCommand)f.Vm.NextCommand).ExecuteAsync());
            Check(f.Vm.CanStartInstallation && f.Dialogs.Confirmations == 3, change + ": fresh review could not recover");
        }

        using var embedded = new WizardCommandFixture();
        AwaitWizardTask(embedded.Vm.PrepareCompanionWorkflowAsync(embedded.Community, SimulatorType.Msfs2024, InstallerMode.FullInstallation));
        embedded.Vm.AcceptZipDrop([embedded.Archive]);
        AwaitWizardTask(((AsyncRelayCommand)embedded.Vm.NextCommand).ExecuteAsync());
        Check(embedded.Vm.CanStartInstallation, "Embedded flow did not reach review");
        embedded.Vm.IsMsfs2020 = true;
        Check(embedded.State.CurrentStep == WizardStep.ZipFolder && !embedded.State.CanNavigateTo(WizardStep.Installation)
            && embedded.Vm.ReviewItems.Count == 0, "Embedded simulator change did not revoke the review");

        using var inflight = new WizardCommandFixture();
        inflight.Vm.AcceptZipDrop([inflight.Archive]);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inflight.Engine.ScanGate = gate.Task;
        var scan = ((AsyncRelayCommand)inflight.Vm.ScanAgainCommand).ExecuteAsync();
        Check(inflight.Vm.IsBusy, "Deferred fixture scan did not start");
        inflight.Vm.ZipArchives.Clear();
        gate.SetResult();
        AwaitWizardTask(scan);
        Check(!inflight.Vm.IsBusy && !inflight.Vm.CanStartInstallation && inflight.Vm.Packages.Count == 0,
            "An obsolete in-flight scan restored a removed archive's plan");

        using var mission = new WizardCommandFixture();
        mission.Engine.AndrewInstalled = true;
        AwaitWizardTask(mission.Vm.PrepareCompanionWorkflowAsync(mission.Community, SimulatorType.Msfs2024, InstallerMode.AndrewUpdateOnly));
        mission.Vm.AcceptZipDrop([mission.Archive]);
        AwaitWizardTask(((AsyncRelayCommand)mission.Vm.NextCommand).ExecuteAsync());
        Check(mission.Vm.CanStartInstallation && mission.Vm.ReviewItems.Count > 0, "Stable mission fixture did not reach review");
        mission.State.NavigateTo(WizardStep.ZipFolder);
        mission.Vm.AcceptZipDrop([mission.OtherArchive]);
        Check(mission.Vm.ZipArchives.Single().FullPath == mission.OtherArchive && !mission.Vm.CanStartInstallation &&
            mission.Vm.ReviewItems.Count == 0 && !mission.State.CanNavigateTo(WizardStep.Installation),
            "Replacing a stable update retained its old reviewed source");
        AwaitWizardTask(((AsyncRelayCommand)mission.Vm.NextCommand).ExecuteAsync());
        Check(mission.Vm.CanStartInstallation, "Replacement stable update could not be reviewed afresh");
        Check(Unhandled.Count == 0, "Wizard input change reached the fatal dispatcher handler");
    }

    private static void WizardCommandOperationalFailures()
    {
        using var f = new WizardCommandFixture();
        f.Picker.Error = new IOException("Picker access denied");
        f.Vm.BrowseCommunityCommand.Execute(null);
        Check(f.Dialogs.Errors.Single().Contains("Picker access denied", StringComparison.Ordinal)
            && f.Vm.StatusMessage.Contains("Picker access denied", StringComparison.Ordinal) && !f.Vm.IsBusy,
            "Picker error was not useful and local");
        f.Picker.Error = null;
        f.Picker.Path = f.Community;
        f.Engine.DetectionError = new UnauthorizedAccessException("Community access denied");
        f.Vm.BrowseCommunityCommand.Execute(null);
        Check(f.Dialogs.Errors.Count == 2 && !f.Vm.CanStartInstallation && f.Vm.ReviewItems.Count == 0, "Detection error retained a valid plan");
        f.Engine.DetectionError = null;
        f.Review();
        File.Delete(f.Archive);
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.StartInstallationCommand).ExecuteAsync());
        Check(f.Engine.Installs == 0 && !f.Vm.CanStartInstallation && !f.Vm.IsBusy &&
            f.State.CurrentStep == WizardStep.ZipFolder && !f.State.CanNavigateTo(WizardStep.Installation),
            "Removed reviewed archive did not revoke installation");
        File.WriteAllText(f.Archive, "fixture");
        f.Engine.ScanError = new OperationCanceledException();
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.ScanAgainCommand).ExecuteAsync());
        Check(f.Vm.StatusMessage == f.Localization.GetText("Status.Cancelled") && !f.Vm.IsBusy && !f.Vm.CanStartInstallation,
            "Cancelled scan retained success or busy state");
        f.Engine.ScanError = null;
        f.AdvanceUntilReview();
        Check(f.Vm.CanStartInstallation, "A valid rescan after cancellation failed");
        f.Updates.Fail = true;
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.CheckForUpdatesCommand).ExecuteAsync());
        Check(f.Updates.Downloads == 1 && f.Vm.StatusMessage.Contains("download disconnected", StringComparison.Ordinal)
            && !f.Vm.IsBusy && f.Vm.CheckForUpdatesCommand.CanExecute(null), "Download error escaped or left busy/success state");
        Pump();
        Check(f.Vm.StatusMessage.Contains("download disconnected", StringComparison.Ordinal), "Queued download progress overwrote its failure");
        const string hashDetail = "fixture downloaded bytes failed digest verification";
        f.Updates.DownloadError = new ApplicationUpdateException("UPDATE-HASH", hashDetail);
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.CheckForUpdatesCommand).ExecuteAsync());
        Check(f.Vm.StatusMessage == "UPDATE-HASH: " + f.Localization.GetText("Update.IntegrityFailed") &&
            !f.Dialogs.Errors.Last().Contains(hashDetail, StringComparison.Ordinal),
            "An integrity failure lost its localized status or exposed technical details in the dialog");
        Check(RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Snapshot().Contains(
            "ApplicationUpdateException: " + hashDetail, StringComparison.Ordinal),
            "The installer transcript lost the original download integrity failure");
        f.Engine.ScanError = new IOException("scan failed after progress");
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.ScanAgainCommand).ExecuteAsync());
        Pump();
        Check(f.Vm.StatusMessage.Contains("scan failed after progress", StringComparison.Ordinal), "Queued scan progress overwrote its failure");
        Check(Unhandled.Count == 0, "Picker/detection/scan/download IO reached the dispatcher");
    }

    private static void AwaitWizardTask(Task task, TimeSpan? timeout = null)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(10))) { Pump(); Thread.Sleep(1); }
        Check(task.IsCompleted, "Wizard contract task timed out");
        task.GetAwaiter().GetResult();
    }

    private static void InstallerProgressIsImmediateAndResponsive()
    {
        foreach (var update in new[] { false, true })
        {
            using var f = new WizardCommandFixture();
            if (update) { f.Vm.IsAndrewUpdateOnly = true; f.Engine.AndrewInstalled = true; }
            f.Review();
            Check(f.Vm.CanStartInstallation, "Progress fixture was not reviewed");
            using var gate = new ManualResetEventSlim(); f.Engine.InstallGate = gate;
            var uiThread = Environment.CurrentManagedThreadId;
            var view = new InstallerView { DataContext = f.Vm };
            var bar = Descendants(view).OfType<System.Windows.Controls.ProgressBar>().Single();
            var pending = ((AsyncRelayCommand)f.Vm.StartInstallationCommand).ExecuteAsync();
            try
            {
                Check(f.Vm.IsBusy && f.Vm.IsProgressIndeterminate &&
                    f.Vm.StatusMessage == f.Localization.GetText("Install.Phase.Preparing") &&
                    !f.Vm.StartInstallationCommand.CanExecute(null), "Busy state/phase/bar did not appear synchronously");
                var timer = Stopwatch.StartNew();
                while (f.Engine.InstallThread == 0 && timer.Elapsed < TimeSpan.FromSeconds(2)) { Pump(); Thread.Sleep(1); }
                Pump();
                Check(f.Engine.InstallThread != 0 && f.Engine.InstallThread != uiThread && !pending.IsCompleted,
                    "Synchronous engine preparation blocked the dispatcher or was not awaited");
                var heartbeat = Stopwatch.StartNew();
                while (heartbeat.Elapsed < TimeSpan.FromMilliseconds(1100)) { Pump(); Thread.Sleep(1); }
                Check(f.Vm.StatusMessage == f.Localization.GetText("Install.Phase.Staging") && f.Vm.IsProgressIndeterminate,
                    "Long preparation phase did not update its localized text/bar");
                // This harness deliberately has no presentation source/window: IsVisible is false.
                // Check the real control's visibility policy and bound animation state instead.
                Check(bar.IsIndeterminate && bar.Visibility == System.Windows.Visibility.Visible,
                    "The WPF progress control was collapsed or did not bind indeterminate preparation");
            }
            finally { gate.Set(); AwaitWizardTask(pending); }
            Check(!f.Vm.IsBusy && !f.Vm.IsProgressIndeterminate && f.State.CurrentStep == WizardStep.Completed,
                "Completion left busy/indeterminate state behind");
            Pump(); Check(!bar.IsIndeterminate, "The WPF progress bar remained animated after completion");
        }
        using var localized = new WizardCommandFixture();
        foreach (var culture in localized.Localization.SupportedCultures)
        {
            localized.Localization.SetCulture(culture);
            foreach (var phase in new[] { "Validation", "DiskSpace", "Staging", "Extraction", "Originals", "Merge", "Layouts", "MissionIndex", "Verification", "Commit", "Rollback", "Completed" })
            {
                var text = InstallerPhaseText.Get(localized.Localization, new(phase, "untranslated fixture", "", 0, 0, 0));
                Check(!text.StartsWith('[') && text != "untranslated fixture", culture + " missing phase " + phase);
            }
        }
    }

    private static void InstallerPartialSummaryIsVisible()
    {
        using var f = new WizardCommandFixture(); f.Review();
        f.Engine.InstallResult = new(false, false, 1, 1, "", ["APPX: blocked/cockpit.cfg left untouched"]);
        AwaitWizardTask(((AsyncRelayCommand)f.Vm.StartInstallationCommand).ExecuteAsync());
        Check(f.State.CurrentStep == WizardStep.Completed && f.Vm.CompletedSummaryColor == "#F3BF5B" &&
            f.Vm.CompletedSummary.Contains(f.Localization.GetText("Install.Incomplete"), StringComparison.Ordinal) &&
            f.Vm.CompletedSummary.Contains("blocked/cockpit.cfg", StringComparison.Ordinal), "Partial install was presented as full success or hid its untouched files");
    }

    private static void InstallerProgressFailureAndCancellation()
    {
        foreach (var failure in new Exception[] { new IOException("installation fixture failure"), new OperationCanceledException() })
        {
            using var f = new WizardCommandFixture(); f.Review(); f.Engine.InstallFailure = failure;
            AwaitWizardTask(((AsyncRelayCommand)f.Vm.StartInstallationCommand).ExecuteAsync()); Pump();
            Check(!f.Vm.IsBusy && !f.Vm.IsProgressIndeterminate && f.State.CurrentStep != WizardStep.Completed &&
                f.Vm.StartInstallationCommand.CanExecute(null), "Failure/cancellation retained busy state or prevented retry");
            Check(f.Vm.StatusMessage != f.Localization.GetText("Install.Phase.Staging"), "Queued progress hid an installation failure/cancellation");
        }
    }

    private sealed class WizardCommandFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "RE-WizardContract-" + Guid.NewGuid().ToString("N"));
        public string Community => Path.Combine(_root, "community");
        public string OtherCommunity => Path.Combine(_root, "other-community");
        public string Archive => Path.Combine(_root, "pack.zip");
        public string OtherArchive => Path.Combine(_root, "other.zip");
        public WizardState State { get; } = new();
        public WizardDialogs Dialogs { get; } = new();
        public WizardPicker Picker { get; } = new();
        public WizardEngine Engine { get; }
        public WizardUpdates Updates { get; } = new();
        public JsonLocalizationService Localization { get; }
        public MainWindowViewModel Vm { get; }

        public WizardCommandFixture()
        {
            Directory.CreateDirectory(Community);
            Directory.CreateDirectory(OtherCommunity);
            File.WriteAllText(Archive, "fixture");
            File.WriteAllText(OtherArchive, "fixture2");
            var assembly = typeof(MainWindowViewModel).Assembly;
            Localization = new JsonLocalizationService(culture => assembly.GetManifestResourceStream(
                $"RandomEverywhereInstaller.App.Localization.{culture}.json")!);
            Engine = new WizardEngine(Community);
            Vm = new MainWindowViewModel(Localization, State, Picker, Dialogs, Engine, Updates);
        }

        public void Review()
        {
            Vm.AcceptZipDrop([Archive]);
            AdvanceUntilReview();
        }

        public void AdvanceUntilReview()
        {
            for (var step = 0; step < 8 && Vm.CurrentStep != WizardStep.Installation; step++)
            {
                var before = Vm.CurrentStep;
                AwaitWizardTask(((AsyncRelayCommand)Vm.NextCommand).ExecuteAsync());
                if (before == Vm.CurrentStep) return;
            }
        }

        public void Dispose()
        {
            Vm.Dispose();
            Directory.Delete(_root, true);
        }
    }

    private sealed class WizardDialogs : IUserDialogService
    {
        public bool Approve { get; set; } = true;
        public int Confirmations { get; private set; }
        public List<string> Errors { get; } = [];
        public bool Confirm(string title, string message) { Confirmations++; return Approve; }
        public void ShowError(string title, string message) => Errors.Add(message);
        public void ShowInformation(string title, string message) { }
    }

    private sealed class WizardPicker : IFolderPickerService
    {
        public string? Path { get; set; }
        public Exception? Error { get; set; }
        public string? PickFolder(string? initialDirectory, string title) { if (Error is not null) throw Error; return Path; }
    }

    private sealed class WizardEngine(string community) : IInstallerEngine
    {
        public string DataStorageRoot => Path.Combine(Path.GetDirectoryName(community)!, "wizard-data");
        public Exception? DetectionError { get; set; }
        public Exception? ScanError { get; set; }
        public ManualResetEventSlim? InspectionGate { get; set; }
        public int InspectionThread { get; private set; }
        private void WaitForInspection()
        {
            InspectionThread = Environment.CurrentManagedThreadId;
            if (InspectionGate is { } gate && !gate.Wait(TimeSpan.FromSeconds(3))) throw new IOException("Inspection fixture timed out");
        }
        public Task? ScanGate { get; set; }
        public bool AndrewInstalled { get; set; }
        public bool OptionalPackage { get; set; }
        public int Installs { get; private set; }
        public ManualResetEventSlim? InstallGate { get; set; }
        public int InstallThread { get; private set; }
        public InstallationResult? InstallResult { get; set; }
        public Exception? InstallFailure { get; set; }
        public string LogDirectory => string.Empty;
        public Task<string?> DetectCommunityPathAsync(SimulatorType simulator, CancellationToken cancellationToken) => Task.FromResult<string?>(community);
        public H145InstallationInfo DetectH145(string communityPath)
        {
            if (DetectionError is not null) throw DetectionError;
            return new(true, communityPath, 500, [500], true, communityPath);
        }
        public AndrewPackageInfo DetectAndrewPackage(string communityPath) => new(AndrewInstalled,
            Path.Combine(communityPath, "fixture-primary"), false, string.Empty);
        public IReadOnlyList<PackageScanResult> InspectCommunityPackages(string communityPath, SimulatorType simulator) { WaitForInspection(); return []; }
        public async Task<IReadOnlyList<PackageScanResult>> ScanPackagesAsync(IReadOnlyCollection<string> archivePaths, SimulatorType simulator,
            IProgress<InstallerProgress> progress, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (ScanGate is not null) await ScanGate;
            progress.Report(new("Scan", "obsolete progress", string.Empty, 100, 1, 1));
            if (ScanError is not null) throw ScanError;
            PackageDefinition Define(string id) => new(id, id, !OptionalPackage, 1, ".*", new HashSet<SimulatorType> { simulator }, string.Empty);
            return [new(Define("fixture-found"), PackageState.Found, archivePaths.First(), [new("", "fixture-package")], null),
                new(Define("fixture-missing"), PackageState.RequiredMissing, null, [], null)];
        }
        public Task<InstallationResult> InstallAsync(InstallationRequest request, IProgress<InstallerProgress> progress, CancellationToken cancellationToken)
        { PrepareInstall(progress, cancellationToken); return Task.FromResult(InstallResult ?? new InstallationResult(true, false, 1, 1, string.Empty, [])); }
        private void PrepareInstall(IProgress<InstallerProgress> progress, CancellationToken token)
        {
            Installs++; InstallThread = Environment.CurrentManagedThreadId;
            progress.Report(new("Staging", "untranslated preparation", "fixture", 0, 0, 0));
            if (InstallGate is { } gate && !gate.Wait(TimeSpan.FromSeconds(3), token)) throw new IOException("Preparation fixture timed out");
            if (InstallFailure is { } error) throw error;
        }
        public AndrewUpdateInspection InspectAndrewUpdate(string sourcePath)
        {
            WaitForInspection();
            return new(AndrewUpdateKind.Stable, sourcePath, null, new("fixture-primary", "fixture-primary"), new("0.997", "169.9", null));
        }
        public AndrewUpdateInspection SelectNewestCumulativeUpdate(IReadOnlyCollection<string> sourcePaths) => throw new InvalidOperationException("No mission fixture");
        public Task<AndrewUpdateResult> InstallAndrewUpdateAsync(AndrewUpdateRequest request, IProgress<InstallerProgress> progress, CancellationToken cancellationToken)
        { PrepareInstall(progress, cancellationToken); return Task.FromResult(new AndrewUpdateResult(true, false, request.Update.Kind, 1, "", [])); }
        public Task<H145InstallationInfo> UpdateH145Async(string communityPath, IProgress<InstallerProgress> progress, CancellationToken cancellationToken) => throw new InvalidOperationException("No aircraft fixture");
        public Task<int> RefreshMissionFilesAsync(string communityPath, IProgress<InstallerProgress> progress, CancellationToken cancellationToken) => throw new InvalidOperationException("No maintenance fixture");
        public void OpenLogDirectory() => throw new IOException("Log export denied");
    }

    private sealed class WizardUpdates : IApplicationUpdateService
    {
        public bool Fail { get; set; }
        public Exception DownloadError { get; set; } = new IOException("download disconnected");
        public int Downloads { get; private set; }
        public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken) =>
            Task.FromResult<ApplicationUpdateInfo?>(Fail ? new(new Version(99, 0), "test", assetName, new Uri("https://example.test/setup.exe"), 1, "") : null);
        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory, IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken)
        { Downloads++; progress?.Report(new(1, 1)); return Task.FromException<string>(DownloadError); }
    }
}
