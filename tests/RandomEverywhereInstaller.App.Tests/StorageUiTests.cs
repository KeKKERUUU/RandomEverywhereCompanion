using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void AwaitDataMove(Task task)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!task.IsCompleted && DateTime.UtcNow < until) { Pump(); Thread.Sleep(1); }
        Check(task.IsCompleted, "Data migration did not complete.");
        task.GetAwaiter().GetResult();
    }
    private static void DataStorageChangeSafety()
    {
        var dialogs = new RejectingDialogs { AllowInformation = true };
        using var f = new Fixture(dialogs: dialogs);
        var old = f.Vm.DataStoragePath;
        var target = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "new-data");
        AwaitDataMove(f.Vm.ChangeDataStorageAsync(target));
        Check(f.Vm.DataStoragePath == old && !Directory.Exists(target), "Rejected data change wrote files.");
        dialogs.Result = true;
        var session = Directory.CreateDirectory(Path.Combine(f.Engine.SessionDirectory, "retained")).FullName;
        var recovery = Path.Combine(session, "backup.txt");
        File.WriteAllText(recovery, "recovery evidence");
        var blocked = false;
        try { AwaitDataMove(f.Vm.ChangeDataStorageAsync(target)); }
        catch (IOException) { blocked = true; }
        Check(blocked && !Directory.Exists(target) && File.ReadAllText(recovery) == "recovery evidence",
            "Root change lost access to retained recovery.");
        Directory.Delete(session, true);
        var oldFile = Path.Combine(old, "keep.txt");
        File.WriteAllText(oldFile, "old data");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "new data");
        var audio = f.Vm.StoragePath;
        blocked = false;
        try { AwaitDataMove(f.Vm.ChangeDataStorageAsync(target)); }
        catch (IOException) { blocked = true; }
        Check(blocked && f.Vm.DataStoragePath == old && File.ReadAllText(Path.Combine(target, "keep.txt")) == "new data", "Migration conflict changed the active root or overwrote data.");
        File.Move(Path.Combine(target, "keep.txt"), Path.Combine(target, "separate-user-file.txt"));
        AwaitDataMove(f.Vm.ChangeDataStorageAsync(target));
        Check(f.Vm.DataStoragePath == target && f.Engine.DataStorageRoot == target && f.Store.Load().DataStoragePath == target,
            "Data destination did not reach settings and installer.");
        Check(dialogs.InformationCount == 1, "Successful migration did not show one final summary.");
        Check(f.Store.Load().PreviousDataStoragePaths.Contains(old) && File.ReadAllText(oldFile) == "old data" &&
            File.ReadAllText(Path.Combine(target, "keep.txt")) == "old data" && File.ReadAllText(Path.Combine(target, "separate-user-file.txt")) == "new data" && f.Vm.StoragePath == audio,
            "Data change moved/deleted existing data or silently switched audio storage.");
        var settings = (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.AudioStoragePath = Directory.CreateDirectory(Path.Combine(target, "Audio")).FullName;
        File.WriteAllText(Path.Combine(settings.AudioStoragePath, "voice.onnx"), "retained voice fixture");
        var next = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "third-data");
        AwaitDataMove(f.Vm.ChangeDataStorageAsync(next));
        Check(f.Vm.StoragePath == Path.Combine(next, "Audio") && f.Store.Load().AudioStoragePath == f.Vm.StoragePath,
            "Contained audio did not follow the verified data copy.");
        Check(File.ReadAllText(Path.Combine(target, "Audio", "voice.onnx")) == "retained voice fixture" &&
            File.ReadAllText(Path.Combine(next, "Audio", "voice.onnx")) == "retained voice fixture", "Contained audio source or copy was lost.");
    }

    private static void StorageChangeCancelled()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        var original = f.Vm.StoragePath;
        var target = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "new-audio");
        f.Vm.ChangeStorageAsync(target).GetAwaiter().GetResult();
        Check(dialogs.Confirmations == 1 && f.Vm.StoragePath == original, "Cancellation changed storage");
        Check(!Directory.Exists(target) && f.Store.Load().AudioStoragePath == original, "Cancellation wrote files or preferences");
    }

    private static void StorageChangePreservesExistingData()
    {
        var dialogs = new RejectingDialogs { Result = true, AllowInformation = true };
        using var f = new Fixture(dialogs: dialogs);
        var original = f.Vm.StoragePath;
        var target = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "new-audio");
        Directory.CreateDirectory(original); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(original, "voice.onnx"), "old voice");
        File.WriteAllText(Path.Combine(target, "voice.onnx"), "different user voice");
        var conflict = false;
        try { AwaitDataMove(f.Vm.ChangeStorageAsync(target)); } catch (IOException) { conflict = true; }
        Check(conflict && f.Vm.StoragePath == original, "Audio conflict changed the selected root.");
        File.Move(Path.Combine(target, "voice.onnx"), Path.Combine(target, "other-voice.onnx"));
        File.WriteAllText(Path.Combine(original, "voice-settings.json"), "voice preferences");
        AwaitDataMove(f.Vm.ChangeStorageAsync(target));
        Check(f.Store.Load().AudioStoragePath == target && f.Vm.StoragePath == target, "Storage change was not persisted");
        Check(f.Store.Load().PreviousAudioStoragePaths.Contains(original), "Recovery path was lost");
        Check(File.ReadAllText(Path.Combine(original, "voice.onnx")) == "old voice", "Old model was changed");
        Check(File.ReadAllText(Path.Combine(target, "other-voice.onnx")) == "different user voice", "Target model was overwritten");
        Check(File.ReadAllText(Path.Combine(target, "voice.onnx")) == "old voice" &&
            File.ReadAllText(Path.Combine(target, "voice-settings.json")) == "voice preferences", "Audio migration lost models or preferences");
        Check(dialogs.Message.Contains(original, StringComparison.Ordinal) && dialogs.Message.Contains(target, StringComparison.Ordinal), "Confirmation lacks both paths");
    }

    private static void StorageChangeRejectsCommunity()
    {
        var dialogs = new RejectingDialogs { Result = true };
        using var f = new Fixture(dialogs: dialogs, savedCommunity: true);
        var original = f.Vm.StoragePath;
        var target = Path.Combine(f.WorkFolder, "audio");
        try { f.Vm.ChangeStorageAsync(target).GetAwaiter().GetResult(); throw new InvalidOperationException("Community storage accepted"); }
        catch (IOException) { }
        Check(f.Vm.StoragePath == original && dialogs.Confirmations == 0 && !Directory.Exists(target), "Rejected root changed state");
    }

    private static void CommunityDoesNotSelectAudioStorage()
    {
        using var f = new Fixture();
        var settings = (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.AudioStoragePath = "";
        typeof(CompanionViewModel).GetMethod("SetCommunity", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Vm, [f.WorkFolder, SimulatorType.Msfs2024]);
        Check(f.Vm.StoragePath == CompanionStoragePaths.DefaultRoot && f.Store.Load().AudioStoragePath == "", "Community selection replaced the AppData default");
    }

    private static void StorageRecoveryLayout()
    {
        using var f = new Fixture();
        var settings = (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.AudioStoragePath = @"C:\Users\TestPilot\AppData\Local\Packages\Microsoft.Limitless_8wekyb3d8bbwe\LocalCache\Packages\.RandomEverywhereCompanion\Audio";
        settings.PreviousAudioStoragePaths = [settings.AudioStoragePath];
        var view = f.Options();
        view.SelectPage("General");
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
        {
            f.Localization.SetCulture(culture);
            view.Measure(new Size(1000, 640));
            view.Arrange(new Rect(0, 0, 1000, 640));
            view.UpdateLayout(); Pump();
            var credits = (FrameworkElement)view.FindName("GeneralCredits");
            var creditsTop = credits.TranslatePoint(new Point(), view).Y;
            foreach (var button in Descendants((DependencyObject)view.FindName("GeneralOptions")).OfType<Button>())
            {
                // The page scrolls: a control further down is reached by scrolling, so it is checked where it ends up.
                button.BringIntoView(); view.UpdateLayout(); Pump();
                Check(Math.Abs(button.ActualHeight - 44) < 1, culture + ": settings action heights are inconsistent");
                var position = button.TranslatePoint(new Point(), view);
                Check(position.Y + button.ActualHeight <= creditsTop && position.X + button.ActualWidth <= 1000, culture + ": storage control " + button.Content + " overlaps credits or leaves page: " + position + ", " + button.RenderSize + ", credits=" + creditsTop);
            }
            var hint = (FrameworkElement)view.FindName("StorageRecoveryHint");
            hint.BringIntoView(); view.UpdateLayout(); Pump(); creditsTop = credits.TranslatePoint(new Point(), view).Y;
            Check(hint.Visibility == Visibility.Visible && hint.TranslatePoint(new Point(), view).Y + hint.ActualHeight <= creditsTop, culture + ": recovery guidance is clipped");
        }
        var ensure = typeof(CompanionViewModel).GetMethod("EnsureRuntimeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try { ((Task)ensure.Invoke(f.Vm, null)!).GetAwaiter().GetResult(); throw new InvalidOperationException("MSFS storage started runtime"); }
        catch (IOException) { }
        Check(f.Vm.Section == "Options", "Invalid storage did not open settings");
    }

    private static void SetupUpdateRouting()
    {
        using var f = new Fixture();
        var setup = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, AppEdition.SetupAssetName);
        File.WriteAllText(setup, "fixture only - never executed");
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(setup)));
        var start = ApplicationUpdateBootstrapper.CreateSetupStartInfo(setup, digest);
        Check(start.FileName == setup && start.UseShellExecute && start.Verb == "", "Setup must obtain its own UAC, not run the companion elevated");
        Check(!start.Arguments.Contains("--apply-update", StringComparison.Ordinal), "Setup used portable replacement arguments");
        Check(ApplicationUpdateBootstrapper.UsesSetup(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Random & Everywhere Companion", AppEdition.ExecutableAssetName)), "Program Files update did not select setup");
        Check(!ApplicationUpdateBootstrapper.UsesSetup(Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, AppEdition.ExecutableAssetName)), "Portable update selected setup");
        Check(ApplicationUpdateBootstrapper.IsRegisteredInstall(@"D:\Apps\RE\RandomAndEverywhereCompanion.exe", @"D:\Apps\RE\"), "Custom registered install did not select setup");
        Check(!ApplicationUpdateBootstrapper.IsRegisteredInstall(@"D:\Apps\RE-other\RandomAndEverywhereCompanion.exe", @"D:\Apps\RE"), "Sibling path inherited install registration");
        Check(!ApplicationUpdateBootstrapper.IsRegisteredInstall(@"D:\Apps\RE\RandomEverywhereCompanionSetup.exe", @"D:\Apps\RE"), "Setup file was treated as installed companion");
        Check(!ApplicationUpdateBootstrapper.IsRegisteredInstall(@"D:\Apps\RE\RandomAndEverywhereCompanion.exe", null), "Missing registration accepted");
        try { ApplicationUpdateBootstrapper.CreateSetupStartInfo(setup, new string('0', 64)); throw new IOException("Invalid hash accepted"); }
        catch (InvalidOperationException) { }
    }

    private static void AudioCachePruneAndPurgeUi()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        Check(f.Vm.AutoPruneCache, "AutoPruneCache defaults to true");
        f.Vm.AutoPruneCache = false;
        Check(!f.Store.Load().AutoPruneCache, "AutoPruneCache false saved to store");
        f.Vm.AutoPruneCache = true;
        Check(f.Store.Load().AutoPruneCache, "AutoPruneCache true saved to store");

        Check(f.Vm.PruneCacheCommand.CanExecute(null), "PruneCacheCommand can execute when idle");
        Check(f.Vm.PurgeCacheCommand.CanExecute(null), "PurgeCacheCommand can execute when idle");

        // When dialogs rejects confirmation, purge does not run
        f.Vm.PurgeCacheCommand.Execute(null);
        Check(dialogs.Confirmations == 1, "PurgeCacheCommand prompted for confirmation before deleting");

        // When running, both prune and purge cannot execute
        SetState(f.Vm, "IsRunning", true);
        Check(!f.Vm.PruneCacheCommand.CanExecute(null), "PruneCacheCommand cannot execute while running");
        Check(!f.Vm.PurgeCacheCommand.CanExecute(null), "PurgeCacheCommand cannot execute while running");
        SetState(f.Vm, "IsRunning", false);
        Check(f.Vm.PruneCacheCommand.CanExecute(null), "PruneCacheCommand can execute after stopping");
        Check(f.Vm.PurgeCacheCommand.CanExecute(null), "PurgeCacheCommand can execute after stopping");
    }
}
