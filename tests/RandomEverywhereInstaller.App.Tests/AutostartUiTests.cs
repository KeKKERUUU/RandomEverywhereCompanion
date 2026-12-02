using System.IO;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void AutostartConfirmation()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        Check(f.Vm.StartupTargets.Count == 0 && !f.Vm.ToggleStartupCommand.CanExecute(null), "Autostart is active without a selected profile");
        var root = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "sim-profile");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
        var target = new SimulatorStartupTarget("Fixture", root);
        f.Vm.StartupTargets.Add(target); f.Vm.StartupTarget = target;
        Check(f.Vm.StartupStatus == f.Vm.L["C.Startup.Off"], "New profile is not disabled by default");
        RunCommand(f.Vm.ToggleStartupCommand);
        Check(dialogs.Confirmations == 1 && dialogs.Message.Contains(target.FilePath, StringComparison.Ordinal), "Confirmation omitted the modified file");
        Check(!File.Exists(target.FilePath), "Cancelled autostart edited the simulator configuration");
        f.Vm.SelectStartupProfile(Path.Combine(root, "UserCfg.opt"));
        Check(f.Vm.StartupTarget?.Folder == root, "Manual profile was not selected");
        Check(f.Store.Load().StartupProfileFolders.ContainsValue(root), "Manual profile was not persisted");
        Check(!File.Exists(target.FilePath), "Selecting a manual profile enabled autostart without confirmation");
    }
}
