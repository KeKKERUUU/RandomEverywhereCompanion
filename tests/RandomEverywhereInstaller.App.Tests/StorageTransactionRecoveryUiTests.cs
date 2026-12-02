using System.IO;
using System.Reflection;
using System.Text;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.WorldData;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    // Add these tuples to Program.cs; the tests never show windows or start the audio worker:
    // ("Storage recovery runs with optional sound checks disabled", StorageRecoveryIgnoresOptionalChecks),
    // ("Storage recovery waits for MSFS before completing automatic exit", StorageRecoveryDefersAutomaticExit),
    // ("Storage recovery conflict keeps the app open and supports retry", StorageRecoveryConflictKeepsAppOpen),
    // ("Pending storage transactions block data-root migration", StorageRecoveryBlocksMigration),
    // ("Unknown world recovery blocks exit and migration visibly", StorageRecoveryUnknownWorldEvidence),
    // ("Pending world recovery blocks audio-root migration before copying", StorageRecoveryBlocksAudioMigration),
    // ("Terminal package evidence permits migration but legacy sessions remain blocked", StorageRecoveryTerminalSessionMigration),

    private sealed record PendingStorageUi(string Target, byte[] Original, DateTime Stamp, Func<bool> Pending);
    private const BindingFlags StorageTestFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static PendingStorageUi CreatePendingStorageUi(Fixture fixture, bool world)
    {
        var running = false;
        var reached = false;
        if (world)
        {
            var package = Path.Combine(fixture.WorkFolder, "hpg-airbus-h145");
            var database = Path.Combine(package, "html_ui", "HPGH145-System", "db", "airport.json");
            Directory.CreateDirectory(Path.GetDirectoryName(database)!);
            File.WriteAllText(database, "[[46.9,7.5,\"Original Airport\",\"OLD\",\"OD\"]]");
            File.WriteAllText(Path.Combine(package, "layout.json"), "{\"content\":[]}");
            File.WriteAllText(Path.Combine(package, "manifest.json"), "{\"total_package_size\":\"0\"}");
            var original = File.ReadAllBytes(database); var stamp = File.GetLastWriteTimeUtc(database);
            var storage = Path.Combine(fixture.Vm.StoragePath, "WorldData");
            var service = new WorldDataService(storage, ensureClosed: () => { if (running) throw new IOException("Synthetic simulator start."); });
            typeof(WorldDataService).GetProperty("TransactionCheckpoint", StorageTestFlags)!.SetValue(service, (Action<string>)(point =>
            {
                if (point != "written:community/hpg-airbus-h145/html_ui/HPGH145-System/db/airport.json") return;
                reached = true; running = true;
            }));
            service.SaveAsync(new("airport", false, "[47.2,8.3,\"New Airport\",\"NEW\",\"NW\"]", "New Airport")).GetAwaiter().GetResult();
            var plan = service.Plan(fixture.WorkFolder, false);
            try { service.ApplyAsync(plan, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (AggregateException) when (reached) { }
            Check(reached && WorldDataService.HasPendingRecovery(storage), "Fixture did not leave a real pending world-data transaction");
            return new(database, original, stamp, () => WorldDataService.HasPendingRecovery(storage));
        }
        else
        {
            var package = Path.Combine(fixture.WorkFolder, "hpg-airbus-h145-z-andrew-mission-pack");
            Directory.CreateDirectory(package);
            var layout = Path.Combine(package, "layout.json");
            File.WriteAllText(layout, "{\"content\":[]}");
            File.WriteAllText(Path.Combine(package, "manifest.json"), "{\"total_package_size\":\"0\"}");
            File.WriteAllText(Path.Combine(package, "payload.txt"), "synthetic package payload");
            var original = File.ReadAllBytes(layout); var stamp = File.GetLastWriteTimeUtc(layout);
            typeof(InstallerEngine).GetProperty("MutationGuard", StorageTestFlags)!.SetValue(fixture.Engine,
                (Action)(() => { if (running) throw new IOException("Synthetic simulator start."); }));
            typeof(InstallerEngine).GetProperty("TransactionCheckpoint", StorageTestFlags)!.SetValue(fixture.Engine, (Action<string>)(point =>
            {
                if (point != "written:hpg-airbus-h145-z-andrew-mission-pack/layout.json") return;
                reached = true; running = true;
            }));
            try { fixture.Engine.RefreshMissionFilesAsync(fixture.WorkFolder, new StorageRecoveryProgress(), CancellationToken.None).GetAwaiter().GetResult(); }
            catch (IOException) when (reached) { }
            running = false;
            typeof(InstallerEngine).GetProperty("TransactionCheckpoint", StorageTestFlags)!.SetValue(fixture.Engine, null);
            Check(reached && fixture.Engine.HasPendingTransactions, "Fixture did not leave a real pending package transaction");
            return new(layout, original, stamp, () => fixture.Engine.HasPendingTransactions);
        }
    }

    private sealed class StorageRecoveryProgress : IProgress<InstallerProgress>
    { public void Report(InstallerProgress value) { } }

    private static void AssertStorageUiRestored(Fixture fixture, PendingStorageUi pending)
    {
        Check(!pending.Pending(), "Mandatory storage recovery remains pending");
        Check(File.ReadAllBytes(pending.Target).SequenceEqual(pending.Original) && File.GetLastWriteTimeUtc(pending.Target) == pending.Stamp,
            "Mandatory recovery did not restore original bytes and timestamp");
        Check(!fixture.Vm.IsBusy && !fixture.Vm.HasSoundIntegrationNotice, "Successful storage recovery left busy state or stale warning");
    }

    private static void RequestStorageExitAndWait(Fixture fixture)
    {
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", StorageTestFlags)!.Invoke(fixture.Vm, null);
        if (typeof(CompanionViewModel).GetField("_soundTask", StorageTestFlags)!.GetValue(fixture.Vm) is Task task)
            AwaitDataMove(task);
    }

    private static void StorageRecoveryIgnoresOptionalChecks()
    {
        foreach (var world in new[] { false, true })
        {
            using var fixture = new Fixture(savedCommunity: true); fixture.Vm.SoundAutoCheck = false;
            var pending = CreatePendingStorageUi(fixture, world); var optional = 0;
            typeof(CompanionViewModel).GetField("_soundRunner", StorageTestFlags)!.SetValue(fixture.Vm,
                (Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>>)((_, _, _) =>
                {
                    optional++; return Task.FromResult(new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []));
                }));
            AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
            AssertStorageUiRestored(fixture, pending);
            Check(optional == 0, "Mandatory storage recovery unexpectedly ran optional XML checks");
        }
    }

    private static void StorageRecoveryDefersAutomaticExit()
    {
        foreach (var world in new[] { false, true })
        {
            using var fixture = new Fixture(savedCommunity: true); fixture.Vm.SoundAutoCheck = false;
            var pending = CreatePendingStorageUi(fixture, world); var running = true; var exits = 0;
            fixture.Vm.ExitRequested += () => exits++;
            typeof(CompanionViewModel).GetField("_soundSimulator", StorageTestFlags)!.SetValue(fixture.Vm, (Func<bool>)(() => running));
            var interrupted = File.ReadAllBytes(pending.Target);
            AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
            RequestStorageExitAndWait(fixture);
            Check(pending.Pending() && exits == 0 && fixture.Vm.SoundIntegrationNotice == fixture.Vm.L["C.SoundIntegration.Deferred"],
                "Pending storage recovery did not defer and hold automatic exit while MSFS is running");
            Check(interrupted.AsSpan().SequenceEqual(File.ReadAllBytes(pending.Target)), "UI recovery wrote while the simulator was active");
            running = false; AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
            AssertStorageUiRestored(fixture, pending); Check(exits == 1, "Recovery did not release the waiting automatic exit exactly once");
            AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync()); Check(exits == 1, "Already-completed recovery requested a second exit");
        }
    }

    private static void StorageRecoveryConflictKeepsAppOpen()
    {
        foreach (var world in new[] { false, true })
        {
            using var fixture = new Fixture(savedCommunity: true); fixture.Vm.SoundAutoCheck = false;
            var pending = CreatePendingStorageUi(fixture, world); var ours = File.ReadAllBytes(pending.Target); var exits = 0;
            fixture.Vm.ExitRequested += () => exits++;
            File.WriteAllText(pending.Target, "external user modification");
            RequestStorageExitAndWait(fixture);
            Check(exits == 0 && pending.Pending() && !fixture.Vm.IsBusy && fixture.Vm.SoundIntegrationNotice == fixture.Vm.L["C.SoundIntegration.Pending"],
                "Conflicting recovery closed the app, hid the warning or retained busy state");
            Check(File.ReadAllText(pending.Target) == "external user modification" && fixture.Vm.SoundIntegrationDetails.Length > 0,
                "Recovery overwrote external data or omitted the failure details");
            File.WriteAllBytes(pending.Target, ours);
            AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync());
            AssertStorageUiRestored(fixture, pending); Check(exits == 1, "Successful retry did not release the blocked exit");
        }
    }

    private static void StorageRecoveryBlocksMigration()
    {
        foreach (var world in new[] { false, true })
        {
            using var fixture = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs { Result = true });
            fixture.Vm.SoundAutoCheck = false;
            var pending = CreatePendingStorageUi(fixture, world);
            var previous = fixture.Vm.DataStoragePath; var settings = File.ReadAllBytes(fixture.SettingsPath);
            var candidate = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "different-data-root"); var blocked = false;
            try { AwaitDataMove(fixture.Vm.ChangeDataStorageAsync(candidate)); }
            catch (IOException) { blocked = true; }
            Check(blocked && pending.Pending() && fixture.Vm.DataStoragePath == previous && !Directory.Exists(candidate),
                "Data migration hid or moved pending storage recovery");
            Check(settings.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.SettingsPath)), "Blocked migration rewrote settings");
        }
    }

    private static void StorageRecoveryUnknownWorldEvidence()
    {
        using var fixture = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs { Result = true });
        fixture.Vm.SoundAutoCheck = false;
        var evidence = Path.Combine(fixture.Vm.StoragePath, "WorldData", "recovery", "unknown-retained-operation"); Directory.CreateDirectory(evidence);
        var original = Encoding.UTF8.GetBytes("retained unknown recovery evidence"); var file = Path.Combine(evidence, "unknown.bin"); File.WriteAllBytes(file, original);
        var exits = 0; fixture.Vm.ExitRequested += () => exits++;
        RequestStorageExitAndWait(fixture);
        Check(exits == 0 && fixture.Vm.SoundIntegrationNotice == fixture.Vm.L["C.SoundIntegration.Pending"] && !fixture.Vm.IsBusy,
            "Unknown recovery evidence was hidden from automatic exit or did not report a recoverable error");
        var candidate = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "other-data"); var blocked = false;
        try { AwaitDataMove(fixture.Vm.ChangeDataStorageAsync(candidate)); } catch (IOException) { blocked = true; }
        Check(blocked && !Directory.Exists(candidate) && original.AsSpan().SequenceEqual(File.ReadAllBytes(file)),
            "Migration or failed recovery discarded unknown retained evidence");
    }

    private static void StorageRecoveryBlocksAudioMigration()
    {
        foreach (var unknown in new[] { false, true })
        {
            var dialogs = new RejectingDialogs { Result = true, AllowInformation = true };
            using var fixture = new Fixture(savedCommunity: true, dialogs: dialogs);
            fixture.Vm.SoundAutoCheck = false;
            PendingStorageUi? pending = null;
            if (!unknown) pending = CreatePendingStorageUi(fixture, world: true);
            else
            {
                var retained = Path.Combine(fixture.Vm.StoragePath, "WorldData", "recovery", "unknown-operation"); Directory.CreateDirectory(retained);
                File.WriteAllText(Path.Combine(retained, "original.bin"), "retained unknown world evidence");
            }
            var previous = fixture.Vm.StoragePath; var settings = File.ReadAllBytes(fixture.SettingsPath);
            var originals = Directory.EnumerateFiles(previous, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var candidate = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "different-audio-root"); var blocked = false;
            try { AwaitDataMove(fixture.Vm.ChangeStorageAsync(candidate)); } catch (IOException) { blocked = true; }
            Check(blocked && fixture.Vm.StoragePath == previous && !Directory.Exists(candidate) && dialogs.InformationCount == 0, "Audio migration copied or hid pending world recovery");
            Check(settings.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.SettingsPath)) &&
                originals.All(file => File.Exists(file.Key) && file.Value.AsSpan().SequenceEqual(File.ReadAllBytes(file.Key))),
                "Blocked audio migration changed settings or retained recovery evidence");
            if (pending is null) continue;
            AwaitDataMove(fixture.Vm.CheckSoundIntegrationAsync()); AssertStorageUiRestored(fixture, pending);
            AwaitDataMove(fixture.Vm.ChangeStorageAsync(candidate));
            Check(fixture.Vm.StoragePath == candidate && Directory.Exists(previous) && Directory.Exists(Path.Combine(candidate, "WorldData", "recovery")) && dialogs.InformationCount == 1,
                "Audio migration stayed blocked after recovery or lost terminal evidence/source data");
        }
    }

    private static void StorageRecoveryTerminalSessionMigration()
    {
        foreach (var state in new[] { "restored", "committed", "legacy", "missing-header" })
        {
            var dialogs = new RejectingDialogs { Result = true, AllowInformation = true };
            using var fixture = new Fixture(savedCommunity: true, dialogs: dialogs);
            fixture.Vm.SoundAutoCheck = false;
            if (state == "restored")
            {
                var pending = CreatePendingStorageUi(fixture, world: false);
                Check(fixture.Engine.RecoverPendingPackages(fixture.WorkFolder) == 1 && !pending.Pending(), "Fixture did not retain a restored journal");
            }
            else
            {
                var session = Path.Combine(fixture.Engine.SessionDirectory, "retained-fixture");
                if (state == "committed")
                {
                    // Real internal transaction APIs, not fabricated terminal JSON. Infrastructure's
                    // friend assembly is the core harness; this WPF harness deliberately uses reflection.
                    var assembly = typeof(InstallerEngine).Assembly;
                    var logType = assembly.GetType("RandomEverywhereInstaller.Infrastructure.Installer.InstallerLog", throwOnError: true)!;
                    var transactionType = assembly.GetType("RandomEverywhereInstaller.Infrastructure.Installer.InstallTransaction", throwOnError: true)!;
                    var log = Activator.CreateInstance(logType, ["RE-AppTests"]);
                    var transaction = Activator.CreateInstance(transactionType,
                        [fixture.WorkFolder, Path.Combine(session, "Backup"), log, null, (Action)(() => { }), (Action)(() => { }), fixture.Vm.DataStoragePath])!;
                    var target = Path.Combine(fixture.WorkFolder, "fixture-package", "payload.txt"); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllText(target, "original fixture data");
                    transactionType.GetMethod("WriteBytes", StorageTestFlags)!.Invoke(transaction, [target, Encoding.UTF8.GetBytes("committed fixture data")]);
                    transactionType.GetMethod("Commit", BindingFlags.Instance | BindingFlags.Public)!.Invoke(transaction, null);
                }
                else
                {
                    var retained = Path.Combine(session, state == "legacy" ? "Staging" : "Backup"); Directory.CreateDirectory(retained);
                    File.WriteAllText(Path.Combine(retained, "original.bin"), "unresolved retained original");
                }
            }
            var terminal = state is "restored" or "committed";
            Check(fixture.Engine.HasUnresolvedSessionEvidence != terminal, "Session evidence classification is wrong for " + state);
            var previous = fixture.Vm.DataStoragePath; var settings = File.ReadAllBytes(fixture.SettingsPath);
            var originals = Directory.EnumerateFiles(fixture.Engine.SessionDirectory, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var candidate = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "relocated-data"); var blocked = false;
            try { AwaitDataMove(fixture.Vm.ChangeDataStorageAsync(candidate)); } catch (IOException) { blocked = true; }
            Check(originals.All(file => File.Exists(file.Key) && file.Value.AsSpan().SequenceEqual(File.ReadAllBytes(file.Key))), "Migration changed original recovery evidence");
            if (terminal)
            {
                Check(!blocked && fixture.Vm.DataStoragePath == candidate && fixture.Engine.DataStorageRoot == candidate && dialogs.InformationCount == 1,
                    "A valid terminal journal unnecessarily blocked data migration");
                Check(originals.All(file => File.Exists(Path.Combine(candidate, Path.GetRelativePath(previous, file.Key))) &&
                    file.Value.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(candidate, Path.GetRelativePath(previous, file.Key))))),
                    "Migration did not preserve the terminal recovery evidence at the new root");
            }
            else
                Check(blocked && fixture.Vm.DataStoragePath == previous && !Directory.Exists(candidate) && settings.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.SettingsPath)) && dialogs.InformationCount == 0,
                    "Legacy or incomplete evidence was hidden by migration");
        }
    }
}
