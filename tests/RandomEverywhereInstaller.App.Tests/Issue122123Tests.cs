using System.IO;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private sealed class AnswerDialogs(bool answer) : IUserDialogService
    {
        public string Asked = string.Empty;
        public bool Confirm(string title, string message) { Asked = message; return answer; }
        public void ShowError(string title, string message) { }
        public void ShowInformation(string title, string message) { }
    }

    // Issue 122: the fallback of a dialog without a choice window confirms once and never dispatches back to itself.
    private static void ChooseFallbackConfirmsOnce()
    {
        var choices = new[] { new DialogChoice("a", "Alpha", "", true), new DialogChoice("b", "Beta", "", false), new DialogChoice("c", "Gamma", "", true) };
        var yes = new AnswerDialogs(true);
        var picked = IUserDialogService.ChooseByConfirmation(yes, "T", "Intro", choices);
        Check(picked is not null && picked.Count == 2 && picked[0] == "a" && picked[1] == "c" && yes.Asked.Contains("Alpha", StringComparison.Ordinal) && !yes.Asked.Contains("Beta", StringComparison.Ordinal),
            "The fallback returns the choices ticked by default when accepted");
        Check(IUserDialogService.ChooseByConfirmation(new AnswerDialogs(false), "T", "Intro", choices) is null, "The fallback returns null when cancelled");
        Check(((IUserDialogService)yes).Choose("T", "Intro", choices) is { Count: 2 }, "The default interface method uses the same fallback");
    }

    // Issue 123: the snapshot timer stops with the view model.
    private static void SnapshotTimerStopsOnDispose()
    {
        using var f = new Fixture();
        var timer = (DispatcherTimer?)typeof(CompanionViewModel).GetField("_snapshotTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm);
        Check(timer is { IsEnabled: true }, "The snapshot timer runs after the start");
        f.Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(timer is { IsEnabled: false }, "The snapshot timer is stopped when the view model is disposed");
    }

    // Issue 120: an unusable data folder makes the automatic log save fail quietly, and a later save works once the folder is usable.
    private static void AutomaticLogSaveSurvivesUnusableDataFolder()
    {
        using var f = new Fixture();
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        var original = settings.DataStoragePath;
        var blocker = Path.Combine(Path.GetTempPath(), "re-120-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(blocker, "not a folder");
        try
        {
            settings.DataStoragePath = Path.Combine(blocker, "data");
            bool saved = true;
            try { saved = f.Vm.AutoSaveDiagnostics(true, refreshViews: false); }
            catch (Exception error) { Check(false, "The automatic save let an error escape: " + error.GetType().Name); }
            Check(!saved, "The automatic save reports failure for an unusable data folder");
            settings.DataStoragePath = original;
            Check(f.Vm.AutoSaveDiagnostics(true, refreshViews: false), "A later automatic save works once the folder is usable");
        }
        finally { settings.DataStoragePath = original; File.Delete(blocker); }
    }

    // Issue 124: a failed application check (HTTP failure) reads as unreachable and keeps its cause for the diagnostics.
    private static void FailedApplicationCheckReadsAsUnreachable()
    {
        var updates = new MetadataUpdates { Fail = true, FailureCode = "UPDATE-CHECK" };
        using var f = new Fixture(applicationUpdates: updates);
        CheckCompanionApplicationRelease(f.Vm);
        Check(f.Vm.UpdateRows[0].State == f.Vm.L["C.Upd.StateOffline"], "A failed check of the application shows the unreachable state, not the unverified one: " + f.Vm.UpdateRows[0].State);
        var cause = new ApplicationUpdateException("UPDATE-CHECK", "HTTP 503");
        var wrapped = new RandomEverywhereInstaller.Core.Installer.InstallerException(cause.Code, "localized", cause);
        Check(ReferenceEquals(wrapped.InnerException, cause) && wrapped.Code == "UPDATE-CHECK", "The wrapped update error keeps its code and its cause");
    }

    // Issue 121 C02: with the real window and its close coordinator, a successful maintenance closes the session that asked for the exit.
    private static void SoundMaintenanceExitClosesTheRealWindow()
    {
        var dialogs = new RejectingDialogs { AllowInformation = true };
        using var f = new Fixture(savedCommunity: true, dialogs: dialogs);
        var window = new CompanionWindow(f.Vm);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        f.Vm.ExitRequested += () => window.Dispatcher.Invoke(window.ExitApplication);
        Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>> runner = (_, _, _) => Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []));
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, runner);
        typeof(CompanionViewModel).GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, (Func<bool>)(() => false));
        try
        {
            typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
            for (var i = 0; i < 300 && !closed; i++) { Pump(); Thread.Sleep(10); }
            Check(closed, "A successful maintenance did not close the real window that was waiting for the exit");
        }
        finally { if (!closed) { window.CloseAfterUpdate(); Pump(); } }
    }

    private static bool SoundExitPendingAfter(bool busyAfterExit)
    {
        using var f = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs { AllowInformation = true });
        var type = typeof(CompanionViewModel);
        type.GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm,
            (Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>>)((_, _, _) => Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []))));
        type.GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, (Func<bool>)(() => false));
        var exits = 0;
        f.Vm.ExitRequested += () => { exits++; if (busyAfterExit) type.GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, true); };
        type.GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        for (var i = 0; i < 300 && exits == 0; i++) { Pump(); Thread.Sleep(10); }
        Check(exits == 1, "The maintenance asked the window to close exactly once");
        return (bool)type.GetField("_soundExitPending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
    }

    // Issue 121 C04: a refusal because work is running again keeps the exit request; a plain exit leaves nothing pending.
    private static void RefusedCloseKeepsPendingExit()
    {
        Check(!SoundExitPendingAfter(false), "After an accepted exit no exit request stays pending");
        Check(SoundExitPendingAfter(true), "A close refused because the view model is busy again keeps the exit request pending");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DisposedViewModelReference()
    {
        var f = new Fixture();
        var reference = new WeakReference(f.Vm);
        f.Vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        f.Dispose();
        return reference;
    }

    // Issue 123 C02: a disposed view model can be collected, so no timer, event or dispatcher keeps it alive.
    private static void DisposedViewModelIsCollectable()
    {
        var reference = DisposedViewModelReference();
        for (var i = 0; i < 10 && reference.IsAlive; i++)
        {
            Pump(); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        }
        Check(!reference.IsAlive, "A disposed view model is collected: nothing keeps it alive");
    }

    // Issue 137 C03/C04: a corrupt optional language file never stops the Companion; the file is left as it is.
    private static void CorruptOptionalLanguageFileDoesNotStopTheCompanion()
    {
        using var f = new Fixture();
        var type = typeof(CompanionViewModel);
        var texts = (MissionTextService)type.GetProperty("MissionTexts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        Directory.CreateDirectory(texts.LanguagesFolder);
        var damaged = Path.Combine(texts.LanguagesFolder, "IT.json");
        File.WriteAllText(damaged, "{\"language\":42,\"texts\":{}}");
        File.WriteAllText(Path.Combine(texts.LanguagesFolder, "DE.json"), "{\"language\":\"DE\",\"texts\":{\"a\":\"b\"}}");
        try { type.GetMethod("RefreshMissionTextLanguages", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null); }
        catch (TargetInvocationException error) { Check(false, "A corrupt optional language file escaped the Companion: " + error.InnerException?.GetType().Name); }
        Check(f.Vm.MissionLanguageRows.Any(row => row.Code == "DE") && File.ReadAllText(damaged) == "{\"language\":42,\"texts\":{}}", "The valid language is listed and the corrupt file is untouched");
    }

    // Issue 154 C08(d): the wizard step counter is built in code and follows a language change made during the wizard.
    private static void SetupTextsFollowTheLanguage()
    {
        using var f = new Fixture();
        f.Localization.SetCulture("en-US");
        f.Vm.RunSetupCommand.Execute(null);
        Check(f.Vm.SetupProgressText.StartsWith("Step ", StringComparison.Ordinal), "The wizard counter starts in English");
        var raised = new List<string>();
        f.Vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName ?? "");
        f.Localization.SetCulture("it-IT");
        Check(raised.Contains("SetupProgressText") && raised.Contains("SetupStepTitle") && f.Vm.SetupProgressText.StartsWith("Passo ", StringComparison.Ordinal), "The wizard counter and titles follow the language change");
        f.Localization.SetCulture("en-US");
    }
}
