using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Paths;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Core.Models;
using System.Net;
using System.Text;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void LinkerRetargetConsumers()
    {
        VerifyIndexRetargetDuringDiscovery();
        VerifyIndexRetargetAfterReadingMission();
        VerifyMissionCopyRetarget();
        using (var f = new AuditFixture())
        {
            var logical = Path.Combine(f.Community, "hpg-airbus-h145");
            var physical = MoveFixturePackage(f.Root, logical);
            var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
            var original = File.ReadAllBytes(Path.Combine(physical, "html_ui/HPGH145-System/GeneratedMissionIndex.json"));
            try
            {
                try
                {
                    MissionIndexGenerator.Generate(f.Community, CancellationToken.None, (_, _) =>
                    { Directory.Delete(logical); CreateTestJunction(logical, other); });
                    throw new InvalidOperationException("Index followed retargeted H145");
                }
                catch (PackagePathException) { }
                False(Directory.EnumerateFileSystemEntries(other).Any(), "Index wrote into new destination");
                True(original.SequenceEqual(File.ReadAllBytes(Path.Combine(physical, "html_ui/HPGH145-System/GeneratedMissionIndex.json"))), "Index replaced original after retarget");
            }
            finally { Directory.Delete(logical); }
        }
        using (var f = new MapFixtureState())
        {
            // Pre-resolver journals used the physical Store Community as owner.
            var alias = StoreCacheAlias(f.Root);
            try
            {
                var operation = Path.Combine(f.Backups, "Recovery", Guid.NewGuid().ToString("N"));
                var journal = DurableFileJournal.Create(operation, "Maps", f.Community,
                    (key, _) => DurableFileJournal.Scoped(f.Community, Path.Combine(f.Community, key)), f.Backups);
                journal.WriteBytes(f.Key, Encoding.UTF8.GetBytes("changed"), () => { });
                Equal(1, MapTilePatchService.RecoverPending(Path.Combine(alias, "Community"), f.Backups, () => false));
                True(File.ReadAllText(f.First).Contains(MapTilePatchService.OldStreetUrl, StringComparison.Ordinal), "Legacy Store journal not restored");
            }
            finally { Directory.Delete(alias); }
        }
        foreach (var phase in new[] { "prepared:", "before-write:" })
        {
            using var f = new MapFixtureState();
            var logical = Path.Combine(f.Community, "hpg-airbus-h145");
            var physical = MoveFixturePackage(f.Root, logical);
            var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
            var swapped = false;
            try
            {
                try
                {
                    MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, point =>
                    {
                        if (swapped || point != phase + f.Key) return;
                        swapped = true; Directory.Delete(logical); CreateTestJunction(logical, other);
                    }, CancellationToken.None);
                    throw new InvalidOperationException("Retargeted map operation succeeded");
                }
                catch (IOException) { }
                True(swapped, "Retarget checkpoint not reached");
                False(Directory.EnumerateFileSystemEntries(other).Any(), "Map wrote into new destination");
                try { MapTilePatchService.RecoverPending(f.Community, f.Backups, () => false); throw new InvalidOperationException("Map recovery followed retarget"); }
                catch (IOException) { }
                Directory.Delete(logical); CreateTestJunction(logical, physical);
                MapTilePatchService.RecoverPending(f.Community, f.Backups, () => false);
                True(File.ReadAllText(f.First).Contains(MapTilePatchService.OldStreetUrl, StringComparison.Ordinal), "Map original not restored");
            }
            finally { Directory.Delete(logical); }
        }
        using (var f = new WorldRecoveryFixture())
        {
            var logical = Path.Combine(f.Community, "hpg-airbus-h145");
            var physical = MoveFixturePackage(f.Root, logical);
            var plan = f.Service.Plan(f.Community, false);
            var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
            var swapped = false;
            f.Checkpoint = point =>
            {
                if (swapped || point != "before-write:" + RecoveryDatabaseKey) return;
                swapped = true; Directory.Delete(logical); CreateTestJunction(logical, other);
            };
            try
            {
                // The new package has no databases: report the changed link before comparing preview rows.
                Directory.Delete(logical); CreateTestJunction(logical, other);
                try { f.Service.ApplyAsync(plan, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Stale world preview accepted"); }
                catch (PackagePathException e) { CheckTargetChange(e, logical, physical, other); }
                False(Directory.EnumerateFileSystemEntries(other).Any(), "Preview wrote into replacement package");
                Directory.Delete(logical); CreateTestJunction(logical, physical);
                try { f.Service.ApplyAsync(plan, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Retargeted world operation succeeded"); }
                catch (AggregateException e) { CheckTargetChange(PackagePathException.FindTargetChange(e), logical, physical, other); }
                True(swapped, "World retarget checkpoint not reached");
                try { f.Restart().RecoverPending(f.Community); throw new InvalidOperationException("World recovery accepted a replacement package"); }
                catch (PackagePathException e) { CheckTargetChange(e, logical, physical, other); }
                False(Directory.EnumerateFileSystemEntries(other).Any(), "World wrote into new destination");
                Directory.Delete(logical); CreateTestJunction(logical, physical);
                f.Checkpoint = null; f.Restart().RecoverPending(f.Community);
                True(File.ReadAllText(f.Database).Contains("Old Airport", StringComparison.Ordinal), "World original not restored");
            }
            finally { Directory.Delete(logical); }
        }
        using (var f = new LinkerFixture())
        {
            var logical = f.Link(Path.Combine(f.Community, "addon"), f.Package);
            var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
            var content = Encoding.UTF8.GetBytes("{\"mission\":\"train\"}");
            var swap = false;
            using var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(_ =>
            {
                if (swap) { Directory.Delete(logical); CreateTestJunction(logical, other); }
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            })), "https://api.example/commit", "https://api.example/content", "https://raw.example/");
            var info = new TrainScriptInfo(new string('a', 40), TrainScriptService.BlobSha(content), content.Length);
            var destination = Path.Combine(logical, "train.json");
            File.WriteAllText(destination, "user edits");
            var backup = service.DownloadAsync(info, destination, Path.Combine(f.Root, "backups"), CancellationToken.None, f.Community).GetAwaiter().GetResult();
            Equal("user edits", File.ReadAllText(backup!));
            swap = true;
            try { service.DownloadAsync(info, destination, null, CancellationToken.None, f.Community).GetAwaiter().GetResult(); throw new InvalidOperationException("Train retarget accepted"); }
            catch (PackagePathException) { }
            False(Directory.EnumerateFileSystemEntries(other).Any(), "Train wrote into new destination");
        }
    }

    private static void CheckTargetChange(PackagePathException? change, string logical, string previous, string current)
    {
        True(change is not null, "Missing changed-target diagnostic");
        Equal(logical, change!.PackagePath);
        Equal(previous, change.PreviousTarget!);
        Equal(current, change.CurrentTarget!);
    }

    private static void VerifyMissionCopyRetarget()
    {
        using var f = new MissionCopyFixture();
        var logical = Path.Combine(f.Root, "pkg");
        var previous = MoveFixturePackage(f.Root, logical);
        var current = Directory.CreateDirectory(Path.Combine(f.Root, "replacement")).FullName;
        var translation = TextLanguage(("UI.1", "Dopo {0}"));
        var service = new MissionTextService(f.Data)
        {
            CopyCheckpoint = point =>
            {
                if (point != "before-write:clone-IT") return;
                Directory.Delete(logical);
                CreateTestJunction(logical, current);
            }
        };
        try
        {
            var result = service.Create(f.Script, "IT", translation);
            Equal(MissionTextOutcome.WriteFailed, result.Outcome);
            CheckTargetChange(result.TargetChange, logical, previous, current);
            var restarted = new MissionTextService(f.Data);
            var retry = restarted.Create(f.Script, "IT", translation);
            Equal(MissionTextOutcome.WriteFailed, retry.Outcome);
            CheckTargetChange(retry.TargetChange, logical, previous, current);
            CheckTargetChange(restarted.Remove(f.Script, "IT").TargetChange, logical, previous, current);
            False(Directory.EnumerateFileSystemEntries(current).Any(), "Mission recovery modified replacement package");
            Directory.Delete(logical); CreateTestJunction(logical, previous);
            _ = restarted.NeedsIndexRefresh(f.Script);
            f.CheckOriginals();
            Equal(MissionTextOutcome.Applied, restarted.Create(f.Script, "IT", translation).Outcome);
        }
        finally { Directory.Delete(logical); }
    }

    private static void VerifyIndexRetargetDuringDiscovery()
    {
        using var f = new LinkerFixture();
        var aircraft = f.Link(Path.Combine(f.Community, "hpg-airbus-h145"), f.Package);
        f.Link(Path.Combine(f.Community, "second-aircraft-name"), f.Package);
        var replacement = Directory.CreateDirectory(Path.Combine(f.Root, "replacement")).FullName;
        var notified = false;
        try
        {
            // Duplicate-package discovery runs after the aircraft was pinned and before staging.
            MissionIndexGenerator.Generate(f.Community, CancellationToken.None, warning: _ =>
            {
                notified = true;
                Directory.Delete(aircraft);
                CreateTestJunction(aircraft, replacement);
            });
            throw new InvalidOperationException("An aircraft change during discovery was ignored.");
        }
        catch (PackagePathException error)
        {
            Equal(aircraft, error.PackagePath);
            Equal(f.Package, error.PreviousTarget!);
            Equal(replacement, error.CurrentTarget!);
        }
        True(notified, "Discovery did not reach the duplicate package.");
        False(Directory.Exists(Path.Combine(f.Package, "html_ui")), "Created index folders in the former aircraft after retarget.");
        False(Directory.EnumerateFileSystemEntries(replacement).Any(), "Created index folders in the replacement aircraft.");
    }

    private static void VerifyIndexRetargetAfterReadingMission()
    {
        using var f = new LinkerFixture();
        var logical = f.Link(Path.Combine(f.Community, "missions"), f.Package);
        var replacement = Directory.CreateDirectory(Path.Combine(f.Root, "replacement")).FullName;
        IndexMission(f.Community, "missions", "one.json", "{\"id\":1}");
        var target = IndexTarget(f.Community);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "previous index");
        var staging = Path.Combine(f.Root, "staging");
        try
        {
            MissionIndexGenerator.Generate(f.Community, CancellationToken.None, (_, _) =>
            {
                Directory.Delete(logical);
                CreateTestJunction(logical, replacement);
            }, activate: (_, _) => throw new InvalidOperationException("Activated a stale index."), stagingDirectory: staging);
            throw new InvalidOperationException("Published an index built from a former package.");
        }
        catch (PackagePathException error)
        {
            Equal(logical, error.PackagePath);
            Equal(f.Package, error.PreviousTarget!);
            Equal(replacement, error.CurrentTarget!);
        }
        Equal("previous index", File.ReadAllText(target));
        False(Directory.EnumerateFileSystemEntries(staging).Any(), "Retained a partial index.");
        False(Directory.EnumerateFileSystemEntries(replacement).Any(), "Changed the replacement mission package.");
        Directory.Delete(logical);
        CreateTestJunction(logical, f.Package);
        Equal(1, MissionIndexGenerator.Generate(f.Community, CancellationToken.None));
    }

    private static void LinkerHybridInventory()
    {
        using var f = new AuditFixture();
        var before = f.Engine.InspectCommunityPackages(f.Community, SimulatorType.Msfs2024).Single(p => p.Definition.Id == "ANDREW_MISSION_PACK");
        var physical = MoveFixturePackage(f.Root, f.Package);
        var alias = Path.Combine(f.Community, "zz-alias"); CreateTestJunction(alias, physical);
        File.WriteAllText(Path.Combine(f.Community, "user-note.txt"), "keep");
        try
        {
            var inventory = f.Engine.InspectCommunityPackages(f.Community, SimulatorType.Msfs2024);
            var mission = inventory.Single(p => p.Definition.Id == "ANDREW_MISSION_PACK");
            Equal(before.State, mission.State); // Minimal fixture remains incomplete; links must not change its integrity verdict.
            Equal(1, mission.Roots.Count);
            True(f.Engine.DetectAndrewPackage(f.Community).PackagePath.Equals(f.Package, StringComparison.OrdinalIgnoreCase), "UI identity became physical");
            True(f.Engine.DetectH145(f.Community).Installed, "Local aircraft hidden by linked mission");
            Equal("keep", File.ReadAllText(Path.Combine(f.Community, "user-note.txt")));
        }
        finally { Directory.Delete(alias); Directory.Delete(f.Package); }
    }
    private static string MoveFixturePackage(string root, string logical)
    {
        var physical = Path.Combine(root, "external-" + Guid.NewGuid().ToString("N"));
        if (!Path.GetFullPath(logical).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture move escaped root");
        Directory.Move(logical, physical); CreateTestJunction(logical, physical); return physical;
    }

    private static void LinkerWriteConsumers()
    {
        using (var f = new LinkerFixture())
        {
            var aircraft = Directory.CreateDirectory(Path.Combine(f.Community, "aircraft-storage")).FullName;
            f.Link(Path.Combine(f.Community, "hpg-airbus-h145"), aircraft);
            IndexMission(f.Community, "missions", "one.json", "{\"id\":1}");
            var target = IndexTarget(f.Community);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "previous index");
            var tx = new InstallTransaction(f.Community, Path.Combine(f.Root, "journal"), new InstallerLog(f.Root));
            tx.CaptureFile(target);
            Equal(1, MissionIndexGenerator.Generate(f.Community, CancellationToken.None, activate: tx.WriteFile, stagingDirectory: tx.StagingDirectory));
            False(File.ReadAllText(target) == "previous index", "The staged index was never activated.");
            tx.Rollback();
            Equal("previous index", File.ReadAllText(target));

            var stage = Directory.CreateDirectory(Path.Combine(f.Root, "aircraft-update")).FullName;
            File.WriteAllText(Path.Combine(stage, "patch.json"), "{}");
            var merge = new InstallTransaction(f.Community, Path.Combine(f.Root, "merge"), new InstallerLog(f.Root));
            merge.MergePackage(stage, "hpg-airbus-h145");
            merge.Commit();
            var physicalPatch = Path.Combine(aircraft, "patch.json");
            Equal("{}", File.ReadAllText(physicalPatch));
            File.Delete(Path.Combine(stage, "patch.json"));
            File.WriteAllText(Path.Combine(stage, "new.json"), "{}");
            var replace = new InstallTransaction(f.Community, Path.Combine(f.Root, "replace"), new InstallerLog(f.Root));
            replace.ReplacePackage(stage, "hpg-airbus-h145");
            False(File.Exists(physicalPatch), "Replacement left the superseded file in place.");
            replace.Rollback();
            Equal("{}", File.ReadAllText(physicalPatch));
            Equal("previous index", File.ReadAllText(target));
        }
        foreach (var insideCommunity in new[] { false, true })
        {
            using var f = new AuditFixture();
            var h145 = Path.Combine(f.Community, "hpg-airbus-h145");
            var library = insideCommunity ? f.Community : f.Root;
            MoveFixturePackage(library, f.Package); MoveFixturePackage(library, h145);
            try
            {
                var result = f.Engine.InstallAndrewUpdateAsync(new AndrewUpdateRequest(f.Community, f.Engine.InspectAndrewUpdate(f.Source)), AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
                True(result.Success && !result.RolledBack, "Linked mission update failed");
                True(File.ReadAllBytes(f.Source).SequenceEqual(File.ReadAllBytes(f.Target)), "Linked mission bytes differ");
                True(File.Exists(IndexTarget(f.Community)), "Linked H145 index missing");
                True(PackageIntegrityOverrides.Read(f.Engine.DataStorageRoot, f.Community).ContainsKey(Path.GetFileName(f.Package) + "/layout.json"),
                    "Updated layout receipt lost the explicit logical package name.");
                File.WriteAllText(Path.Combine(h145, "Version_500.txt"), "500");
                File.WriteAllText(Path.Combine(h145, "manifest.json"), "{\"total_package_size\":\"0\"}");
                var aircraft = f.Engine.UpdateH145Async(f.Community, AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
                True(aircraft.IsVersion500OrLater && File.Exists(Path.Combine(h145, "layout.json")), "Linked aircraft maintenance failed");
            }
            finally { Directory.Delete(f.Package); Directory.Delete(h145); }
        }
        using (var f = new MapFixtureState())
        {
            var logical = Path.Combine(f.Community, "hpg-airbus-h145");
            MoveFixturePackage(f.Root, logical);
            try
            {
                var result = MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, null, CancellationToken.None);
                Equal(2, result.Files);
                True(File.ReadAllText(f.First).Contains(MapTilePatchService.NewStreetUrl, StringComparison.Ordinal), "Linked map not patched");
                BackupRestoreService.RestoreCore(result.BackupDirectory!, f.Community, BackupKind.Maps, Path.Combine(f.Root, "restore"), () => false);
                True(File.ReadAllText(f.First).Contains(MapTilePatchService.OldStreetUrl, StringComparison.Ordinal), "Linked map backup not restored");
            }
            finally { Directory.Delete(logical); }
        }
        using (var f = new WorldRecoveryFixture())
        {
            var logical = Path.Combine(f.Community, "hpg-airbus-h145");
            MoveFixturePackage(f.Root, logical);
            try
            {
                f.Service.ApplyAsync(f.Service.Plan(f.Community, false), CancellationToken.None).GetAwaiter().GetResult();
                True(File.ReadAllText(f.Database).Contains("New Airport", StringComparison.Ordinal), "Linked world database not updated");
                f.Service.ApplyAsync(f.Service.Plan(f.Community, true), CancellationToken.None).GetAwaiter().GetResult();
                True(File.ReadAllText(f.Database).Contains("Old Airport", StringComparison.Ordinal), "Linked world database not restored");
            }
            finally { Directory.Delete(logical); }
        }
        using (var f = new BasepackFixture())
        {
            MoveFixturePackage(f.Root, f.Package);
            try { f.Apply(); True(File.ReadAllBytes(f.NewSound).SequenceEqual(f.NewBytes), "Linked Basepack not updated"); }
            finally { Directory.Delete(f.Package); }
        }
        using (var f = new MissionCopyFixture())
        {
            var package = Path.Combine(f.Root, "pkg"); MoveFixturePackage(f.Root, package);
            try
            {
                var service = new MissionTextService(f.Data);
                Equal(MissionTextOutcome.Applied, service.Create(f.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
                True(File.Exists(f.Clone), "Linked mission text copy missing");
            }
            finally { Directory.Delete(package); }
        }
    }

    private sealed class LinkerFixture : IDisposable
    {
        internal string Root { get; } = CreateTemporaryDirectory();
        internal string Community { get; }
        internal string Package { get; }
        internal List<string> Links { get; } = [];
        internal LinkerFixture()
        {
            Community = Directory.CreateDirectory(Path.Combine(Root, "Community")).FullName;
            Package = Directory.CreateDirectory(Path.Combine(Root, "library", "package")).FullName;
            File.WriteAllText(Path.Combine(Package, "original.txt"), "original");
        }
        internal string Link(string path, string target, bool symbolic = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (symbolic) Directory.CreateSymbolicLink(path, target); else CreateTestJunction(path, target);
            Links.Add(path); return path;
        }
        public void Dispose()
        {
            foreach (var link in Links.AsEnumerable().Reverse())
                if (new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link);
            Directory.Delete(Root, true);
        }
    }

    private static void LinkerRootResolution()
    {
        using var f = new LinkerFixture();
        var second = f.Link(Path.Combine(f.Root, "second"), f.Package);
        string first;
        var symbolic = true;
        try { first = f.Link(Path.Combine(f.Root, "first"), second, symbolic: true); }
        catch (IOException error) when ((error.HResult & 0xffff) == 1314 && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            symbolic = false;
            Console.WriteLine("NOT RUN locally: directory-symlink variant requires SeCreateSymbolicLinkPrivilege; mandatory on GitHub Windows CI. Junction variant continues.");
            first = f.Link(Path.Combine(f.Root, "first"), second);
        }
        var logical = f.Link(Path.Combine(f.Community, "addon"), first);
        var communityAlias = f.Link(Path.Combine(f.Root, "selected-community"), f.Community);
        var resolved = CommunityPackagePaths.Package(communityAlias, "addon");
        Equal(f.Package, resolved.PhysicalPath);
        Equal(Path.Combine(communityAlias, "addon"), resolved.LogicalPath);
        True((!symbolic || resolved.Chain.Any(s => s.Kind == "directory-symbolic-link")) && resolved.Chain.Count >= 3, "Link chain not recorded");
        Equal("original", File.ReadAllText(resolved.File("original.txt")));
        var nested = f.Link(Path.Combine(f.Package, "nested"), f.Root);
        try { resolved.File("nested/secret.txt"); throw new InvalidOperationException("Nested redirect accepted"); }
        catch (PackagePathException) { }
        try { resolved.File("../outside.txt"); throw new InvalidOperationException("Traversal accepted"); }
        catch (PackagePathException) { }
        var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
        Directory.Delete(logical); CreateTestJunction(logical, other);
        try { resolved.Verify(); throw new InvalidOperationException("Retarget accepted"); }
        catch (PackagePathException e) { True(e.Message.Contains(f.Package, StringComparison.Ordinal) && e.Message.Contains(other, StringComparison.Ordinal), "Retarget diagnostic lost destinations"); }
    }

    private static void LinkerRejectedChains()
    {
        using var f = new LinkerFixture();
        var chain = f.Package;
        for (var n = 0; n < 8; n++) chain = f.Link(Path.Combine(f.Root, "hop" + n), chain);
        Equal(f.Package, CommunityPackagePaths.Resolve(chain, true).PhysicalPath);
        chain = f.Link(Path.Combine(f.Root, "hop8"), chain);
        try { CommunityPackagePaths.Resolve(chain, true); throw new InvalidOperationException("Too many hops accepted"); }
        catch (PackagePathException) { }
        var a = Path.Combine(f.Root, "cycleA"); var b = Path.Combine(f.Root, "cycleB");
        f.Link(a, b); f.Link(b, a);
        try { CommunityPackagePaths.Resolve(a, true); throw new InvalidOperationException("Cycle accepted"); }
        catch (PackagePathException) { }
        var broken = f.Link(Path.Combine(f.Root, "broken"), Path.Combine(f.Root, "missing"));
        try { CommunityPackagePaths.Resolve(broken, true); throw new InvalidOperationException("Broken link accepted"); }
        catch (PackagePathException) { }
        try { CommunityPackagePaths.Resolve(broken, true, allowMissing: true); throw new InvalidOperationException("Dangling link treated as new package"); }
        catch (PackagePathException) { }
        try { CommunityPackagePaths.Resolve(@"\\localhost\invalid\package", true); throw new InvalidOperationException("Network accepted"); }
        catch (IOException) { }
        var official = Directory.CreateDirectory(Path.Combine(f.Root, "OneStore", "addon")).FullName;
        var protectedLink = f.Link(Path.Combine(f.Community, "protected"), official);
        try { CommunityPackagePaths.Resolve(protectedLink, true); throw new InvalidOperationException("Protected target accepted"); }
        catch (PackagePathException) { }
        var marketplace = Directory.CreateDirectory(Path.Combine(f.Root, "marketplace")).FullName;
        File.WriteAllText(Path.Combine(marketplace, "content.fsarchive"), "encrypted fixture");
        var encrypted = f.Link(Path.Combine(f.Community, "encrypted"), marketplace);
        try { CommunityPackagePaths.Resolve(encrypted, true); throw new InvalidOperationException("Encrypted target accepted"); }
        catch (PackagePathException) { }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        try { CommunityPackagePaths.Resolve(windows, true); throw new InvalidOperationException("Windows target accepted"); }
        catch (PackagePathException) { }
    }

    private static void LinkerTransactionRecovery()
    {
        using var f = new LinkerFixture();
        var logical = f.Link(Path.Combine(f.Community, "addon"), f.Package);
        var stage = Directory.CreateDirectory(Path.Combine(f.Root, "stage")).FullName;
        File.WriteAllText(Path.Combine(stage, "original.txt"), "changed");
        var log = new InstallerLog("RE-LinkerTests");
        var recovery = Path.Combine(f.Root, "recovery");
        var tx = new InstallTransaction(f.Community, recovery, log);
        tx.PinPackages(["addon"]);
        tx.MergePackage(stage, "addon");
        var trace = Diagnostics.SessionDiagnostics.Snapshot();
        True(trace.Contains("logical=" + logical, StringComparison.Ordinal) &&
            trace.Contains("chain=junction:" + logical + "->" + f.Package, StringComparison.Ordinal),
            "Exportable diagnostics lost the pinned package's logical path or junction destination.");
        Equal("changed", File.ReadAllText(Path.Combine(f.Package, "original.txt")));
        True(File.Exists(Path.Combine(recovery, "package-paths.json")), "Physical identity not persisted");
        var ledger = Path.Combine(recovery, "package-paths.json");
        File.Move(ledger, ledger + ".saved");
        try { InstallTransaction.Recover(f.Community, recovery, () => { }); throw new InvalidOperationException("Missing identity accepted"); }
        catch (IOException) { }
        File.Move(ledger + ".saved", ledger);
        var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "original.txt"), "sentinel");
        Directory.Delete(logical); CreateTestJunction(logical, other);
        try { tx.Commit(); throw new InvalidOperationException("Retargeted commit accepted"); }
        catch (PackagePathException) { }
        try { InstallTransaction.Recover(f.Community, recovery, () => { }); throw new InvalidOperationException("Recovery followed new target"); }
        catch (PackagePathException) { }
        Equal("sentinel", File.ReadAllText(Path.Combine(other, "original.txt")));
        Directory.Delete(logical); CreateTestJunction(logical, f.Package);
        InstallTransaction.Recover(f.Community, recovery, () => { });
        Equal("original", File.ReadAllText(Path.Combine(f.Package, "original.txt")));
        InstallTransaction.Recover(f.Community, recovery, () => { });
        var duplicate = f.Link(Path.Combine(f.Community, "alias"), f.Package);
        var paths = CommunityOperationPaths.Create(f.Community, Path.Combine(f.Root, "duplicates"));
        paths.Resolve("addon", true);
        try { paths.Resolve("alias", true); throw new InvalidOperationException("Duplicate write destination accepted"); }
        catch (PackagePathException) { }
    }
}
