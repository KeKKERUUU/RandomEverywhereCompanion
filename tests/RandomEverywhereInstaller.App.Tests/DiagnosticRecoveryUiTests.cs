using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RandomEverywhereInstaller.Diagnostics;
using RandomEverywhereInstaller.App.Services;
using DiagnosticSource = RandomEverywhereInstaller.Diagnostics.DiagnosticSource;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static async Task<int> RecoveryWorkerSmoke()
    {
        var root = Path.Combine(Path.GetTempPath(), "RE-RecoveryIPC-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var storage = Path.Combine(root, "audio"); var recovery = Path.Combine(root, "recovery");
        CompanionRuntimeClient? client = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            client = new CompanionRuntimeClient(storage, null, recovery);
            var state = await client.RequestAsync("state", cancellationToken: timeout.Token);
            Check(!state.GetProperty("Running").GetBoolean() && state.TryGetProperty("DiagnosticRecoveryError", out _), "Recovery IPC started audio or omitted recovery status");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (DiagnosticRecovery.ReadAll(recovery, true).Length == 0 && clock.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
            Check(DiagnosticRecovery.ReadAll(recovery, true).Single().Source == DiagnosticSource.Worker, "Actual worker ignored optional recovery argument");
            var process = (System.Diagnostics.Process)typeof(CompanionRuntimeClient).GetField("_process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
            process.Kill(entireProcessTree: true); Check(process.WaitForExit(10000), "Actual recovery worker did not terminate");
            await client.DisposeAsync(); client = null;
            Check(DiagnosticRecovery.ReadAll(recovery).Single().Text.Contains("[Worker]", StringComparison.Ordinal), "Actual worker checkpoint did not survive kill");
            client = new CompanionRuntimeClient(storage, null, recovery);
            state = await client.RequestAsync("state", cancellationToken: timeout.Token);
            Check(!state.GetProperty("Running").GetBoolean(), "Restarted worker started audio");
            await client.DisposeAsync(); client = null;
            Check(DiagnosticRecovery.ReadAll(recovery).Length == 2, "Actual worker restart/final flush lost prior history");
            var unavailable = Path.Combine(root, "unavailable"); File.WriteAllText(unavailable, "foreign data");
            client = new CompanionRuntimeClient(storage, null, unavailable);
            clock.Restart();
            do { state = await client.RequestAsync("state", cancellationToken: timeout.Token); if (state.GetProperty("DiagnosticRecoveryError").GetString()!.Length > 0) break; await Task.Delay(10); }
            while (clock.Elapsed < TimeSpan.FromSeconds(5));
            Check(state.GetProperty("DiagnosticRecoveryError").GetString()!.Length > 0 && !state.GetProperty("Running").GetBoolean(), "Actual worker did not report unavailable recovery independently of audio");
            await client.DisposeAsync(); client = null;
            Check(File.ReadAllText(unavailable) == "foreign data", "Actual worker overwrote foreign recovery data");
            Console.WriteLine("PASS Actual worker recovery IPC, abrupt kill, restart, bounded final flush and unavailable-storage status; no playback or simulator connection.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { if (client is not null) await client.DisposeAsync(); Directory.Delete(root, true); }
    }

    private static void RecoveredDiagnosticsAreSeparateAndLocalized()
    {
        var dialogs = new RejectingDialogs { Result = false };
        using var f = new Fixture(dialogs: dialogs);
        var root = Path.Combine(Path.GetDirectoryName(f.WorkFolder)!, "recovery");
        using (var previous = new DiagnosticRecovery(root, DiagnosticSource.Worker, () => "previous worker marker"))
            Check(previous.Checkpoint(true), previous.LastError);
        f.Vm.ApplyRuntimeLog(["current session marker"]);
        var current = f.Vm.DiagnosticText;
        var preferences = File.ReadAllBytes(f.SettingsPath);
        f.Vm.ConfigureDiagnosticRecovery(root);
        WaitRecoveryCondition(() => f.Vm.RecoveredDiagnostics.Count == 1);
        Check(f.Vm.RecoveredDiagnostics.Count == 1 && f.Vm.RecoveredDiagnosticText.Contains("previous worker marker", StringComparison.Ordinal), "Previous worker was not discovered before startup retention");
        Check(f.Vm.DiagnosticText == current && !f.Vm.RecoveredDiagnosticText.Contains("current session marker", StringComparison.Ordinal), "Recovered and current logs were mixed");
        var view = f.Options(); view.SelectPage("Recovery");
        var box = (TextBox)view.FindName("RecoveredSessionText");
        Check(box.IsReadOnly && !box.IsUndoEnabled && BindingOperations.GetBinding(box, TextBox.TextProperty)?.Mode == BindingMode.OneWay, "Recovery view can edit or accumulate undo for readonly source");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            view.Measure(new Size(1040, 650)); view.Arrange(new Rect(0, 0, 1040, 650)); view.UpdateLayout(); Pump();
            Check(f.Vm.RecoveryPolicyText.Contains(DiagnosticRecovery.CadenceSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) && !f.Vm.RecoveryPolicyText.Contains("C.Recovery", StringComparison.Ordinal), "Recovery limits are missing in " + culture);
            Check(f.Vm.SelectedRecoveredDiagnostic!.Title.Contains(f.Vm.L["C.Recovery.Worker"], StringComparison.Ordinal), "Recovery source label not translated in " + culture);
            Check(box.Text.Contains("previous worker marker", StringComparison.Ordinal) && box.Text.Contains("Recovered / Worker /", StringComparison.Ordinal), "Session identity/content missing in " + culture);
        }
        Check(!f.Vm.ExportRecoveredDiagnosticsTo(null), "Cancelled recovery export wrote a file");
        var export = Path.Combine(Path.GetDirectoryName(root)!, "recovered.log");
        Check(f.Vm.ExportRecoveredDiagnosticsTo(export), "Explicit recovered export failed");
        var saved = File.ReadAllBytes(export);
        f.Vm.ApplyRuntimeLog(["later current session marker"]);
        Check(saved.SequenceEqual(File.ReadAllBytes(export)) && preferences.SequenceEqual(File.ReadAllBytes(f.SettingsPath)), "Recovery export became live or changed current-export preferences");
        f.Vm.ApplyRecoveryStatus("fixture storage unavailable");
        Check(f.Vm.RecoveryStatus.Contains("fixture storage unavailable", StringComparison.Ordinal) && f.Vm.RecoveryStatus.Contains(f.Vm.L["C.Recovery.Worker"], StringComparison.Ordinal), "Worker recovery failure is not visible with its source");
        f.Vm.ApplyRecoveryStatus("");
        AwaitRecovery(f.Vm.RefreshRecoveredDiagnosticsAsync());
        Check(f.Vm.RecoveredDiagnostics.Count == 1, "Refreshing duplicated recovered session rows");
        var oldId = f.Vm.SelectedRecoveredDiagnostic!.Snapshot.SessionId;
        f.Vm.DeleteRecoveredDiagnosticsCommand.Execute(null); Pump();
        Check(Directory.Exists(Path.Combine(root, oldId.ToString("N"))), "Declined deletion removed a snapshot");
        dialogs.Result = true;
        f.Vm.DeleteRecoveredDiagnosticsCommand.Execute(null);
        WaitRecoveryCondition(() => !Directory.Exists(Path.Combine(root, oldId.ToString("N"))) && f.Vm.RecoveredDiagnostics.Count == 0);
        Check(saved.SequenceEqual(File.ReadAllBytes(export)), "Deleting managed recovery removed an explicit export");
    }

    private static void RecoveryUnavailableDoesNotBreakShutdown()
    {
        using var f = new Fixture();
        var root = Path.Combine(Path.GetDirectoryName(f.WorkFolder)!, "unavailable-recovery");
        File.WriteAllText(root, "foreign file");
        f.Vm.ConfigureDiagnosticRecovery(root);
        WaitRecoveryCondition(() => f.Vm.RecoveryStatus.Contains("Recovery unavailable", StringComparison.Ordinal));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        f.Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(clock.Elapsed < TimeSpan.FromSeconds(2) && File.ReadAllText(root) == "foreign file", "Unavailable recovery blocked shutdown or overwrote data");
    }

    private static void AwaitRecovery(Task task)
    {
        WaitRecoveryCondition(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }
    private static void WaitRecoveryCondition(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
        Check(condition(), "Recovery UI operation did not finish"); Pump();
    }
}
