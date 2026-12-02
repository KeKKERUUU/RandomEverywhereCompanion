using System.IO;
using System.Net;
using System.Net.Http;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void FreshInstallUsesBasepackArchive()
    {
        using var f = new Fixture(savedCommunity: true, missionUpdates: new WritingMissionUpdates(), dialogs: new RejectingDialogs { Result = true });
        string? json = null, archive = null, seen = null;
        f.Vm.BasepackInstallDownload = (mission, package, progress, token) =>
        {
            json = mission; archive = package;
            Check(File.Exists(mission), "Basepack lost the verified mission input");
            File.WriteAllText(package, "isolated archive handoff");
            progress.Report(new("BasepackDownload", "fixture", "all models", 100, 323, 323));
            return Task.FromResult(true);
        };
        f.Vm.InstallerRequested += _ => { seen = f.Vm.TakeInstallerPreload(); Check(seen == archive && File.Exists(seen), "Installer lost complete Basepack archive"); return Task.CompletedTask; };
        RunCommand(f.Vm.InstallCommand);
        Check(seen is not null && seen.EndsWith(".zip", StringComparison.Ordinal) && json is not null, "First install did not receive the repository archive");
        Check(!File.Exists(json) && !File.Exists(archive) && !f.Vm.IsUpdatingBasepack, "Owned inputs or busy state survived completion");
    }

    private static void BasepackDownloadCanCancelAndRetry()
    {
        using var f = new Fixture(savedCommunity: true, missionUpdates: new WritingMissionUpdates(), dialogs: new RejectingDialogs { Result = true });
        var entered = false; var opened = 0;
        f.Vm.InstallerRequested += _ => { opened++; return Task.CompletedTask; };
        f.Vm.BasepackInstallDownload = async (_, _, _, token) => { entered = true; await Task.Delay(Timeout.Infinite, token); return false; };
        f.Vm.InstallCommand.Execute(null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!entered && clock.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
        Check(entered && f.Vm.IsUpdatingBasepack && f.Vm.CancelBasepackCommand.CanExecute(null), "Cancel unavailable during Basepack download");
        f.Vm.CancelBasepackCommand.Execute(null);
        clock.Restart(); while (f.Vm.IsBusy && clock.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
        Check(!f.Vm.IsBusy && !f.Vm.IsUpdatingBasepack && opened == 0, "Cancelled download opened installer or stayed busy");
        f.Vm.BasepackInstallDownload = (_, package, _, _) => { File.WriteAllText(package, "retry fixture"); return Task.FromResult(true); };
        RunCommand(f.Vm.InstallCommand); Check(opened == 1, "Cancelled Basepack could not retry");
    }

    private sealed class EmptyBasepackHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.Host == "commit60.test"
                ? "{\"sha\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}" : "{\"tree\":[]}") });
    }

    private static void MissingBasepackSourceIsLocalized()
    {
        using var f = new Fixture(savedCommunity: true);
        Directory.CreateDirectory(Path.Combine(f.WorkFolder, MissionSoundCheck.PackFolder));
        using var client = new HttpClient(new EmptyBasepackHandler());
        f.Vm.BasepackSoundFactory = () => new(client, "https://tree60.test/{commit}", "https://raw60.test/", "https://commit60.test/");
        foreach (var culture in new[] { "en-US", "it-IT", "fr-FR", "de-DE", "es-ES" })
        {
            f.Localization.SetCulture(culture); Pump();
            var clock = System.Diagnostics.Stopwatch.StartNew(); while (f.Vm.IsBusy && clock.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
            RunCommand(f.Vm.RepairMissionSoundsCommand);
            Check(f.Vm.Status == f.Vm.L["C.Sounds.NoSource"] && f.Vm.StatusColor != "#F01B3B", "Missing source misreported in " + culture);
            Check(!f.Vm.IsUpdatingBasepack, "Source check left cancellation active");
        }
    }
}
