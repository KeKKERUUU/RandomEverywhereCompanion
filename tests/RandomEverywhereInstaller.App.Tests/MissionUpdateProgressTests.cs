using System.IO;
using System.Windows;
using System.Windows.Controls;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void MissionUpdatePreparationResponsive()
    {
        using var f = new WizardCommandFixture();
        using var gate = new ManualResetEventSlim();
        f.Engine.AndrewInstalled = true;
        f.Engine.InspectionGate = gate;
        var uiThread = Environment.CurrentManagedThreadId;
        var preparation = f.Vm.PrepareCompanionWorkflowAsync(f.Community,
            RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024,
            RandomEverywhereInstaller.Core.Models.InstallerMode.AndrewUpdateOnly);
        try
        {
            WaitMission(() => f.Engine.InspectionThread != 0);
            Check(f.Engine.InspectionThread != uiThread && !preparation.IsCompleted && f.Vm.IsBusy, "Community inspection blocked UI or was not guarded");
            var dispatched = false;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => dispatched = true));
            Pump(); Check(dispatched, "UI did not dispatch while inventory waited");
        }
        finally { gate.Set(); AwaitWizardTask(preparation); }
        gate.Reset();
        var review = f.Vm.ReviewDownloadedMissionAsync(f.Archive);
        try
        {
            Check(!review.IsCompleted && f.Vm.IsBusy, "Downloaded mission review did not yield UI");
            Pump(); Check(!review.IsCompleted, "Blocked inspection unexpectedly completed");
        }
        finally { gate.Set(); AwaitWizardTask(review); }
        Check(!f.Vm.IsBusy, "Review leaked busy state");
    }

    private static void MissionUpdateProgressAndCancel()
    {
        foreach (var outcome in new[] { "cancel", "success", "timeout" })
        {
            var cancel = outcome == "cancel";
            var service = new PausedMissionUpdates();
            using var f = new Fixture(savedCommunity: true, missionUpdates: service, dialogs: new WizardDialogs { Approve = true });
            var package = Path.Combine(f.WorkFolder, "hpg-airbus-h145-z-andrew-mission-pack");
            var mission = Path.Combine(package, "hpgmission", "RANDOM AND EVERYWHERE");
            Directory.CreateDirectory(mission);
            File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(package, "layout.json"), "{}");
            var original = Path.Combine(mission, "everywhere_all.json");
            File.WriteAllText(original, "{\"id\":\"HEMSRandE\",\"title\":\"HEMS RANDOM AND EVERYWHERE MISSIONS 0.997 169.9\"}");
            var before = File.ReadAllText(original);
            RunCommand(f.Vm.CheckMissionUpdateCommand);
            var handedOff = false;
            f.Vm.MissionUpdateReady += file =>
            {
                handedOff = true;
                Check(f.Vm.IsBusy, "Installer preparation permitted concurrent update actions");
                Check(File.Exists(file), "Verified file missing at installer handoff");
                Check(!f.Vm.CancelMissionUpdateCommand.CanExecute(null), "Download cancellation exposed during installation");
                Check(f.Vm.MissionUpdateActivity == f.Vm.L["C.MissionUpdate.Installing"], "Installer phase missing");
                return Task.CompletedTask;
            };
            var view = f.Options(); view.SelectPage("MissionUpdate");
            var task = ((AsyncRelayCommand)f.Vm.UpdateAllCommand).ExecuteAsync();
            WaitMission(() => service.Started);
            Pump();
            Check(f.Vm.MissionUpdateActive && f.Vm.IsBusy, "Waiting download not visible/busy");
            Check(f.Vm.MissionUpdateActivity == f.Vm.L["C.MissionUpdate.Waiting"], "Waiting phase missing");
            var button = (Button)view.FindName("CancelMissionDownloadButton");
            view.Measure(new Size(900, 700)); view.Arrange(new Rect(0, 0, 900, 700)); view.UpdateLayout();
            Check(((Border)view.FindName("MissionUpdateProgressPanel")).Visibility == Visibility.Visible, "Shared progress is hidden");
            Check(button.Command == f.Vm.CancelMissionUpdateCommand && button.IsEnabled, "Shared cancel is not bound/enabled");
            service.Progress!.Report(new(50, 100)); Pump();
            Check(f.Vm.MissionUpdateActivity.Contains("50%", StringComparison.Ordinal), "Byte progress not visible");
            if (cancel) button.Command.Execute(null);
            else if (outcome == "timeout") service.Release.SetException(new ApplicationUpdateException("MISSION-TIMEOUT", "fixture timeout"));
            else { service.Progress.Report(new(100, 100) { Phase = DownloadPhase.Verifying }); Pump(); Check(f.Vm.MissionUpdateActivity == f.Vm.L["C.MissionUpdate.Verifying"], "Verification phase missing"); service.Release.SetResult(); }
            WaitMission(() => task.IsCompleted); task.GetAwaiter().GetResult(); Pump();
            Check(handedOff == (outcome == "success"), "Failed download reached installer or success never reached it");
            Check(!f.Vm.MissionUpdateActive && !f.Vm.IsBusy && !button.IsEnabled, "Busy/cancel state leaked");
            Check(File.ReadAllText(original) == before, "Download modified installed mission");
            if (cancel) Check(f.Vm.Status == f.Vm.L["Status.Cancelled"], "Cancellation reported as success");
            if (outcome == "timeout") Check(f.Vm.Status == f.Vm.L["C.MissionUpdate.Timeout"], "Timeout lost retry guidance");
            var finalStatus = f.Vm.Status;
            service.Progress.Report(new(99, 100)); Pump();
            Check(f.Vm.Status == finalStatus, "Late progress replaced the terminal result");
        }
    }

    private static void MissionUpdateHeaderLayout()
    {
        using var f = new Fixture(savedCommunity: true);
        var view = f.Options(); view.SelectPage("MissionUpdate");
        var hint = (TextBlock)view.FindName("UpdatesArchiveHint");
        var tabs = (TabControl)view.FindName("UpdatesTabs");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        foreach (var width in new[] { 760d, 1000d, 1180d })
        foreach (var scale in new[] { 1d, 1.5d })
        {
            f.Localization.SetCulture(culture);
            view.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
            view.Measure(new Size(width * scale, 700 * scale)); view.Arrange(new Rect(0, 0, width * scale, 700 * scale)); view.UpdateLayout(); Pump();
            var bottom = hint.TranslatePoint(new Point(0, hint.ActualHeight), view).Y;
            var top = tabs.TranslatePoint(new Point(), view).Y;
            Check(hint.ActualHeight > 0 && top >= bottom, culture + ": archive hint overlaps tabs/rows at width " + width);
            Check(hint.ActualWidth <= width && tabs.ActualWidth <= width, "Updates content exceeds viewport");
        }
    }

    private static void WaitMission(Func<bool> ready)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
        Check(ready(), "Mission fixture did not complete");
    }

    private sealed class PausedMissionUpdates : IMissionUpdateService
    {
        public bool Started;
        public IProgress<ApplicationUpdateProgress>? Progress;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<MissionUpdateInfo> CheckAsync(CancellationToken token) => new FakeMissionUpdates().CheckAsync(token);
        public async Task<string> DownloadAsync(MissionUpdateInfo info, string path, IProgress<ApplicationUpdateProgress>? progress, CancellationToken token)
        {
            Progress = progress; Started = true;
            progress?.Report(new(0, info.Size) { Phase = DownloadPhase.Waiting });
            await Release.Task.WaitAsync(token);
            await File.WriteAllTextAsync(path, "{}", token);
            return "fixture";
        }
    }
}
