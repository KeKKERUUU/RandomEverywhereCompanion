using System.Text;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunPackageReceiptPathTests()
    {
        RunWindows("Store metadata receipts accept logical and physical Community paths", StoreMetadataReceiptPaths, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Store cumulative update commits receipts and preserves unrelated linked packages", StoreCumulativeUpdateReceipts, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Mission-only updates preserve protected unrelated package metadata", MissionUpdateDoesNotMaintainUnrelatedPackages);
        RunWindows("Manual cumulative JSON install preserves unrelated Store package metadata", ManualCumulativeUpdatePreservesUnrelatedMetadata, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Manual cumulative update still rolls back required metadata on failure", ManualCumulativeUpdateMetadataRollback);
        RunWindows("Linked-package receipts keep the explicit logical package identity", LinkedPackageReceiptPaths, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Metadata receipts reject escaped, nested-linked and protected targets", MetadataReceiptPathGuards, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
    }

    private static string StoreCacheAlias(string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe")).FullName;
        var alias = Path.Combine(parent, "LocalCache");
        CreateTestJunction(alias, root);
        return alias;
    }

    private static void StoreMetadataReceiptPaths()
    {
        var root = CreateTemporaryDirectory();
        string? alias = null;
        try
        {
            var physicalCommunity = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var physicalPackage = Directory.CreateDirectory(Path.Combine(physicalCommunity, "br-mission-dynamicobjectsample")).FullName;
            var physicalLayout = Path.Combine(physicalPackage, "layout.json");
            File.WriteAllText(physicalLayout, "{\"content\":[]}");
            alias = StoreCacheAlias(root);
            var community = Path.Combine(alias, "Community");
            var logicalLayout = Path.Combine(community, "br-mission-dynamicobjectsample", "layout.json");
            var content = Encoding.UTF8.GetBytes("authorized layout bytes");
            var logical = PackageIntegrityOverrides.Describe(community, logicalLayout, content);
            Equal("br-mission-dynamicobjectsample/layout.json", logical.Path);
            Equal(logical, PackageIntegrityOverrides.Describe(community, physicalLayout, content));

            var data = Path.Combine(root, "Data");
            PackageIntegrityOverrides.Record(data, community, [logicalLayout]);
            var first = PackageIntegrityOverrides.Read(data, community)[logical.Path];
            True(PackageFileInventory.Matches(physicalLayout, first), "Receipt does not describe the authorized target.");
            PackageIntegrityOverrides.Record(data, community, [physicalLayout]);
            Equal(first, PackageIntegrityOverrides.Read(data, community)[logical.Path]);
        }
        finally
        {
            if (alias is not null && Directory.Exists(alias)) Directory.Delete(alias);
            Directory.Delete(root, true);
        }
    }

    private static void StoreCumulativeUpdateReceipts()
    {
        using var fixture = new AuditFixture();
        var alias = StoreCacheAlias(fixture.Root);
        var unavailable = Path.Combine(fixture.Community, "unrelated-unavailable");
        try
        {
            var missing = Directory.CreateDirectory(Path.Combine(fixture.Root, "MissingPackage")).FullName;
            CreateTestJunction(unavailable, missing);
            Directory.Delete(missing);
            var sentinel = Path.Combine(fixture.Community, "unrelated", "user.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
            File.WriteAllText(sentinel, "keep untouched");
            var inspection = fixture.Engine.InspectAndrewUpdate(fixture.Source);
            var community = Path.Combine(alias, "Community");
            var result = fixture.Engine.InstallAndrewUpdateAsync(new AndrewUpdateRequest(community, inspection),
                AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
            True(result.Success && !result.RolledBack, "Store alias update must complete without discarding receipt verification.");
            True(File.ReadAllBytes(fixture.Source).SequenceEqual(File.ReadAllBytes(fixture.Target)), "Approved mission bytes were not installed.");
            True(InstallerEngine.TryValidateGeneratedLayout(fixture.Layout, out var reason), reason);
            Equal("keep untouched", File.ReadAllText(sentinel));
            var receipts = PackageIntegrityOverrides.Read(fixture.Engine.DataStorageRoot, community);
            var package = Path.GetFileName(fixture.Package);
            True(receipts.ContainsKey(package + "/layout.json") && receipts.ContainsKey(package + "/manifest.json"), "Updated package metadata receipts are missing.");
            True(receipts.ContainsKey(package + "/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"), "Cumulative JSON receipt is missing.");
            False(fixture.Engine.HasPendingTransactions, "A committed update left pending recovery.");
        }
        finally
        {
            // Delete only the fixture junctions, never their targets recursively.
            Directory.Delete(unavailable);
            Directory.Delete(alias);
        }
    }

    private static void LinkedPackageReceiptPaths()
    {
        var root = CreateTemporaryDirectory();
        string? alias = null;
        var links = new List<string>();
        try
        {
            var physicalCommunity = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(root, "ExternalPackage")).FullName;
            var layout = Path.Combine(outside, "layout.json");
            File.WriteAllText(layout, "{}");
            foreach (var name in new[] { "a-linked", "b-linked" })
            {
                var link = Path.Combine(physicalCommunity, name);
                CreateTestJunction(link, outside);
                links.Add(link);
            }
            alias = StoreCacheAlias(root);
            var community = Path.Combine(alias, "Community");
            var expected = PackageIntegrityOverrides.Describe(community, Path.Combine(community, "b-linked", "layout.json"), [1, 2]);
            Equal("b-linked/layout.json", expected.Path);
            // A physical-only path has two possible logical owners: never pick one by enumeration order.
            RejectReceiptPath(() => PackageIntegrityOverrides.Describe(community, layout, [1, 2]));
            Directory.Delete(links[0]); links.RemoveAt(0);
            Equal(expected, PackageIntegrityOverrides.Describe(community, layout, [1, 2]));
            var data = Path.Combine(root, "Data");
            var logicalLayout = Path.Combine(community, "b-linked", "layout.json");
            var logicalManifest = Path.Combine(community, "b-linked", "manifest.json");
            File.WriteAllText(logicalManifest, "{}");
            PackageIntegrityOverrides.Record(data, community, [logicalLayout, logicalManifest]);
            var original = PackageIntegrityOverrides.Read(data, community);
            True(original.ContainsKey(expected.Path), "Linked package was assigned another receipt key.");

            var log = new InstallerLog(root);
            var journal = Path.Combine(root, "interrupted");
            var tx = new InstallTransaction(community, journal, log, dataRoot: data);
            tx.WriteBytes(logicalLayout, [1, 2]);
            tx.Checkpoint = point =>
            {
                if (point == "before-commit") throw new OperationCanceledException();
            };
            try { tx.Commit(); throw new InvalidOperationException("Did not interrupt the transaction."); }
            catch (OperationCanceledException) { }
            False(PackageIntegrityOverrides.Read(data, community).ContainsKey(expected.Path), "The stale linked-package receipt survived reconciliation.");
            InstallTransaction.Recover(community, journal, () => { }, dataRoot: data);
            Equal("{}", File.ReadAllText(layout));
            Equal(original[expected.Path], PackageIntegrityOverrides.Read(data, community)[expected.Path]);

            var retry = new InstallTransaction(community, Path.Combine(root, "retry"), log, dataRoot: data);
            retry.WriteBytes(logicalLayout, [1, 2]);
            retry.WriteBytes(logicalManifest, File.ReadAllBytes(logicalManifest));
            retry.Commit();
            var remaining = PackageIntegrityOverrides.Read(data, community);
            False(remaining.ContainsKey(expected.Path), "The changed file still has the previous content's receipt.");
            Equal(original["b-linked/manifest.json"], remaining["b-linked/manifest.json"]);
        }
        finally
        {
            if (alias is not null && Directory.Exists(alias)) Directory.Delete(alias);
            foreach (var link in links) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }

    private static void MissionUpdateDoesNotMaintainUnrelatedPackages()
    {
        foreach (var encrypted in new[] { false, true })
        {
            using var f = new AuditFixture();
            var other = Directory.CreateDirectory(Path.Combine(f.Community, "bundle-voice-unrelated")).FullName;
            File.WriteAllText(Path.Combine(other, "manifest.json"), "{\"title\":\"Unrelated bundle voice\",\"total_package_size\":\"123\"}");
            File.WriteAllText(Path.Combine(other, "layout.json"), "{\"content\":[],\"user_metadata\":true}");
            File.WriteAllText(Path.Combine(other, "personal.txt"), "preserve every unrelated byte");
            if (encrypted) File.WriteAllText(Path.Combine(other, "content.fsarchive"), "protected fixture; never decrypt or read as an original");
            var original = Directory.GetFiles(other).ToDictionary(path => path, File.ReadAllBytes);
            var inspection = f.Engine.InspectAndrewUpdate(f.Source);
            var result = f.Engine.InstallAndrewUpdateAsync(new AndrewUpdateRequest(f.Community, inspection), AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
            True(result.Success && !result.RolledBack, "An unrelated package blocked the mission-only update");
            Equal(1, result.UpdatedLayouts);
            foreach (var (path, bytes) in original) True(bytes.SequenceEqual(File.ReadAllBytes(path)), "Mission update rewrote unrelated package metadata: " + path);
            True(File.ReadAllBytes(f.Source).SequenceEqual(File.ReadAllBytes(f.Target)), "Mission bytes were not updated");
            True(InstallerEngine.TryValidateGeneratedLayout(f.Layout, out var reason), reason);
            var receipts = PackageIntegrityOverrides.Read(f.Engine.DataStorageRoot, f.Community);
            False(receipts.Keys.Any(path => path.StartsWith("bundle-voice-unrelated/", StringComparison.OrdinalIgnoreCase)), "Unrelated metadata received new authorization receipts");
        }
    }

    private static void ManualCumulativeUpdatePreservesUnrelatedMetadata()
    {
        foreach (var mode in new[] { "ordinary", "locked", "protected" })
        foreach (var withArchive in new[] { false, true })
        {
            using var f = new AuditFixture();
            var other = Directory.CreateDirectory(Path.Combine(f.Community, "br-mission-dynamicobjectsample")).FullName;
            File.WriteAllText(Path.Combine(other, "manifest.json"), "{\"title\":\"French emergency vehicles\",\"total_package_size\":\"123\"}");
            File.WriteAllText(Path.Combine(other, "layout.json"), "{\"content\":[],\"user_metadata\":true}");
            AddMarker(other, "hpg-fr-crash-vtt-down");
            if (mode == "protected") File.WriteAllText(Path.Combine(other, "content.fsarchive"), "protected fixture; never decrypt");
            var original = Directory.EnumerateFiles(other, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var alias = StoreCacheAlias(f.Root);
            try
            {
                var community = Path.Combine(alias, "Community");
                var packages = Array.Empty<PackageScanResult>();
                if (withArchive)
                {
                    var archive = Path.Combine(f.Root, "IT Vehicles Action Pack.zip");
                    CreateZip(archive, CatalogArchiveFixture("IT_VEHICLES"));
                    packages = [ScanCatalogFixture(f.Engine, archive, "IT_VEHICLES")];
                }
                using (var locked = mode == "locked" ? new FileStream(Path.Combine(other, "layout.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                {
                    var update = f.Engine.InspectAndrewUpdate(f.Source);
                    var result = f.Engine.InstallAsync(new(SimulatorType.Msfs2024, community, packages, AllowMissingRequired: true,
                        CumulativeUpdate: update), AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
                    True(result.Success && !result.RolledBack, "Manual JSON update failed beside an unrelated " + mode + " package.");
                    Equal(withArchive ? 2 : 1, result.UpdatedLayouts);
                }
                True(File.ReadAllBytes(f.Source).SequenceEqual(File.ReadAllBytes(f.Target)), "Manual cumulative JSON bytes were not installed.");
                foreach (var pair in original) True(pair.Value.SequenceEqual(File.ReadAllBytes(pair.Key)), "Manual JSON install rewrote unrelated metadata: " + pair.Key);
                var receipts = PackageIntegrityOverrides.Read(f.Engine.DataStorageRoot, community);
                False(receipts.Keys.Any(key => key.StartsWith("br-mission-dynamicobjectsample/", StringComparison.OrdinalIgnoreCase)), "Unrelated manual-update metadata received a new receipt.");
                False(f.Engine.HasPendingTransactions, "Completed manual update left pending recovery.");
            }
            finally { Directory.Delete(alias); }
        }
    }

    private static void ManualCumulativeUpdateMetadataRollback()
    {
        using var f = new AuditFixture(); var before = f.Snapshot();
        using var engine = new InstallerEngine
        {
            DataStorageRoot = f.Engine.DataStorageRoot,
            TransactionCheckpoint = point =>
            {
                if (point == "written:hpg-airbus-h145-z-andrew-mission-pack/layout.json")
                    throw new IOException("required manual-update metadata failure");
            }
        };
        try
        {
            engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [], AllowMissingRequired: true,
                CumulativeUpdate: engine.InspectAndrewUpdate(f.Source)), AuditProgress, CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("Required metadata failure was ignored.");
        }
        catch (InstallerException error) when (error.Code == "INST-010")
        { Equal("required manual-update metadata failure", error.InnerException!.Message); }
        f.AssertSnapshot(before);
        False(engine.HasPendingTransactions, "Required metadata rollback left pending recovery.");
        Equal(0, PackageIntegrityOverrides.Read(engine.DataStorageRoot, f.Community).Count);
    }

    private static void MetadataReceiptPathGuards()
    {
        var root = CreateTemporaryDirectory();
        string? alias = null;
        string? nestedLink = null;
        try
        {
            var physicalCommunity = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(physicalCommunity, "pack")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(root, "Community-other")).FullName;
            var outsideLayout = Path.Combine(outside, "layout.json"); File.WriteAllText(outsideLayout, "user data");
            var layout = Path.Combine(package, "layout.json"); File.WriteAllText(layout, "{}");
            alias = StoreCacheAlias(root);
            var community = Path.Combine(alias, "Community");
            RejectReceiptPath(() => PackageIntegrityOverrides.Describe(community, outsideLayout, []));
            RejectReceiptPath(() => PackageIntegrityOverrides.Describe(community, Path.Combine(community, "..", "Community-other", "layout.json"), []));
            nestedLink = Path.Combine(package, "redirect"); CreateTestJunction(nestedLink, outside);
            RejectReceiptPath(() => PackageIntegrityOverrides.Describe(community, Path.Combine(community, "pack", "redirect", "layout.json"), []));
            var protectedPackage = Directory.CreateDirectory(Path.Combine(physicalCommunity, "protected-pack")).FullName;
            File.WriteAllText(Path.Combine(protectedPackage, "content.fsarchive"), "protected payload");
            var protectedLayout = Path.Combine(protectedPackage, "layout.json"); File.WriteAllText(protectedLayout, "{}");
            RejectReceiptPath(() => PackageIntegrityOverrides.Describe(community, Path.Combine(community, "protected-pack", "layout.json"), []));
            var data = Path.Combine(root, "Data");
            PackageIntegrityOverrides.Record(data, community, [Path.Combine(community, "pack", "layout.json")]);
            var receipts = Directory.GetFiles(Path.Combine(data, "PackageIntegrity"), "*.json").ToDictionary(path => path, File.ReadAllBytes);
            RejectReceiptPath(() => PackageIntegrityOverrides.Record(data, community, [layout, protectedLayout]));
            foreach (var pair in receipts) True(pair.Value.SequenceEqual(File.ReadAllBytes(pair.Key)), "Rejected receipt batch partially changed stored verification.");
            Equal("user data", File.ReadAllText(outsideLayout));
        }
        finally
        {
            if (alias is not null && Directory.Exists(alias)) Directory.Delete(alias);
            if (nestedLink is not null && Directory.Exists(nestedLink)) Directory.Delete(nestedLink);
            Directory.Delete(root, true);
        }
    }

    private static void RejectReceiptPath(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        throw new InvalidOperationException("An unowned or ambiguous receipt path was accepted.");
    }
}
