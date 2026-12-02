using System.Text;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Integration owner: call once from Main. No registration changes in this helper slice.
    internal static int RunArchiveContractTests()
    {
        var before = Failures.Count;
        foreach (var variant in PackageFileInventory.Default.Variants)
            Run("Archive ownership accepts original multi-root inventory " + variant.Id + " " + variant.ArchiveHash[..8],
                () => ArchiveOriginalInventoryDestinations(variant));
        Run("Archive ownership rejects mislabeled and mixed unauthorized roots", ArchiveRejectsMislabeledRoots);
        Run("Archive ownership retains intended overlays but requires the selected package", ArchiveIntentionalOverlays);
        Run("Archive ownership rejects hidden nested packages and duplicate destinations", ArchiveRejectsHiddenRoots);
        Run("Archive ownership accepts rootless content without trusting its filename", ArchiveRootlessIdentity);
        Run("Archive ownership accepts identified rootless overlays without metadata", ArchiveRootlessOverlayIdentity);
        Run("Archive ownership checks every nested content family and duplicate path", ArchiveNestedContentFamilies);
        Run("Archive ownership preserves source casing and canonicalizes destination casing", ArchiveCanonicalDestinationCasing);
        Run("Archive ownership permits newer content without accepting a foreign destination", ArchiveNewVersionPolicy);
        Run("Several archives of one package: the most recently saved file is used (issue 66 C04)", ArchiveMostRecentOfSeveralIsUsed);
        RunWindows("An add-on that ships files of the shared HEMS package installs and leaves them untouched (issue 66 C03)", AddOnWithSharedObjectsLeavesThemUntouched);
        RunWindows("Packages installed in sequence keep the HEMS shared objects, and the update judgment follows the critical files (issue 92 C01)", PackagesInSequenceKeepSharedObjectsAndJudgeByCriticalFiles);
        foreach (var stable in new[] { false, true })
        {
            Run($"Reviewed bytes reject same-size changes stable={stable}", () => ArchiveSameSizeChange(stable));
            RunWindows($"Reviewed bytes snapshot survives original replacement stable={stable}", () => ArchiveSnapshotExactBytes(stable), "Requires Windows file sharing and replacement semantics; runs in Windows CI.");
            Run($"Reviewed bytes reject forged inspection stable={stable}", () => ArchiveRejectsUnreviewed(stable));
            RunWindows($"Engine rejects changed reviewed bytes before any package write stable={stable}", () => ArchiveEngineRejectsChangedBytes(stable));
        }
        Run("Reviewed bytes bind mutable roots as well as source bytes", ArchiveReviewBindsRoots);
        Run("Reviewed bytes freeze simulator eligibility and ignore set enumeration order", ArchiveReviewBindsSimulatorSet);
        Run("Reviewed bytes cancellation and missing input preserve user files", ArchiveReviewFailureCleanup);
        RunWindows("Reviewed byte lease denies concurrent Windows writers", ArchiveReviewBlocksWriter, "Requires Windows file sharing semantics; runs in Windows CI.");
        Run("Reviewed snapshots are readable by the production archive extractor", ArchiveSnapshotExtractorCompatibility);
        Run("Cancellation during review cannot publish approval", ArchiveReviewCancellationBeforeBind);
        foreach (var failure in Failures.Skip(before)) Console.WriteLine(failure);
        return Failures.Count - before;
    }

    private static void ArchiveOriginalInventoryDestinations(PackageInventoryVariant variant)
    {
        var files = variant.Files.Select(file => file.ArchivePath!).ToArray();
        var roots = files.Where(file => file.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            .Select(file => file[..^"/manifest.json".Length]).Select(path => new DetectedPackageRoot(path, path.Split('/')[^1])).ToArray();
        var result = PackageDestinationPolicy.Validate(variant.Id, roots, files, PackageFileInventory.Default);
        Equal(roots.Length, result.Count);
        True(roots.All(root => result.Contains(root)), "An authoritative original destination changed.");
    }

    private static void ArchiveRejectsMislabeledRoots()
    {
        using var fixture = new ArchiveContractFixture();
        var files = ArchiveMinimumFiles("FR_VEHICLES");
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, files.ToDictionary(file => file, _ => "valid new content"));
        Equal(1, PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source).Count);
        RejectArchiveContract(() => PackageDestinationPolicy.Inspect("DE_VEHICLES", fixture.Source), "ARCHIVE-015");
        foreach (var foreign in new[] { "innocent-addon", "hpg-airbus-h145", "hpg-airbus-h145-ap" })
        {
            File.Delete(fixture.Source);
            var mixed = files.Concat([foreign + "/manifest.json", foreign + "/layout.json", foreign + "/SimObjects/foreign/model.cfg"]);
            CreateZip(fixture.Source, mixed.ToDictionary(file => file, _ => "foreign"));
            RejectArchiveContract(() => PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source), "ARCHIVE-015");
        }
        // A recognized folder name and metadata alone are not package evidence.
        var fr = ArchiveKnownRoot("FR_VEHICLES");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(fr, fr)],
            [fr + "/manifest.json", fr + "/layout.json"], PackageFileInventory.Default), "ARCHIVE-015");
        var metadataOnly = PackageFileInventory.Default.Variants.First(variant => variant.Id == "FR_VEHICLES").Files
            .Select(file => file.Path).Where(path => path.Contains("/ContentInfo/", StringComparison.OrdinalIgnoreCase)).ToArray();
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(fr, fr)], metadataOnly,
            PackageFileInventory.Default), "ARCHIVE-015");
    }

    private static void ArchiveIntentionalOverlays()
    {
        var files = ArchiveMinimumFiles("DE_VEHICLES");
        var primary = ArchiveKnownRoot("DE_VEHICLES");
        var shared = "68ponygt-actionpack-std-objects";
        var sharedFile = PackageFileInventory.Default.Variants.First(variant => variant.Id == "DE_VEHICLES").Files
            .First(file => file.Path.StartsWith(shared + "/SimObjects/", StringComparison.OrdinalIgnoreCase)).Path;
        var result = PackageDestinationPolicy.Validate("DE_VEHICLES", [new(primary, primary)],
            files.Append(sharedFile).ToArray(), PackageFileInventory.Default);
        Equal(2, result.Count);
        True(result.Any(root => root.FolderName == shared), "Intentional shared overlay was discarded.");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("DE_VEHICLES", [new(shared, shared)],
            [sharedFile], PackageFileInventory.Default), "ARCHIVE-015");
        var unknownOverlay = "unrelated/SimObjects/surprise/aircraft.cfg";
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("DE_VEHICLES", [new(primary, primary)],
            files.Append(unknownOverlay).ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
        // A known overlay for another catalog package is not an implied universal allowlist.
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES",
            [new(ArchiveKnownRoot("FR_VEHICLES"), ArchiveKnownRoot("FR_VEHICLES"))],
            ArchiveMinimumFiles("FR_VEHICLES").Append(sharedFile).ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("H145_HEMS_OBJECTS", [new(shared, shared)],
            [sharedFile], PackageFileInventory.Default), "ARCHIVE-015");
    }

    private static void ArchiveRejectsHiddenRoots()
    {
        var root = ArchiveKnownRoot("FR_VEHICLES");
        var files = ArchiveMinimumFiles("FR_VEHICLES");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(root, root)],
            files.Concat([root + "/foreign/manifest.json", root + "/foreign/layout.json"]).ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(root, root)],
            files.Append(root + "/foreign/SimObjects/airplanes/model.cfg").ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
        var duplicated = files.Select(file => "one/" + file).Concat(files.Select(file => "two/" + file)).ToArray();
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new("one/" + root, root), new("two/" + root, root)],
            duplicated, PackageFileInventory.Default), "ARCHIVE-015");
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("NOT_A_PACKAGE", [new(root, root)], files, PackageFileInventory.Default), "ARCHIVE-015");
    }

    private static void ArchiveRootlessIdentity()
    {
        using var fixture = new ArchiveContractFixture();
        var root = ArchiveKnownRoot("FR_VEHICLES");
        var files = ArchiveMinimumFiles("FR_VEHICLES").Select(file => file[(root.Length + 1)..]);
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, files.ToDictionary(file => file, _ => "updated"));
        var resolved = PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source);
        Equal(1, resolved.Count); Equal(root, resolved[0].FolderName); Equal("", resolved[0].RelativePath);
        var mission = "hpg-airbus-h145-z-andrew-mission-pack";
        var aliased = new[] { "renamed/manifest.json", "renamed/layout.json", "renamed/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json" };
        var stable = PackageDestinationPolicy.Validate("ANDREW_MISSION_PACK", [new("renamed", "renamed")], aliased, PackageFileInventory.Default);
        Equal(mission, stable.Single().FolderName);
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("ANDREW_MISSION_PACK", [new("renamed", "renamed"), new("foreign", "foreign")],
            aliased.Concat(["foreign/manifest.json", "foreign/layout.json", "foreign/file.bin"]).ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
    }

    private static void ArchiveNewVersionPolicy()
    {
        using var fixture = new ArchiveContractFixture();
        var root = ArchiveKnownRoot("FR_VEHICLES");
        var files = ArchiveMinimumFiles("FR_VEHICLES").Concat([root + "/new-version/extra.bin", "README.txt"]);
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, files.ToDictionary(file => file, _ => "different version, deliberately not an inventory hash"));
        Equal(root, PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source).Single().FolderName);
        // Ownership and completeness are independent; do not replace Andrew's accepted-with-warning policy.
        Equal(IntegrityVerdict.DifferentVersion, PackageFileInventory.Classify(100, 1, 10, false));
    }

    private static void ArchiveRootlessOverlayIdentity()
    {
        using var fixture = new ArchiveContractFixture();
        var root = ArchiveKnownRoot("FR_VEHICLES");
        var files = ArchiveMinimumFiles("FR_VEHICLES").Where(file => !file.EndsWith("/manifest.json", StringComparison.Ordinal) &&
            !file.EndsWith("/layout.json", StringComparison.Ordinal)).Select(file => file[(root.Length + 1)..]).ToArray();
        foreach (var withMultipleDirectories in new[] { false, true })
        {
            File.Delete(fixture.Source);
            var contents = withMultipleDirectories ? files.Concat(["effects/new-effect.fx", "README.txt"]) : files;
            CreateZip(fixture.Source, contents.ToDictionary(file => file, _ => "valid new content"));
            var resolved = PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source);
            Equal(1, resolved.Count); Equal(root, resolved[0].FolderName); Equal("", resolved[0].RelativePath);
            RejectArchiveContract(() => PackageDestinationPolicy.Inspect("DE_VEHICLES", fixture.Source), "ARCHIVE-015");
        }
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, files.Concat(["foreign/manifest.json", "foreign/layout.json", "foreign/unrelated.bin"])
            .ToDictionary(file => file, _ => "do not ignore the foreign package"));
        RejectArchiveContract(() => PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source), "ARCHIVE-015");
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, new Dictionary<string, string>
        {
            ["hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"] = "mission marker",
            ["effects/test.fx"] = "new mission content"
        });
        var mission = PackageDestinationPolicy.Inspect("ANDREW_MISSION_PACK", fixture.Source).Single();
        Equal("", mission.RelativePath); Equal("hpg-airbus-h145-z-andrew-mission-pack", mission.FolderName);
    }

    private static void ArchiveNestedContentFamilies()
    {
        var root = ArchiveKnownRoot("FR_VEHICLES");
        var files = ArchiveMinimumFiles("FR_VEHICLES");
        foreach (var family in new[] { "effects", "sound", "soundai", "materialLibs", "ModelBehaviorDefs", "missions", "MarketplaceData", "Services", "Weather" })
            RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(root, root)],
                files.Append(root + "/foreign/" + family + "/payload.bin").ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
        // A sound/effects subdirectory *inside* SimObjects is ordinary content, not a nested package.
        Equal(1, PackageDestinationPolicy.Validate("FR_VEHICLES", [new(root, root)],
            files.Concat([root + "/SimObjects/vehicles/new/sound/alert.wav", root + "/SimObjects/vehicles/new/effects/test.fx"]).ToArray(),
            PackageFileInventory.Default).Count);
        RejectArchiveContract(() => PackageDestinationPolicy.Validate("FR_VEHICLES", [new(root, root)],
            files.Append(files[0].ToUpperInvariant()).ToArray(), PackageFileInventory.Default), "ARCHIVE-015");
    }

    private static void ArchiveCanonicalDestinationCasing()
    {
        using var fixture = new ArchiveContractFixture();
        File.Delete(fixture.Source);
        var entries = CatalogArchiveFixture("ANDREW_MISSION_PACK").ToDictionary(pair => pair.Key.ToUpperInvariant(), pair => pair.Value);
        CreateZip(fixture.Source, entries);
        using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(fixture.Root, "app-data") };
        var update = engine.InspectAndrewUpdate(fixture.Source);
        Equal(AndrewUpdateKind.Stable, update.Kind);
        Equal("hpg-airbus-h145-z-andrew-mission-pack", update.StablePackageRoot!.FolderName);
        Equal("HPG-AIRBUS-H145-Z-ANDREW-MISSION-PACK", update.StablePackageRoot.RelativePath);
    }

    private static void ArchiveEngineRejectsChangedBytes(bool stable)
    {
        using var fixture = new ArchiveContractFixture();
        var community = CreateAndrewTestCommunity(fixture.Root);
        var before = Directory.GetFiles(community, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
        var archivePath = Path.Combine(fixture.Root, stable ? "mission-stable.zip" : "Pack vehicles FR reviewed.zip");
        CreateZip(archivePath, CatalogArchiveFixture(stable ? "ANDREW_MISSION_PACK" : "FR_VEHICLES"));
        using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(fixture.Root, "app-data") };
        var update = stable ? engine.InspectAndrewUpdate(archivePath) : null;
        var package = stable ? null : ScanCatalogFixture(engine, archivePath, "FR_VEHICLES");
        var timestamp = File.GetLastWriteTimeUtc(archivePath);
        var bytes = File.ReadAllBytes(archivePath);
        bytes[10] ^= 1; // ZIP local DOS timestamp: different bytes, same length, still a readable archive.
        File.WriteAllBytes(archivePath, bytes);
        File.SetLastWriteTimeUtc(archivePath, timestamp);
        RejectArchiveContract(() =>
        {
            if (stable) engine.InstallAndrewUpdateAsync(new(community, update!), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            else engine.InstallAsync(new(SimulatorType.Msfs2024, community, [package!]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        }, "ARCHIVE-016");
        Equal(before.Count, Directory.GetFiles(community, "*", SearchOption.AllDirectories).Length);
        foreach (var (path, original) in before) True(File.ReadAllBytes(path).SequenceEqual(original), "Changed archive modified Community: " + path);
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static string ArchiveKnownRoot(string id) => PackageFileInventory.Default.Variants.First(variant => variant.Id == id).Files
        .Select(file => file.Path.Split('/')[0]).First(root => root != "68ponygt-actionpack-std-objects");

    private static string[] ArchiveMinimumFiles(string id)
    {
        var root = ArchiveKnownRoot(id);
        var witness = PackageFileInventory.Default.Variants.First(variant => variant.Id == id).Files
            .First(file => file.Path.StartsWith(root + "/SimObjects/", StringComparison.OrdinalIgnoreCase)).Path;
        return [root + "/manifest.json", root + "/layout.json", witness];
    }

    // Installer fixtures use real catalog destinations and an original content witness;
    // invented DTOs remain confined to explicit forged-input or pure-policy tests.
    private static Dictionary<string, string> CatalogArchiveFixture(string id, string prefix = "", bool metadata = true)
    {
        var root = ArchiveKnownRoot(id);
        var witness = id == "ANDREW_MISSION_PACK" ? root + "/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"
            : PackageFileInventory.Default.Variants.First(variant => variant.Id == id).Files
                .First(file => file.Path.StartsWith(root + "/SimObjects/", StringComparison.OrdinalIgnoreCase) &&
                    (!id.EndsWith("VOICE_PACK", StringComparison.Ordinal) || file.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) &&
                    !file.Path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && !file.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).Path;
        var files = new Dictionary<string, string>
        {
            [prefix + witness] = id == "ANDREW_MISSION_PACK" ? CreateAndrewJson("0.997", "1.0", "") : "fixture payload"
        };
        if (metadata)
        {
            files[prefix + root + "/manifest.json"] = "{}";
            files[prefix + root + "/layout.json"] = "{}";
        }
        return files;
    }

    private static PackageScanResult ScanCatalogFixture(InstallerEngine engine, string archive, string id)
    {
        var result = engine.ScanPackagesAsync([archive], SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None)
            .GetAwaiter().GetResult().Single(package => package.Definition.Id == id);
        Equal(PackageState.Found, result.State);
        return result;
    }

    private static void AddOnWithSharedObjectsLeavesThemUntouched()
    {
        using var fixture = new ArchiveContractFixture();
        var community = CreateAndrewTestCommunity(fixture.Root);
        const string id = "IT_VEHICLES";
        var shared = PackageFileInventory.Default.Variants.Where(variant => variant.Id == id).SelectMany(variant => variant.Files)
            .Select(file => file.Path).First(path => path.StartsWith("68ponygt-actionpack-std-objects/SimObjects/", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/layout.json", StringComparison.OrdinalIgnoreCase));
        // The shared objects were installed by the HEMS Objects pack; the add-on carries its own, different copy of one of them.
        var installed = Path.Combine(community, shared.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "hems objects content");
        var sharedRoot = Path.Combine(community, "68ponygt-actionpack-std-objects");
        File.WriteAllText(Path.Combine(sharedRoot, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(sharedRoot, "layout.json"), "{}");
        var files = CatalogArchiveFixture(id);
        files[shared] = "the add-on's own copy";
        files["68ponygt-actionpack-std-objects/manifest.json"] = "{}";
        files["68ponygt-actionpack-std-objects/layout.json"] = "{}";
        var archive = Path.Combine(fixture.Root, "H145 Action Pack Vehicles IT.zip");
        CreateZip(archive, files);
        using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(fixture.Root, "app-data") };
        var package = engine.ScanPackagesAsync([archive], SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None)
            .GetAwaiter().GetResult().Single(item => item.Definition.Id == id);
        True(package.State == PackageState.Found, "The add-on archive was not accepted: " + package.State + " " + package.Detail);
        engine.InstallAsync(new(SimulatorType.Msfs2024, community, [package]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        Equal("hems objects content", File.ReadAllText(installed));
        var own = ArchiveKnownRoot(id);
        True(Directory.Exists(Path.Combine(community, own)), "The add-on's own package was not installed (rolled back?)");
    }

    // Issue 92 C01. Rules of the installer (docs/decisions/0016): every 68ponyGT pack carries 68ponygt-actionpack-std-objects but only H145_HEMS_OBJECTS writes it;
    // layout.json, manifest.json, sound.xml and SoundMappings.xml may differ; a missing or changed shared file points at the HEMS Objects pack, never at a vehicles pack.
    private static void PackagesInSequenceKeepSharedObjectsAndJudgeByCriticalFiles()
    {
        const string shared = "68ponygt-actionpack-std-objects";
        using var fixture = new ArchiveContractFixture();
        var community = CreateAndrewTestCommunity(fixture.Root);
        var variants = PackageFileInventory.Default.Variants;
        IEnumerable<string> Shared(string id) => variants.Where(variant => variant.Id == id).SelectMany(variant => variant.Files).Select(file => file.Path)
            .Where(path => path.StartsWith(shared + "/SimObjects/", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        var common = Shared("IT_VEHICLES").Intersect(Shared("DE_VEHICLES"), StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        True(common.Length >= 2, "The IT and DE inventories share fewer than two std-objects files");
        var s1 = common[0]; var s2 = common[1];

        Dictionary<string, string> Archive(string id, string sharedContent)
        {
            var files = CatalogArchiveFixture(id);
            if (sharedContent.Length > 0)
            {
                files[s1] = sharedContent + " 1"; files[s2] = sharedContent + " 2";
                files[shared + "/manifest.json"] = "{}"; files[shared + "/layout.json"] = "{}";
            }
            return files;
        }
        var archives = new Dictionary<string, string>();
        string Zip(string id, Dictionary<string, string> files)
        {
            var names = new Dictionary<string, string> { ["FR_VEHICLES"] = "Pack Vehicules FR.zip", ["30WEST_HEMS"] = "30West HEMS Objects.zip", ["H145_HEMS_OBJECTS"] = "H145 Action Pack HEMS Objects.zip", ["IT_VEHICLES"] = "H145 Action Pack Vehicles IT.zip", ["DE_VEHICLES"] = "H145 Action Pack Vehicles DE.zip" };
            var path = Path.Combine(fixture.Root, names[id]); CreateZip(path, files); archives[id] = path; return path;
        }
        var hemsFiles = Archive("H145_HEMS_OBJECTS", "hems");
        var itFiles = Archive("IT_VEHICLES", "the IT copy");
        var deFiles = Archive("DE_VEHICLES", "the DE copy");
        var itRoot = ArchiveKnownRoot("IT_VEHICLES");
        itFiles[itRoot + "/SoundMappings.xml"] = "<mappings archive=\"it\"/>"; itFiles[itRoot + "/sound.xml"] = "<sound archive=\"it\"/>";
        Zip("FR_VEHICLES", Archive("FR_VEHICLES", "")); Zip("30WEST_HEMS", Archive("30WEST_HEMS", ""));
        Zip("H145_HEMS_OBJECTS", hemsFiles); Zip("IT_VEHICLES", itFiles); Zip("DE_VEHICLES", deFiles);

        var data = Path.Combine(fixture.Root, "app-data");
        using var engine = new InstallerEngine { DataStorageRoot = data };
        void Install(params string[] ids)
        {
            var scans = engine.ScanPackagesAsync(ids.Select(id => archives[id]).ToArray(), SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            var chosen = scans.Where(scan => ids.Contains(scan.Definition.Id)).OrderBy(scan => scan.Definition.InstallOrder).ToArray();
            True(chosen.Length == ids.Length && chosen.All(scan => scan.State == PackageState.Found), "Archives not accepted: " + string.Join("; ", chosen.Select(scan => scan.Definition.Id + " " + scan.State + " " + scan.Detail)));
            engine.InstallAsync(new(SimulatorType.Msfs2024, community, chosen), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        }
        string Installed(string relative) => Path.Combine(community, relative.Replace('/', Path.DirectorySeparatorChar));

        // The required packs and one optional first (HEMS Objects is the last of the required), then another optional on its own.
        Install("FR_VEHICLES", "30WEST_HEMS", "H145_HEMS_OBJECTS", "IT_VEHICLES");
        Equal("hems 1", File.ReadAllText(Installed(s1))); Equal("hems 2", File.ReadAllText(Installed(s2)));
        True(File.Exists(Installed(itRoot + "/SoundMappings.xml")), "The IT pack was not installed");
        Install("DE_VEHICLES");
        Equal("hems 1", File.ReadAllText(Installed(s1))); Equal("hems 2", File.ReadAllText(Installed(s2)));
        True(Directory.Exists(Installed(ArchiveKnownRoot("DE_VEHICLES"))), "The DE pack was not installed");

        // Judged with no memory of the installations: the proof is the content alone.
        ArchiveUpdateVerdict Verdict(string id)
        {
            using var judge = new InstallerEngine { DataStorageRoot = Path.Combine(fixture.Root, "judge-" + Guid.NewGuid().ToString("N")[..6]) };
            return judge.FindArchiveUpdatesAsync([archives[id]], SimulatorType.Msfs2024, community, new Progress<InstallerProgress>(), CancellationToken.None)
                .GetAwaiter().GetResult().Single(item => item.Package.Definition.Id == id).Verdict;
        }
        void Expect(string situation, string hems, string it, string de)
        {
            foreach (var (id, expected) in new[] { ("H145_HEMS_OBJECTS", hems), ("IT_VEHICLES", it), ("DE_VEHICLES", de) })
            {
                var actual = Verdict(id).ToString();
                True(actual == expected, "[" + situation + "] " + id + ": expected " + expected + ", judged " + actual);
            }
        }
        var current = ArchiveUpdateVerdict.Current.ToString(); var update = ArchiveUpdateVerdict.Update.ToString();

        // 1. As installed: the vehicles archives carry their own, different copy of the shared files and are still current.
        Expect("as installed", current, current, current);
        // 2. layout, manifest, sound.xml and SoundMappings.xml differ on disk (the mission and the app rewrite them): still current.
        File.WriteAllText(Installed(itRoot + "/layout.json"), "{\"content\":[]}"); File.WriteAllText(Installed(itRoot + "/manifest.json"), "{\"title\":\"edited\"}");
        File.WriteAllText(Installed(itRoot + "/sound.xml"), "<sound edited=\"1\"/>"); File.WriteAllText(Installed(itRoot + "/SoundMappings.xml"), "<mappings edited=\"1\"/>");
        Expect("critical files rewritten", current, current, current);
        // 3. A shared file missing or changed: the HEMS Objects pack is the one to update, never a vehicles pack.
        var keep = File.ReadAllText(Installed(s1));
        File.Delete(Installed(s1));
        Expect("shared file missing", update, current, current);
        File.WriteAllText(Installed(s1), "changed by hand");
        Expect("shared file changed", update, current, current);
        File.WriteAllText(Installed(s1), keep);
        Expect("shared file restored", current, current, current);
        // 4. An ordinary file of the IT pack missing or changed: only the IT pack is an update.
        var ordinary = itFiles.Keys.First(path => path.StartsWith(itRoot + "/SimObjects/", StringComparison.OrdinalIgnoreCase));
        var ordinaryKeep = File.ReadAllText(Installed(ordinary));
        File.WriteAllText(Installed(ordinary), "a different version");
        Expect("ordinary IT file changed", current, update, current);
        File.Delete(Installed(ordinary));
        Expect("ordinary IT file missing", current, update, current);
        File.WriteAllText(Installed(ordinary), ordinaryKeep);
        Expect("restored", current, current, current);
    }

    private static void ArchiveMostRecentOfSeveralIsUsed()
    {
        using var fixture = new ArchiveContractFixture();
        var older = Path.Combine(fixture.Root, "Pack vehicles FR old.zip");
        var newer = Path.Combine(fixture.Root, "Pack vehicles FR new.zip");
        CreateZip(older, CatalogArchiveFixture("FR_VEHICLES"));
        CreateZip(newer, CatalogArchiveFixture("FR_VEHICLES"));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(-1));
        using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(fixture.Root, "app-data") };
        // Order of the list must not decide: the newer file wins whichever comes first.
        foreach (var order in new[] { new[] { older, newer }, new[] { newer, older } })
        {
            var found = engine.ScanPackagesAsync(order, SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None)
                .GetAwaiter().GetResult().Single(package => package.Definition.Id == "FR_VEHICLES");
            Equal(PackageState.Found, found.State);
            Equal(newer, found.ArchivePath);
        }
        // Equal timestamps cannot tell which is newer: the user is asked instead of a guess.
        var stamp = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(older, stamp); File.SetLastWriteTimeUtc(newer, stamp);
        var tie = engine.ScanPackagesAsync([older, newer], SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None)
            .GetAwaiter().GetResult().Single(package => package.Definition.Id == "FR_VEHICLES");
        Equal(PackageState.Ambiguous, tie.State);
    }

    private static void ArchiveSameSizeChange(bool stable)
    {
        using var fixture = new ArchiveContractFixture();
        var reviewed = fixture.Review(stable);
        var before = new FileInfo(fixture.Source).Length;
        var timestamp = File.GetLastWriteTimeUtc(fixture.Source);
        File.WriteAllText(fixture.Source, "changed!", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(fixture.Source, timestamp);
        Equal(before, new FileInfo(fixture.Source).Length);
        RejectArchiveContract(() => fixture.Snapshot(reviewed).Dispose(), "ARCHIVE-016");
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
        False(Directory.Exists(fixture.Snapshots) && Directory.EnumerateFileSystemEntries(fixture.Snapshots).Any(), "Failed review left snapshot data.");
    }

    private static void ArchiveSnapshotExactBytes(bool stable)
    {
        using var fixture = new ArchiveContractFixture();
        var reviewed = fixture.Review(stable);
        var original = File.ReadAllBytes(fixture.Source);
        string copy;
        using (var snapshot = fixture.Snapshot(reviewed))
        {
            copy = snapshot.Path;
            if (stable) Equal(copy, snapshot.Update!.SourcePath); else Equal(copy, snapshot.Package!.ArchivePath);
            Equal(Path.GetFileName(fixture.Source), Path.GetFileName(copy));
            File.WriteAllText(fixture.Source, "changed!", new UTF8Encoding(false));
            True(original.SequenceEqual(File.ReadAllBytes(copy)), "Execution must use the held snapshot, not reopen the original.");
            var blocked = false;
            try { using var writer = new FileStream(copy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) { blocked = true; }
            True(blocked, "A second handle can modify the supposedly immutable snapshot.");
        }
        False(File.Exists(copy), "Disposed snapshot not cleaned.");
        Equal("changed!", File.ReadAllText(fixture.Source));
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static void ArchiveRejectsUnreviewed(bool stable)
    {
        using var fixture = new ArchiveContractFixture();
        RejectArchiveContract(() => fixture.Snapshot(fixture.Inspection(stable)).Dispose(), "ARCHIVE-016");
        var approved = fixture.Review(stable);
        var clone = approved is PackageScanResult package ? (object)(package with { }) : ((AndrewUpdateInspection)approved) with { };
        RejectArchiveContract(() => fixture.Snapshot(clone).Dispose(), "ARCHIVE-016");
        False(Directory.Exists(fixture.Snapshots), "Unreviewed input created staging files.");
    }

    private static void ArchiveReviewBindsRoots()
    {
        using var fixture = new ArchiveContractFixture();
        var roots = new List<DetectedPackageRoot> { new("pack", "pack") };
        var package = ((PackageScanResult)fixture.Inspection(false)) with { Roots = roots };
        using (var review = ArchiveIdentity.Review(fixture.Source)) review.Bind(package);
        roots[0] = new("pack", "another-user-package");
        RejectArchiveContract(() => ArchiveIdentity.Snapshot(package, fixture.Snapshots).Dispose(), "ARCHIVE-016");
        roots[0] = new("pack", "pack");
        using var approvedSnapshot = ArchiveIdentity.Snapshot(package, fixture.Snapshots);
        roots[0] = new("pack", "changed-after-snapshot");
        Equal("pack", approvedSnapshot.Package!.Roots[0].FolderName);
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static void ArchiveReviewFailureCleanup()
    {
        using var fixture = new ArchiveContractFixture();
        var package = (PackageScanResult)fixture.Review(false);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var cancelled = false;
        try { using var snapshot = ArchiveIdentity.Snapshot(package, fixture.Snapshots, cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        True(cancelled, "Cancelled review continued copying.");
        False(Directory.Exists(fixture.Snapshots), "Cancelled review touched staging.");
        File.Delete(fixture.Source);
        var missing = false;
        try { using var snapshot = ArchiveIdentity.Snapshot(package, fixture.Snapshots); }
        catch (FileNotFoundException) { missing = true; }
        True(missing, "Missing input did not stop execution.");
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static void ArchiveReviewBindsSimulatorSet()
    {
        using var fixture = new ArchiveContractFixture();
        var simulators = new HashSet<SimulatorType> { SimulatorType.Msfs2024, SimulatorType.Msfs2020 };
        var package = ((PackageScanResult)fixture.Inspection(false)) with
        {
            Definition = PackageCatalog.All[0] with { Simulators = simulators }
        };
        using (var review = ArchiveIdentity.Review(fixture.Source)) review.Bind(package);
        simulators.Remove(SimulatorType.Msfs2024);
        RejectArchiveContract(() => ArchiveIdentity.Snapshot(package, fixture.Snapshots).Dispose(), "ARCHIVE-016");
        simulators.Clear(); simulators.Add(SimulatorType.Msfs2020); simulators.Add(SimulatorType.Msfs2024);
        using var snapshot = ArchiveIdentity.Snapshot(package, fixture.Snapshots);
        simulators.Clear();
        True(snapshot.Package!.Definition.Simulators.SetEquals([SimulatorType.Msfs2020, SimulatorType.Msfs2024]),
            "Snapshot eligibility retained the caller's mutable set.");
        if (snapshot.Package.Definition.Simulators is ISet<SimulatorType> set)
        {
            var rejected = false;
            try { set.Clear(); } catch (NotSupportedException) { rejected = true; }
            True(rejected && set.Count == 2, "Snapshot exposes mutable simulator eligibility.");
        }
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static void ArchiveReviewBlocksWriter()
    {
        using var fixture = new ArchiveContractFixture();
        using var review = ArchiveIdentity.Review(fixture.Source);
        var blocked = false;
        try { using var writer = new FileStream(fixture.Source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
        catch (IOException) { blocked = true; }
        True(blocked, "Source must remain write-locked for the whole inspection.");
    }

    private static void ArchiveSnapshotExtractorCompatibility()
    {
        using var fixture = new ArchiveContractFixture();
        File.Delete(fixture.Source);
        var files = ArchiveMinimumFiles("FR_VEHICLES").ToDictionary(path => path, _ => "approved bytes");
        CreateZip(fixture.Source, files);
        PackageScanResult package;
        using (var review = ArchiveIdentity.Review(fixture.Source))
        {
            var roots = PackageDestinationPolicy.Inspect("FR_VEHICLES", fixture.Source);
            package = new(PackageCatalog.All[0], PackageState.Found, fixture.Source, roots, "reviewed");
            review.Bind(package);
        }
        using var snapshot = ArchiveIdentity.Snapshot(package, fixture.Snapshots);
        File.Delete(fixture.Source);
        CreateZip(fixture.Source, files.ToDictionary(pair => pair.Key, _ => "different data"));
        using var archive = ArchivePackageInspector.Open(snapshot.Package!.ArchivePath!);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.OpenEntryStream());
            Equal("approved bytes", reader.ReadToEnd());
        }
        Equal("preserve", File.ReadAllText(fixture.Sentinel));
    }

    private static void ArchiveReviewCancellationBeforeBind()
    {
        using var fixture = new ArchiveContractFixture();
        using var cancellation = new CancellationTokenSource();
        var package = (PackageScanResult)fixture.Inspection(false);
        using (var review = ArchiveIdentity.Review(fixture.Source, cancellation.Token))
        {
            cancellation.Cancel();
            var rejected = false;
            try { review.Bind(package); } catch (OperationCanceledException) { rejected = true; }
            True(rejected, "Cancelled scan still produced an approval.");
        }
        RejectArchiveContract(() => fixture.Snapshot(package).Dispose(), "ARCHIVE-016");
    }

    private static void RejectArchiveContract(Action action, string code)
    {
        try { action(); }
        catch (InstallerException error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected archive rejection " + code);
    }

    private sealed class ArchiveContractFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "ac", Guid.NewGuid().ToString("N")[..8]);
        internal string Source => Path.Combine(Root, "package.zip");
        internal string Snapshots => Path.Combine(Root, "app-data", "inputs");
        internal string Sentinel => Path.Combine(Root, "Community", "user-data.txt");
        internal ArchiveContractFixture()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Sentinel)!);
            File.WriteAllText(Sentinel, "preserve");
            File.WriteAllText(Source, "original", new UTF8Encoding(false));
        }
        internal object Inspection(bool stable) => stable
            ? new AndrewUpdateInspection(AndrewUpdateKind.Stable, Source, null, new("pack", "pack"), null)
            : new PackageScanResult(PackageCatalog.All[0], PackageState.Found, Source, [new("pack", "pack")], null);
        internal object Review(bool stable)
        {
            using var review = ArchiveIdentity.Review(Source);
            var inspection = Inspection(stable);
            if (inspection is PackageScanResult package) review.Bind(package); else review.Bind((AndrewUpdateInspection)inspection);
            return inspection;
        }
        internal ArchiveIdentity.SnapshotLease Snapshot(object inspection) => inspection is PackageScanResult package
            ? ArchiveIdentity.Snapshot(package, Snapshots) : ArchiveIdentity.Snapshot((AndrewUpdateInspection)inspection, Snapshots);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
