using System.IO;
using System.Text;
using System.Windows;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void InstalledChangelogFollowsRunningBuild()
    {
        var dialogs = new RejectingDialogs { AllowInformation = true, Result = true };
        using var f = new Fixture(dialogs: dialogs);
        const string oldId = "test/1.2.64/1111111111", newId = "test/1.2.64/2222222222";
        var version = new Version(1, 2, 64);
        ApplicationUpdateInfo Target(string build, string notes) => new(version, "test", "setup.exe",
            new Uri("https://example.test/setup.exe"), 42, new string('A', 64)) { Channel = "test", BuildId = build, Notes = notes };
        f.Vm.OfferInstalledChangelog(oldId);
        Check(f.Store.Load().Changelog?.Installed == oldId && dialogs.Confirmations == 0, "First observed build announced an update");
        f.Vm.RememberUpdateNotes(Target("2222222222", "# English\nUpdated EN\n# Italiano\nNovità IT"));
        f.Vm.OfferInstalledChangelog(oldId);
        Check(dialogs.Confirmations == 0, "A downloaded setup or failed installation claimed success");
        f.Localization.SetCulture("it-IT");
        f.Vm.OfferInstalledChangelog(newId);
        Check(dialogs.Confirmations == 1 && dialogs.InformationCount == 1 && dialogs.LastInformation.Contains("Novità IT", StringComparison.Ordinal)
            && !dialogs.LastInformation.Contains("Updated EN", StringComparison.Ordinal), "Read did not show only the installed build's Italian notes");
        Check(f.Store.Load().Changelog?.Installed == newId, "Acknowledged build was not persisted to disk");
        f.Vm.OfferInstalledChangelog(newId);
        Check(dialogs.Confirmations == 1, "Same build was announced twice");
        f.Vm.RememberUpdateNotes(Target("3333333333", "Later build only"));
        UpdateField(f.Vm, "_appReleaseNotes", new ApplicationReleaseNotes(version, "newer", "Different published changelog")
            { Channel = "test", BuildId = "3333333333" });
        f.Vm.ShowInstalledNotes(newId);
        Check(dialogs.InformationCount == 2 && dialogs.LastInformation.Contains("Novità IT", StringComparison.Ordinal),
            "Opening installed notes after the feed advanced displayed a different build");
        dialogs.Result = false;
        f.Vm.OfferInstalledChangelog("stable/1.0.0");
        Check(dialogs.Confirmations == 2 && dialogs.InformationCount == 2 && f.Store.Load().Changelog?.Notes == string.Empty,
            "Closing a manual channel transition opened notes or retained mismatched changes");
        f.Vm.OfferInstalledChangelog("stable/1.0.0");
        Check(dialogs.Confirmations == 2, "Close did not acknowledge the installed identity");
    }

    private static void InstalledChangelogDefersSimulatorLaunch()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        f.Vm.EstablishChangelogBaseline("test/1.2.64/1111111111");
        var shell = new CompanionWindow(f.Localization) { ShowInTaskbar = false };
        using var tray = new TrayIconService(shell, "Open", "Exit", "Fixture", shell.ExitApplication);
        try
        {
            shell.EnableInstalledChangelog(f.Vm, true, tray, "test/1.2.64/2222222222");
            shell.WindowState = WindowState.Minimized;
            shell.Show();
            shell.Hide(); Pump();
            Check(dialogs.Confirmations == 0, "Simulator launch announced the update while hidden");
            tray.Restore(); Pump();
            Check(dialogs.Confirmations == 1, "Explicit restore did not offer the update");
            shell.Hide(); tray.Restore(); Pump();
            Check(dialogs.Confirmations == 1, "Repeated tray restore repeated the update prompt");
        }
        finally { shell.ExitApplication(); Pump(); }
    }

    private static void InstalledChangelogValidatesBundledIdentity()
    {
        const string key = "test/1.2.64/2222222222";
        string Read(string body) => CompanionViewModel.ReadBundledNotes(new MemoryStream(Encoding.UTF8.GetBytes(body)), key);
        Check(Read("{\"identity\":\"test/1.2.64/2222222222\",\"notes\":\"Correct build\"}") == "Correct build" &&
            Read("{\"identity\":\"test/1.2.64/1111111111\",\"notes\":\"Wrong\"}") == "" &&
            Read("{bad") == "" && Read("[]") == "" && Read(new string(' ', 140000)) == "", "Bundled notes must be bounded and match the running identity");
    }
}
