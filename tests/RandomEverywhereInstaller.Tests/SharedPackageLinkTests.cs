using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SharedPackageSupportedLinks()
    {
        var root = CreateTemporaryDirectory();
        var links = new List<string>();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(root, "external-package")).FullName;
            var logical = Path.Combine(community, SharedPackageProtection.PackageName);
            CreateTestJunction(logical, package); links.Add(logical);
            var alias = StoreCacheAlias(root); links.Add(alias);
            var storePackage = Path.Combine(alias, "Community", SharedPackageProtection.PackageName);
            const string original = "canonical fixture";
            object Fingerprint(string path) => new { path, size = Encoding.UTF8.GetByteCount(original), sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original))) };
            using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1, package = SharedPackageProtection.PackageName,
                canonicalFiles = new[] { Fingerprint("source.bin"), Fingerprint("missing.bin"), Fingerprint("nested/child.bin") },
                olderCounterparts = Array.Empty<object>()
            }));
            var policy = new SharedPackageProtection(json);
            File.WriteAllText(Path.Combine(package, "source.bin"), original);
            foreach (var selected in new[] { package, logical, storePackage })
            {
                var repairs = policy.InspectRepairs(selected);
                Equal(2, repairs.Count);
                True(repairs.All(r => r.PhysicalPackage == package), "Physical package identity not pinned");
                var stage = Path.Combine(root, "stage-" + Guid.NewGuid());
                policy.StageLocalRepairs(selected, stage, repairs);
                Equal(original, File.ReadAllText(Path.Combine(stage, "missing.bin")));
                False(File.Exists(Path.Combine(package, "missing.bin")), "Inspection/staging changed live package");
            }
            using (var engine = new InstallerEngine("RE-linked-shared-fixture"))
            {
                var inventory = engine.InspectCommunityPackages(Path.Combine(alias, "Community"), SimulatorType.Msfs2020);
                True(inventory.Count > 0, "Real inventory failed on supported package link");
            }
            var pinned = policy.InspectRepairs(logical);
            var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            var linkedStage = Path.Combine(root, "linked-stage");
            CreateTestJunction(linkedStage, other); links.Add(linkedStage);
            try { policy.StageLocalRepairs(logical, linkedStage, pinned); throw new InvalidOperationException("Linked staging root accepted"); }
            catch (PackagePathException) { }
            Equal(0, Directory.GetFiles(other).Length);
            Directory.Delete(linkedStage); links.Remove(linkedStage);
            Directory.Delete(logical); CreateTestJunction(logical, other);
            try { policy.StageLocalRepairs(logical, Path.Combine(root, "retarget-stage"), pinned); throw new InvalidOperationException("Retarget accepted"); }
            catch (PackagePathException error) { Equal(logical, error.PackagePath); }
            False(Directory.Exists(Path.Combine(root, "retarget-stage")), "Retarget wrote staged bytes");
            Directory.Delete(logical); CreateTestJunction(logical, package);
            var nested = Path.Combine(package, "nested");
            CreateTestJunction(nested, other); links.Add(nested);
            File.WriteAllText(Path.Combine(other, "child.bin"), "outside sentinel");
            try { policy.InspectRepairs(logical); throw new InvalidOperationException("Nested link accepted"); }
            catch (PackagePathException error) { Equal(nested, error.PackagePath); }
            Equal("outside sentinel", File.ReadAllText(Path.Combine(other, "child.bin")));
            Directory.Delete(nested); links.Remove(nested);
            var encryptedMarker = Path.Combine(package, "protected.fsarchive");
            File.WriteAllText(encryptedMarker, "fixture");
            try { policy.InspectRepairs(logical); throw new InvalidOperationException("Marketplace package accepted"); }
            catch (PackagePathException) { }
            File.Delete(encryptedMarker);
            var official = Directory.CreateDirectory(Path.Combine(root, "Official", "shared")).FullName;
            Directory.Delete(logical); CreateTestJunction(logical, official);
            try { policy.InspectRepairs(logical); throw new InvalidOperationException("Protected target accepted"); }
            catch (PackagePathException) { }
            Directory.Delete(logical); CreateTestJunction(logical, other);
            Directory.Delete(other, true);
            try { policy.InspectRepairs(logical); throw new InvalidOperationException("Broken target accepted"); }
            catch (PackagePathException) { }
            Equal(original, File.ReadAllText(Path.Combine(package, "source.bin")));
        }
        finally
        {
            foreach (var link in links.AsEnumerable().Reverse())
                if (new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }
}
