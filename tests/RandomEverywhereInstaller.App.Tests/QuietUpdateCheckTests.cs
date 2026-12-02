using System.Net.Http;
using System.Reflection;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void TrainCheckLogsOneWarningPerFailure()
    {
        using var f = new Fixture(savedCommunity: true);
        UpdateField(f.Vm, "_missionFolderPath", f.WorkFolder);
        using var client = new HttpClient(new UnavailableReleaseFeed());
        UpdateField(f.Vm, "_trainScripts", new TrainScriptService(client, "https://train.test/commit",
            "https://train.test/contents/{commit}", "https://train.test/raw/"));
        var checkTrain = typeof(CompanionViewModel).GetMethod("CheckTrainScriptAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        static string[] TrainWarnings() => SessionDiagnostics.Snapshot().Split('\n')
            .Where(line => line.Contains("[WARN] [UPDATE] check failed; source=train.json;", StringComparison.Ordinal)).ToArray();
        var before = TrainWarnings().Length;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            AwaitWizardTask((Task)checkTrain.Invoke(f.Vm, [false])!);
            var warnings = TrainWarnings();
            Check(warnings.Length == before + attempt, "Expected one train warning for each failed check");
            Check(warnings[^1].Contains("type=HttpRequestException", StringComparison.Ordinal) &&
                warnings[^1].Contains("503", StringComparison.Ordinal), "Train warning lost the HTTP failure details");
            var row = f.Vm.AppRows.Single(item => item.Title == f.Vm.L["C.Upd.TrainScript"]);
            Check(!row.HasUpdate && row.State == f.Vm.L["C.Upd.StateUnknown"] && row.Detail == f.Vm.L["C.Upd.CannotVerify"],
                "A failed train check lost its visible failure state");
        }
    }

    // Issue 113: the background update check skipped the mission row when audio edits were pending (it asked, or returned silently), leaving the versions blank.
    private static void QuietMissionCheckIgnoresPendingAudioEdits()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true, dialogs: dialogs);
        f.Vm.HeadsetDevice = new CompanionChoice("unsaved-device", "Unsaved");
        Check(f.Vm.HasPendingAudioEdits, "The scenario needs pending audio edits");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var scope = (AsyncLocal<bool>)typeof(CompanionViewModel).GetField("_quietScope", flags)!.GetValue(f.Vm)!;
        scope.Value = true;
        var task = (Task)typeof(CompanionViewModel).GetMethod("CheckMissionUpdateAsync", flags)!.Invoke(f.Vm, null)!;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(20)) Pump();
        Check(task.IsCompleted, "The background mission check did not finish");
        Check(dialogs.Confirmations == 0, "The background mission check asked about audio edits");
        var checkedCommunity = (string?)typeof(CompanionViewModel).GetField("_missionCheckCommunity", flags)!.GetValue(f.Vm);
        Check(!string.IsNullOrEmpty(checkedCommunity), "The background mission check was skipped because of pending audio edits");
        Check(f.Vm.HasPendingAudioEdits, "The background check discarded the audio edits");
    }
}