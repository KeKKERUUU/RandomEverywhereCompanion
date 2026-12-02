using System.Reflection;
using System.Text.Json;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void UnconfirmedStopBlocksMutation()
    {
        using var f = new Fixture();
        SetState(f.Vm, "IsRunning", true);
        SetState(f.Vm, "IsBusy", true); // StopAudioAsync cannot run; state remains active.
        var invoked = false;
        Func<Task> mutation = () => { invoked = true; return Task.CompletedTask; };
        var operation = (Task)typeof(CompanionViewModel).GetMethod("RunDisconnectedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Vm, [mutation])!;
        operation.GetAwaiter().GetResult();
        Check(!invoked && f.Vm.IsRunning, "Mutation ran despite the stop not being confirmed");
        SetState(f.Vm, "IsBusy", false);
        SetState(f.Vm, "IsRunning", false);
    }

    private static void SoundMaintenanceBlocksExit()
    {
        var dialogs = new RejectingDialogs { AllowInformation = true };
        using var f = new Fixture(savedCommunity: true, dialogs: dialogs);
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel)
            .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.SoundAutoCheck = false;
        var recovery = System.IO.Path.Combine(f.Vm.DataStoragePath, "SoundXmlRecovery", "fixture-operation");
        System.IO.Directory.CreateDirectory(recovery);
        System.IO.File.WriteAllText(System.IO.Path.Combine(recovery, "journal.json"), "{\"State\":\"Applying\",\"Files\":[]}");
        var completion = new TaskCompletionSource<SoundXmlIntegrationResult>();
        Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>> runner = (_, _, _) => completion.Task;
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, runner);
        var exits = 0;
        var summaryBeforeExit = false;
        var busyAtExit = false; // issue 121: the window refuses to close while the application is busy
        f.Vm.ExitRequested += () => { exits++; busyAtExit |= f.Vm.IsBusy; summaryBeforeExit = dialogs.InformationCount > 0; };
        _ = f.Vm.CheckSoundIntegrationAsync();
        Check(f.Vm.IsBusy, "Disabling optional checks prevented mandatory recovery scheduling.");
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(exits == 0 && f.Vm.IsBusy && f.Vm.SoundIntegrationNotice == f.Vm.L["C.SoundIntegration.Working"] && !f.Vm.HasSoundIntegrationNotice,
            "Maintenance did not delay automatic exit or show activity as progress (never as a warning button).");
        completion.SetResult(new(SoundXmlIntegrationState.RecoveryRequired, 0, 0, ["locked fixture"]));
        for (var i = 0; i < 20 && f.Vm.IsBusy; i++) { Pump(); Thread.Sleep(1); }
        Check(!f.Vm.IsBusy && exits == 0 && f.Vm.SoundIntegrationDetails.Contains("locked fixture", StringComparison.Ordinal), "Recovery failure closed the app or hid details.");
        runner = (_, _, _) => Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []));
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, runner);
        typeof(CompanionViewModel).GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, (Func<bool>)(() => true));
        RunCommand(f.Vm.RetrySoundIntegrationCommand);
        Check(exits == 0, "A Ready result must not close the app while MSFS has restarted");
        runner = (_, _, _) => Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Deferred, 0, 0, ["simulator open"]));
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, runner);
        RunCommand(f.Vm.RetrySoundIntegrationCommand);
        Check(exits == 0 && f.Vm.SoundIntegrationNotice == f.Vm.L["C.SoundIntegration.Deferred"], "Deferred patch did not retain the app and visible notice");
        typeof(CompanionViewModel).GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, (Func<bool>)(() => false));
        runner = (_, _, _) => Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Applied, 2, 3, ["Updated fixture XML and layout"], "fixture-backup"));
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, runner);
        RunCommand(f.Vm.RetrySoundIntegrationCommand);
        Check(exits == 1 && !f.Vm.HasSoundIntegrationNotice, "Completed recovery did not release automatic exit.");
        Check(!busyAtExit, "The automatic exit was requested while the maintenance still held the busy state");
        Check(summaryBeforeExit && dialogs.InformationCount == 1, "Successful patch must show its summary before automatic exit");
        Check(dialogs.LastInformation.Contains("Updated fixture XML and layout", StringComparison.Ordinal) &&
            dialogs.LastInformation.Contains("fixture-backup", StringComparison.Ordinal), "Final summary hid the affected files or retained backup location.");
        System.IO.Directory.Delete(recovery, true);
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(exits == 2, "Disabled checks without pending recovery should permit exit");
    }

    private static void SimulatorExitDoesNotFollowAudioStop()
    {
        using var f = new Fixture(savedCommunity: true);
        var vm = f.Vm;
        vm.LaunchedFromMsfs = true;
        vm.ExitWithSim = true;
        var exits = 0;
        vm.ExitRequested += () => exits++;
        void Snapshot(bool running, bool connected) =>
            typeof(CompanionViewModel).GetMethod("ApplySnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [JsonSerializer.SerializeToElement(new { Running = running, SimConnected = connected, SimStatus = "Fixture", Logs = Array.Empty<string>() }), false]);
        Snapshot(true, true);
        Snapshot(false, false);
        Check(exits == 0, "Stopping audio voluntarily must not close the app as if MSFS exited");
        Snapshot(true, false);
        Check(exits == 0, "Waiting to reconnect must not close the app");
        Snapshot(true, true);
        Snapshot(true, false);
        Check(exits == 1, "A lost simulator link during a running session must retain exit-with-simulator behavior");
        vm.LaunchedFromMsfs = false;
        Snapshot(true, true);
        Snapshot(true, false);
        Check(exits == 1, "Manually launched app must remain open after disconnect");
        vm.LaunchedFromMsfs = true;
        vm.ExitWithSim = false;
        Snapshot(true, true);
        Snapshot(true, false);
        Check(exits == 1, "Disabled exit-with-simulator option must be respected");
    }
}
