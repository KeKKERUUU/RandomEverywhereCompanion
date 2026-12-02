using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private sealed record PendingBasepack(string Sound, string Layout, string Journal, byte[] OriginalSound, byte[] OriginalLayout);

    private sealed class BasepackRecoveryHandler(Func<Uri, byte[]> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response(request.RequestUri!)) });
    }

    private static PendingBasepack CreatePendingBasepack(Fixture fixture)
    {
        var package = Path.Combine(fixture.WorkFolder, MissionSoundCheck.PackFolder);
        var soundDirectory = Path.Combine(package, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
        Directory.CreateDirectory(soundDirectory);
        File.WriteAllText(Path.Combine(soundDirectory, "SoundMappings.xml"), "<SoundList><Sound FileName=\"old.wav\"/></SoundList>");
        var sound = Path.Combine(soundDirectory, "old.wav");
        var layout = Path.Combine(package, "layout.json");
        var originalSound = Encoding.UTF8.GetBytes("original fixture recording");
        var originalLayout = Encoding.UTF8.GetBytes("{\"content\":[]}");
        File.WriteAllBytes(sound, originalSound);
        File.WriteAllBytes(layout, originalLayout);
        File.WriteAllText(Path.Combine(package, "manifest.json"), "{\"total_package_size\":\"00000000000000000000\"}");
        var updated = Encoding.UTF8.GetBytes("updated fixture recording");
        var hashFile = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "download.wav");
        File.WriteAllBytes(hashFile, updated);
        var plan = new BasepackSoundPlan(new string('a', 40), [], [new BasepackSoundFile("old.wav", updated.Length, BasepackSoundUpdateService.BlobSha(hashFile))]);
        using var client = new HttpClient(new BasepackRecoveryHandler(_ => updated));
        var service = new BasepackSoundUpdateService(client, "https://tree.test/{commit}", "https://raw.test/", "https://commit.test/");
        var simulatorRunning = false;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(BasepackSoundUpdateService).GetProperty("SimulatorRunning", flags)!.SetValue(service, (Func<bool>)(() => simulatorRunning));
        var interrupted = false;
        typeof(BasepackSoundUpdateService).GetProperty("Checkpoint", flags)!.SetValue(service, (Action<string>)(point =>
        {
            if (point != "sound:0") return;
            interrupted = true;
            simulatorRunning = true;
            throw new IOException("Fixture interruption after the first sound activation");
        }));
        try
        {
            service.ApplyAsync(fixture.WorkFolder, plan, Path.Combine(fixture.Vm.DataStoragePath, "Backups", "Sounds"),
                fixture.Vm.DataStoragePath, true, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (IOException) when (interrupted) { }
        Check(interrupted && BasepackSoundUpdateService.HasPendingRecovery(fixture.Vm.DataStoragePath), "Fixture failed to produce a genuine pending sound transaction");
        Check(File.ReadAllBytes(sound).SequenceEqual(updated), "Fixture did not interrupt after sound activation");
        var journal = Directory.GetFiles(Path.Combine(fixture.Vm.DataStoragePath, "BasepackSoundRecovery"), "journal.json", SearchOption.AllDirectories).Single();
        return new PendingBasepack(sound, layout, journal, originalSound, originalLayout);
    }

    private static void CheckBasepackRestored(Fixture fixture, PendingBasepack pending)
    {
        Check(!BasepackSoundUpdateService.HasPendingRecovery(fixture.Vm.DataStoragePath), "Basepack recovery remains pending after retry");
        Check(File.ReadAllBytes(pending.Sound).SequenceEqual(pending.OriginalSound) && File.ReadAllBytes(pending.Layout).SequenceEqual(pending.OriginalLayout),
            "Mandatory recovery did not restore exact sound and layout originals");
    }

    private static void BasepackRecoveryIgnoresOptionalCheckSwitch()
    {
        using var fixture = new Fixture(savedCommunity: true);
        fixture.Vm.SoundAutoCheck = false;
        var pending = CreatePendingBasepack(fixture);
        var optionalRuns = 0;
        Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>> runner = (_, _, _) =>
        {
            optionalRuns++;
            return Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []));
        };
        typeof(CompanionViewModel).GetField("_soundRunner", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.Vm, runner);
        AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
        CheckBasepackRestored(fixture, pending);
        Check(optionalRuns == 0 && !fixture.Vm.IsBusy && !fixture.Vm.HasSoundIntegrationNotice,
            "Mandatory Basepack recovery scheduled optional XML work or retained a false warning");
    }

    private static void BasepackRecoveryDefersAndBlocksAutomaticExit()
    {
        using var fixture = new Fixture(savedCommunity: true);
        fixture.Vm.SoundAutoCheck = false;
        var pending = CreatePendingBasepack(fixture);
        var simulatorRunning = true;
        typeof(CompanionViewModel).GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.Vm, (Func<bool>)(() => simulatorRunning));
        var exits = 0;
        fixture.Vm.ExitRequested += () => exits++;
        AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
        Check(fixture.Vm.SoundIntegrationNotice == fixture.Vm.L["C.SoundIntegration.Deferred"], "Pending Basepack recovery did not report simulator deferral");
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(fixture.Vm, null);
        RunCommand(fixture.Vm.RetrySoundIntegrationCommand);
        Check(exits == 0 && BasepackSoundUpdateService.HasPendingRecovery(fixture.Vm.DataStoragePath), "Retry while the simulator is running restored files or allowed exit");
        simulatorRunning = false;
        AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
        CheckBasepackRestored(fixture, pending);
        Check(exits == 1, "Completed mandatory recovery did not release the waiting automatic exit");
    }

    private static void BasepackRecoveryBlocksStorageAndSurvivesCleanup()
    {
        using var fixture = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs { Result = true });
        fixture.Vm.SoundAutoCheck = false;
        var pending = CreatePendingBasepack(fixture);
        var currentRoot = fixture.Vm.DataStoragePath;
        var candidate = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "new-data");
        var blocked = false;
        try { AwaitDataMove(fixture.Vm.ChangeDataStorageAsync(candidate)); }
        catch (IOException) { blocked = true; }
        Check(blocked && fixture.Vm.DataStoragePath == currentRoot && !Directory.Exists(candidate), "Data migration hid pending Basepack recovery");
        var recoveryFiles = Directory.GetFiles(Path.Combine(currentRoot, "BasepackSoundRecovery"), "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        var backups = Path.Combine(currentRoot, "Backups");
        var legacy = Directory.CreateDirectory(Path.Combine(backups, "Sounds", "staging-" + Guid.NewGuid().ToString("N"))).FullName;
        var legacyOriginal = Path.Combine(legacy, "old.wav.previous");
        File.WriteAllText(legacyOriginal, "legacy sound recovery evidence");
        var ordinary = Path.Combine(backups, "ordinary.zip");
        File.WriteAllText(ordinary, "ordinary backup");
        var keep = Path.Combine(backups, "keep.zip");
        File.WriteAllText(keep, "current cleanup backup");
        _ = CompanionViewModel.ClearBackups(backups, keep);
        Check(!File.Exists(ordinary) && File.ReadAllText(keep) == "current cleanup backup" &&
            File.ReadAllText(legacyOriginal) == "legacy sound recovery evidence", "Backup cleanup removed legacy sound staging or the kept backup, or retained an ordinary backup");
        Check(recoveryFiles.All(file => File.Exists(file.Key) && File.ReadAllBytes(file.Key).SequenceEqual(file.Value)),
            "Ordinary backup cleanup deleted or changed Basepack recovery evidence");

        // Corrupt a journal the updater actually created; malformed recovery must never be treated as completed.
        File.WriteAllText(pending.Journal, "{");
        var exits = 0;
        fixture.Vm.ExitRequested += () => exits++;
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(fixture.Vm, null);
        AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
        Check(exits == 0 && fixture.Vm.SoundIntegrationNotice == fixture.Vm.L["C.SoundIntegration.Pending"], "Malformed Basepack recovery allowed exit or lost the warning");
        blocked = false;
        try { AwaitDataMove(fixture.Vm.ChangeDataStorageAsync(candidate)); }
        catch (Exception error) when (error is IOException or JsonException) { blocked = true; }
        Check(blocked && fixture.Vm.DataStoragePath == currentRoot && !Directory.Exists(candidate), "Malformed recovery allowed data-root migration");
    }

    private static void BasepackUpdateRecoversBeforePlanning()
    {
        using var fixture = new Fixture(savedCommunity: true);
        var pending = CreatePendingBasepack(fixture);
        var commit = new string('b', 40);
        var requests = 0;
        using var client = new HttpClient(new BasepackRecoveryHandler(uri =>
        {
            CheckBasepackRestored(fixture, pending);
            requests++;
            return Encoding.UTF8.GetBytes(uri.Host == "commit.test" ? "{\"sha\":\"" + commit + "\"}" :
                JsonSerializer.Serialize(new { sha = commit, truncated = false, tree = new[] { new { path = "sound/old.wav", type = "blob", size = pending.OriginalSound.Length, sha = BasepackSoundUpdateService.BlobSha(pending.Sound) } } }));
        }));
        fixture.Vm.BasepackSoundFactory = () => new BasepackSoundUpdateService(client, "https://tree.test/{commit}", "https://raw.test/", "https://commit.test/");
        var update = (Task)typeof(CompanionViewModel).GetMethod("UpdateBasepackSoundsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(fixture.Vm, null)!;
        AwaitDataMove(update);
        Check(requests == 2 && fixture.Vm.Status == fixture.Vm.L["C.Sounds.UpToDate"], "New update did not recover before comparing the restored sound files");
    }
}
