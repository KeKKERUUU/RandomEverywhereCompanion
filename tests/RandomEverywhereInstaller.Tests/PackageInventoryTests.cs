using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void AcceptedPackageVersionsHaveVisibleWarningState()
    {
        var (_, root, community, data, files) = VersionFixture();
        try
        {
            var inventory = new PackageFileInventory([new PackageInventoryVariant("FR_VEHICLES", "", files)]);
            using var engine = new InstallerEngine { FileInventories = inventory, DataStorageRoot = data };
            PackageScanResult Scan() => engine.InspectCommunityPackages(community, RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024)
                .Single(result => result.Definition.Id == "FR_VEHICLES");
            False(Scan().HasVerificationWarning, "Exact archive content must not warn.");
            True(RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Snapshot().Contains("[PERF] phase=inventory/package/FR_VEHICLES; elapsed_ms=", StringComparison.Ordinal), "Issue 90: every inspected package must leave its own timing row.");
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[11].Path), "newer content");
            var accepted = Scan();
            True(accepted.RequirementSatisfied && !accepted.HasVerificationWarning, "A newer or customized file is accepted without any message (owner rule 2026-10-31).");
            False(accepted.CanInstall, "An accepted different version must not trigger a downgrade install.");
            Equal("newer content", File.ReadAllText(PackageFileInventory.SafeFile(community, files[11].Path)));
            var kept = File.ReadAllBytes(PackageFileInventory.SafeFile(community, files[5].Path));
            File.Delete(PackageFileInventory.SafeFile(community, files[5].Path));
            var lacking = Scan();
            True(lacking.RequirementSatisfied && lacking.HasVerificationWarning, "An accepted version with a file missing keeps the short warning without blocking readiness.");
            File.WriteAllBytes(PackageFileInventory.SafeFile(community, files[5].Path), kept);
            PackageInstallReceipts.Record(data, community, "FR_VEHICLES", PackageFileInventory.HashTree("pack", Path.Combine(community, "pack")));
            False(Scan().HasVerificationWarning, "Exact installation receipt must certify the installed version.");
            File.Delete(PackageFileInventory.SafeFile(community, files[0].Path));
            False(Scan().RequirementSatisfied, "A missing required aircraft.cfg is not accepted by the warning policy.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static readonly string[] InventoryFixturePaths = ["fixture/manifest.json", "fixture/model.bin", "fixture/nested/texture.bin"];
    private static void FullPackageInventoryDetectsDamage()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-inventory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "community", "fixture"));
        try
        {
            var community = Path.Combine(root, "community");
            var data = Path.Combine(root, "data");
            var expected = InventoryFixturePaths
                .Select(path => new ExpectedPackageFile(path, 4, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("test")))))
                .ToArray();
            var inventory = new PackageFileInventory([new PackageInventoryVariant("FIXTURE", "", expected)]);
            foreach (var entry in expected)
            {
                var file = PackageFileInventory.SafeFile(community, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "test", new UTF8Encoding(false));
            }
            File.WriteAllText(Path.Combine(community, "fixture", "user-notes.txt"), "preserve me");
            True(inventory.Inspect("FIXTURE", community, data).Complete, "Complete inventory rejected.");
            using (var locked = new FileStream(Path.Combine(community, "fixture", "model.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var unreadable = inventory.Inspect("FIXTURE", community, data);
                True(!unreadable.Complete, "Unreadable expected file must not certify a complete package.");
                True(unreadable.Problems.Any(problem => problem.Contains("Not readable", StringComparison.Ordinal)), "Unreadable path must be reported.");
            }
            File.WriteAllText(Path.Combine(community, "fixture", "model.bin"), "fail", new UTF8Encoding(false));
            Equal(1, inventory.Inspect("FIXTURE", community, data).Changed);
            File.Delete(Path.Combine(community, "fixture", "nested", "texture.bin"));
            var damaged = inventory.Inspect("FIXTURE", community, data);
            Equal(1, damaged.Missing);
            Equal(3, damaged.Checked);
            True(!damaged.Complete, "Incomplete package accepted.");
            try
            {
                inventory.VerifyStaged("FIXTURE", "fixture", Path.Combine(community, "fixture"), new Dictionary<string, long> { ["manifest.json"] = 4, ["model.bin"] = 4, ["nested/texture.bin"] = 4 });
                throw new InvalidOperationException("Damaged staged package accepted.");
            }
            catch (InvalidDataException error)
            {
                True(error.Message.Contains("texture.bin", StringComparison.Ordinal), "Missing file not named.");
                
            }
            Equal("preserve me", File.ReadAllText(Path.Combine(community, "fixture", "user-notes.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static string VersionText(int i) => "v1-" + (i >= 10 ? "ab" : "a") + i;

    private static (PackageFileInventory Inventory, string Root, string Community, string Data, ExpectedPackageFile[] Files) VersionFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-version-" + Guid.NewGuid().ToString("N"));
        var community = Path.Combine(root, "community");
        var files = Enumerable.Range(0, 40).Select(i =>
        {
            var path = i == 0 ? "pack/SimObjects/Airplanes/Key/aircraft.cfg" : $"pack/data/file{i}.bin";
            var text = VersionText(i);
            var disk = PackageFileInventory.SafeFile(community, path);
            Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
            File.WriteAllText(disk, text, new UTF8Encoding(false));
            return new ExpectedPackageFile(path, Encoding.UTF8.GetByteCount(text), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        }).ToArray();
        return (new PackageFileInventory([new PackageInventoryVariant("VERSIONED", "", files)]), root, community, Path.Combine(root, "data"), files);
    }

    // Andrewww's rule: an update of any pack must never read as damage and never be repaired back.
    private static void NewerPackageVersionIsNotDamage()
    {
        var (inventory, root, community, data, files) = VersionFixture();
        try
        {
            Equal(IntegrityVerdict.Exact, inventory.Inspect("VERSIONED", community, data).Verdict);
            // The author publishes a new version: five files changed, one removed, one added.
            for (var i = 11; i < 16; i++) File.WriteAllText(PackageFileInventory.SafeFile(community, files[i].Path), "newer version content");
            File.Delete(PackageFileInventory.SafeFile(community, files[20].Path));
            File.WriteAllText(Path.Combine(community, "pack", "data", "added-in-new-version.bin"), "new");
            var report = inventory.Inspect("VERSIONED", community, data);
            Equal(IntegrityVerdict.DifferentVersion, report.Verdict);
            True(report.Complete, "A different version must not block or be reported as incomplete.");
        }
        finally { Directory.Delete(root, true); }
    }

    // Real case: the installed mission pack has 364 files, the known inventory 320; the changelog was renamed.
    private static void NewerVersionThatOnlyAddsAndRenamesIsNotADeletion()
    {
        var (inventory, root, community, data, files) = VersionFixture();
        try
        {
            File.Delete(PackageFileInventory.SafeFile(community, files[20].Path));
            Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            File.WriteAllText(Path.Combine(community, "pack", "data", "file20-renamed-in-new-version.bin"), "same content, new name");
            Equal(IntegrityVerdict.DifferentVersion, inventory.Inspect("VERSIONED", community, data).Verdict);
        }
        finally { Directory.Delete(root, true); }
    }

    // User report 2026-11-01: the Italian pack read "different or unknown version" because its root SoundMappings.xml now lives in the Sound folder.
    private static void MovedOrMissingSoundMappingsIsNeverAWarning()
    {
        var (_, root, community, data, files) = VersionFixture();
        try
        {
            var withMapping = files.Append(new ExpectedPackageFile("pack/SoundMappings.xml", 100, new string('A', 64))).ToArray();
            var inventory = new PackageFileInventory([new PackageInventoryVariant("VERSIONED", "", withMapping)]);
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[11].Path), "newer wav", new UTF8Encoding(false));
            var report = inventory.Inspect("VERSIONED", community, data);
            Equal(0, report.Missing);
            True(report.Complete, "A relocated mapping file must not make the package incomplete.");
            False(report.Verdict == IntegrityVerdict.DifferentVersion && report.Missing > 0, "No verification warning for a missing mapping file.");
        }
        finally { Directory.Delete(root, true); }
    }

    // C01 & C04: Historical file timestamps are never evidence that a package is old.
    // Outdated is inferred ONLY from an exact older known version fingerprint or older install receipt.
    private static void HistoricalTimestampsDoNotInferOutdated()
    {
        var (_, root, community, data, files) = VersionFixture();
        try
        {
            var inventory = new PackageFileInventory([new PackageInventoryVariant("VERSIONED", "CURRENT_HASH", files, DateTime.UtcNow.AddDays(-10), "1.1", IsCurrent: true)]);
            var path = PackageFileInventory.SafeFile(community, files[11].Path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-100));
            var exact = inventory.Inspect("VERSIONED", community, data);
            False(exact.Outdated, "Exact current files with historical write times must not read as outdated.");
            Equal(IntegrityVerdict.Exact, exact.Verdict);

            // Differing file with historical timestamp: classified as DifferentVersion, NEVER Outdated.
            File.WriteAllText(path, "customized wav", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-200));
            var customized = inventory.Inspect("VERSIONED", community, data);
            False(customized.Outdated, "Customized files with historical write times must be DifferentVersion, not Outdated.");
            Equal(IntegrityVerdict.DifferentVersion, customized.Verdict);
        }
        finally { Directory.Delete(root, true); }
    }

    // C04: State-transition matrix: exact current is up-to-date, exact older known is update available, unknown is accepted DifferentVersion.
    private static void StateTransitionMatrixVerification()
    {
        var (_, root, community, data, files) = VersionFixture();
        try
        {
            var olderFiles = files.Select(f => f.Path == files[11].Path ? f with { Sha256 = new string('F', 64) } : f).ToArray();
            var variantCurrent = new PackageInventoryVariant("VERSIONED", "NEW_HASH", files, DateTime.UtcNow, "1.1", IsCurrent: true);
            var variantOlder = new PackageInventoryVariant("VERSIONED", "OLD_HASH", olderFiles, DateTime.UtcNow.AddDays(-30), "1.0", IsCurrent: false);
            var inventory = new PackageFileInventory([variantCurrent, variantOlder]);

            // 1. Current files on disk -> Exact, Outdated: false
            var currentReport = inventory.Inspect("VERSIONED", community, data);
            Equal(IntegrityVerdict.Exact, currentReport.Verdict);
            False(currentReport.Outdated, "Current version is not outdated.");

            // 2. Older files on disk -> Exact, Outdated: true
            var path11 = PackageFileInventory.SafeFile(community, files[11].Path);
            File.WriteAllText(path11, "old-bytes", new UTF8Encoding(false));
            PackageFileHashCache.Clear();
            var olderReport = inventory.Inspect("VERSIONED", community, data);
            // If hash doesn't match 'F'*64 yet, it's DifferentVersion:
            Equal(IntegrityVerdict.DifferentVersion, olderReport.Verdict);
            False(olderReport.Outdated, "Different unknown files are not outdated.");

            // Now make file11 match older variant hash exactly:
            using (var s = new FileStream(path11, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s));
                var matchedOlder = olderFiles.Select(f => f.Path == files[11].Path ? f with { Sha256 = actualHash, Size = s.Length } : f).ToArray();
                var matchedInventory = new PackageFileInventory([variantCurrent, variantOlder with { Files = matchedOlder }]);
                var exactOlderReport = matchedInventory.Inspect("VERSIONED", community, data);
                Equal(IntegrityVerdict.Exact, exactOlderReport.Verdict);
                True(exactOlderReport.Outdated, "Exact older known variant must read as Outdated.");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    // C06: Shared overlay roots (e.g. 68ponygt-actionpack-std-objects) do not trigger false update or differing warnings on country packs.
    private static void SharedOverlayDoesNotCreateFalseWarning()
    {
        var root = Path.Combine(Path.GetTempPath(), "test-overlay-" + Guid.NewGuid().ToString("N"));
        var community = Path.Combine(root, "Community");
        var data = Path.Combine(root, "Data");
        Directory.CreateDirectory(community); Directory.CreateDirectory(data);
        try
        {
            var itFiles = new[]
            {
                new ExpectedPackageFile("68ponygt-actionpack-vehicles-it-lp/manifest.json", 10, new string('1', 64)),
                new ExpectedPackageFile("68ponygt-actionpack-vehicles-it-lp/vehicle.cfg", 20, new string('2', 64)),
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/manifest.json", 30, new string('3', 64)),
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/shared.bin", 40, new string('4', 64))
            };
            var hemsFiles = new[]
            {
                new ExpectedPackageFile("68ponygt-actionpack-hems-characters/manifest.json", 10, new string('A', 64)),
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/manifest.json", 30, new string('B', 64)), // Updated by HEMS
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/shared.bin", 40, new string('C', 64))
            };

            var itVariant = new PackageInventoryVariant("IT_VEHICLES", "IT_ZIP", itFiles, DateTime.UtcNow, "1.1", IsCurrent: true);
            var hemsVariant = new PackageInventoryVariant("H145_HEMS_OBJECTS", "HEMS_ZIP", hemsFiles, DateTime.UtcNow, "1.1", IsCurrent: true);
            var inventory = new PackageFileInventory([itVariant, hemsVariant]);

            // Install IT vehicles owned files
            foreach (var file in itFiles.Where(f => !f.Path.StartsWith("68ponygt-actionpack-std-objects/", StringComparison.OrdinalIgnoreCase)))
            {
                var full = PackageFileInventory.SafeFile(community, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, new byte[file.Size]);
                // Compute hash and populate hash cache
                var hash = PackageFileHashCache.GetOrComputeHash(full);
            }

            // std-objects has files overwritten by HEMS
            foreach (var file in hemsFiles.Where(f => f.Path.StartsWith("68ponygt-actionpack-std-objects/", StringComparison.OrdinalIgnoreCase)))
            {
                var full = PackageFileInventory.SafeFile(community, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, new byte[file.Size]);
            }

            // Matching hashes for IT vehicles owned files
            var itVehiclesManifest = PackageFileInventory.SafeFile(community, "68ponygt-actionpack-vehicles-it-lp/manifest.json");
            var itVehiclesCfg = PackageFileInventory.SafeFile(community, "68ponygt-actionpack-vehicles-it-lp/vehicle.cfg");
            var manifestHash = PackageFileHashCache.GetOrComputeHash(itVehiclesManifest);
            var cfgHash = PackageFileHashCache.GetOrComputeHash(itVehiclesCfg);

            var exactItVariant = new PackageInventoryVariant("IT_VEHICLES", "IT_ZIP", new[]
            {
                new ExpectedPackageFile("68ponygt-actionpack-vehicles-it-lp/manifest.json", 10, manifestHash),
                new ExpectedPackageFile("68ponygt-actionpack-vehicles-it-lp/vehicle.cfg", 20, cfgHash),
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/manifest.json", 30, new string('3', 64)),
                new ExpectedPackageFile("68ponygt-actionpack-std-objects/shared.bin", 40, new string('4', 64))
            }, DateTime.UtcNow, "1.1", IsCurrent: true);

            var testInv = new PackageFileInventory([exactItVariant, hemsVariant]);
            var report = testInv.Inspect("IT_VEHICLES", community, data);
            Equal(IntegrityVerdict.Exact, report.Verdict);
            False(report.Outdated, "Overwritten std-objects must not make IT_VEHICLES outdated or different.");
        }
        finally { Directory.Delete(root, true); }
    }

    // C05: Receipts persist and recover verified archive SHA-256 and version.
    private static void ReceiptsPersistArchiveHashAndVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "test-receipts-" + Guid.NewGuid().ToString("N"));
        var community = Path.Combine(root, "Community");
        var data = Path.Combine(root, "Data");
        Directory.CreateDirectory(community); Directory.CreateDirectory(data);
        try
        {
            var files = new[] { new ExpectedPackageFile("pack/data.bin", 10, new string('E', 64)) };
            PackageInstallReceipts.Record(data, community, "TEST_PKG", files, archiveHash: "ARCHIVE_HASH_123", version: "2.5");
            var read = PackageInstallReceipts.Read(data, community);
            True(read.ContainsKey("TEST_PKG"), "Receipt must contain recorded package.");
            var entry = read["TEST_PKG"];
            Equal("ARCHIVE_HASH_123", entry.ArchiveHash);
            Equal("2.5", entry.Version);
            Equal(1, entry.Count);
            Equal("pack/data.bin", entry[0].Path);
        }
        finally { Directory.Delete(root, true); }
    }

    // C09: PackageFileHashCache avoids recomputing hashes unless size or timestamp changes.
    private static void HashCacheInvalidatesOnModification()
    {
        var root = Path.Combine(Path.GetTempPath(), "test-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            PackageFileHashCache.Clear();
            var file = Path.Combine(root, "sample.bin");
            File.WriteAllText(file, "initial content");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
            var hash1 = PackageFileHashCache.GetOrComputeHash(file);
            Equal(hash1, PackageFileHashCache.GetOrComputeHash(file));

            // Content change + write time update
            File.WriteAllText(file, "modified content updated");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
            var hash2 = PackageFileHashCache.GetOrComputeHash(file);
            True(hash1 != hash2, "Modified file must produce updated hash.");
        }
        finally { Directory.Delete(root, true); }
    }

    // User rule 2026-11-01: a downloaded archive newer than the installed pack is an update; the same or an older one is not.
    private static void ArchiveJudgmentOfInstalledPackage()
    {
        PackageIntegrityReport Report(IntegrityVerdict verdict, bool outdated = false, string hash = "OLD", DateTime? date = null) =>
            new(true, 10, 0, 1, [], ["pack"], verdict, outdated, hash, date);
        var knownNew = new PackageInventoryVariant("VERSIONED", "NEW", [], new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));
        Equal(ArchiveUpdateVerdict.NotInstalled, InstallerEngine.JudgeArchive(new(false, 0, 0, 0, [], []), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Update, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.DifferentVersion, outdated: true), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Update, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.Incomplete), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Current, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.Exact, hash: "NEW"), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Update, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.Exact, date: new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Older, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.Exact, date: new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)), "NEW", null, knownNew).Item1);
        Equal(ArchiveUpdateVerdict.Update, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.ReceiptExact), "UNKNOWN", null, null).Item1);
        Equal(ArchiveUpdateVerdict.Current, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.ReceiptExact), "UNKNOWN", "UNKNOWN", null).Item1);
        // Installed by hand, by another tool or by an older app: no receipt, no known inventory. Identical bytes are still current; different bytes are still an update.
        Equal(ArchiveUpdateVerdict.Current, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.DifferentVersion), "UNKNOWN", null, null, () => true).Item1);
        Equal(ArchiveUpdateVerdict.Current, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.DifferentVersion, outdated: true), "NEW", null, knownNew, () => true).Item1);
        Equal(ArchiveUpdateVerdict.Update, InstallerEngine.JudgeArchive(Report(IntegrityVerdict.DifferentVersion), "UNKNOWN", null, null, () => false).Item1);
    }

    // User report 2026-10-31: the German pack was deleted entirely, a leftover folder remained, and the list said "incomplete".
    private static void PackWithNoFileOnDiskIsNotInstalledNotDamaged()
    {
        var (inventory, root, community, data, files) = VersionFixture();
        try
        {
            foreach (var file in files) File.Delete(PackageFileInventory.SafeFile(community, file.Path));
            True(Directory.Exists(Path.Combine(community, "pack")), "The fixture keeps the folder, as a leftover would");
            var report = inventory.Inspect("VERSIONED", community, data);
            Equal(IntegrityVerdict.NotPresent, report.Verdict);
            False(report.Present, "A package with none of its files is not installed.");
        }
        finally { Directory.Delete(root, true); }
    }
    private static void MissingMissionFileOrEmptyFileIsDamage()
    {
        var (inventory, root, community, data, files) = VersionFixture();
        try
        {
            // One file out of forty is only 2.5%, but the aircraft.cfg the mission reads is gone.
            File.Delete(PackageFileInventory.SafeFile(community, files[0].Path));
            Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[0].Path), VersionText(0), new UTF8Encoding(false));
            Equal(IntegrityVerdict.Exact, inventory.Inspect("VERSIONED", community, data).Verdict);
            // Emptied by an interrupted copy.
            File.WriteAllBytes(PackageFileInventory.SafeFile(community, files[5].Path), []);
            Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[5].Path), VersionText(5), new UTF8Encoding(false));
            // Deletion alone, nothing else changed, is damage; so is a large missing share.
            File.Delete(PackageFileInventory.SafeFile(community, files[30].Path));
            Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[30].Path), VersionText(30), new UTF8Encoding(false));
            foreach (var file in files.Skip(25)) File.Delete(PackageFileInventory.SafeFile(community, file.Path));
            var report = inventory.Inspect("VERSIONED", community, data);
            Equal(IntegrityVerdict.Incomplete, report.Verdict);
            Equal(15, report.Missing);
            False(report.Complete, "A mostly empty package must not count as installed.");
        }
        finally { Directory.Delete(root, true); }
    }

    // The receipt records what the app installed, so a package no inventory knows is still checked file by file.
    private static void InstalledReceiptCatchesCorruptionOfUnknownVersions()
    {
        var (_, root, community, data, files) = VersionFixture();
        try
        {
            var inventory = new PackageFileInventory([]);
            PackageInstallReceipts.Record(data, community, "VERSIONED", files);
            Equal(IntegrityVerdict.ReceiptExact, inventory.Inspect("VERSIONED", community, data).Verdict);
            var locks = new List<FileStream>();
            try
            {
                foreach (var file in files.Skip(1).Take(12))
                    locks.Add(new FileStream(PackageFileInventory.SafeFile(community, file.Path), FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            }
            finally { foreach (var locked in locks) locked.Dispose(); }
            // Same size, different bytes: only a hash can see it.
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[12].Path), "v1-xx12", new UTF8Encoding(false));
            Equal(IntegrityVerdict.Incomplete, inventory.Inspect("VERSIONED", community, data).Verdict);
            File.WriteAllText(PackageFileInventory.SafeFile(community, files[12].Path), VersionText(12), new UTF8Encoding(false));
            // The simulator rewrites layout.json by design; that is never a package problem.
            File.WriteAllText(Path.Combine(community, "pack", "layout.json"), "{}");
            Equal(IntegrityVerdict.ReceiptExact, inventory.Inspect("VERSIONED", community, data).Verdict);
            // A pack replaced wholesale by a newer one is a different version, not damage.
            foreach (var file in files.Skip(1)) File.WriteAllText(PackageFileInventory.SafeFile(community, file.Path), "replaced by a newer pack");
            Equal(IntegrityVerdict.DifferentVersion, inventory.Inspect("VERSIONED", community, data).Verdict);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void StagedVerificationChecksEveryArchiveFileWhateverTheVersion()
    {
        var (inventory, root, _, _, files) = VersionFixture();
        try
        {
            var staged = Path.Combine(root, "staged");
            var archiveFiles = new Dictionary<string, long>();
            foreach (var file in files)
            {
                var relative = file.Path["pack/".Length..];
                var path = PackageFileInventory.SafeFile(staged, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "an unknown newer version");
                archiveFiles[relative] = new FileInfo(path).Length;
            }
            var verified = inventory.VerifyStaged("VERSIONED", "pack", staged, archiveFiles);
            False(verified.KnownVersion, "Unknown content must be accepted but not labelled as a known version.");
            Equal(40, verified.Files.Count);
            File.Delete(PackageFileInventory.SafeFile(staged, "data/file7.bin"));
            try { inventory.VerifyStaged("VERSIONED", "pack", staged, archiveFiles); throw new InvalidOperationException("A file missing from the extraction was accepted."); }
            catch (InvalidDataException error) { True(error.Message.Contains("file7.bin", StringComparison.Ordinal), "Missing file not named."); }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void SuppliedPackageInventoriesLoad()
    {
        var inventory = PackageFileInventory.Default;
        // 14 embedded variants plus the supplemental IT v1.1 that the archive scan must know (it ships the shared std-objects root).
        Equal(16, inventory.Variants.Count);
        foreach (var definition in PackageCatalog.All)
            True(inventory.Variants.Any(variant => variant.Id == definition.Id), "Missing inventory mapping: " + definition.Id);
        var hems = inventory.Variants.Single(variant => variant.Id == "30WEST_HEMS");
        Equal(1368, hems.Files.Count);
        True(hems.Files.Any(file => file.Path.Contains("Organcooler", StringComparison.OrdinalIgnoreCase) && file.Size == 3181), "Organcooler expected file missing.");
        True(inventory.Variants.Single(variant => variant.Id == "FR_VEHICLES").Files
            .Any(file => file.Path.Contains("/ArchiveDocuments/", StringComparison.Ordinal)), "Archive documentation was dropped.");
    }
}

