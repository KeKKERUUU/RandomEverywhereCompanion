using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Package identity limits destinations independently of ZIP filenames and hashes.
/// Inventories authorize package roots and known content witnesses, not an exact version.</summary>
internal static class PackageDestinationPolicy
{
    private const string MissionRoot = "hpg-airbus-h145-z-andrew-mission-pack";
    // RULE (docs/decisions/0016): every 68ponyGT pack carries this root, but only the HEMS Objects pack has the up to date files. Accepting the root here only lets the archive be recognized; the install never writes it for another pack.
    private const string SharedRoot = "68ponygt-actionpack-std-objects";
    private static readonly HashSet<string> ContentFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "SimObjects", "hpgmission", "html_ui", "ContentInfo", "effects", "scenery", "sound", "soundai",
        "materialLibs", "ModelBehaviorDefs", "missions", "MarketplaceData", "Services", "Weather"
    };

    internal static IReadOnlyList<DetectedPackageRoot> Inspect(string packageId, string archivePath,
        PackageFileInventory? inventories = null)
    {
        IReadOnlyList<DetectedPackageRoot> roots;
        try { roots = ArchivePackageInspector.Inspect(archivePath); }
        catch (InstallerException error) when (error.Code == "ARCHIVE-007")
        {
            // The structural detector can miss a rootless overlay with multiple top-level
            // content directories. Only package-specific content evidence can resolve it.
            roots = [];
        }
        using var archive = ArchivePackageInspector.Open(archivePath);
        var files = archive.Entries.Where(entry => !entry.IsDirectory)
            .Select(ArchivePackageInspector.ValidateEntry).ToArray();
        return Validate(packageId, roots, files, inventories ?? PackageFileInventory.Default);
    }

    internal static IReadOnlyList<DetectedPackageRoot> Validate(string packageId,
        IReadOnlyList<DetectedPackageRoot> detectedRoots, IReadOnlyCollection<string> archiveFiles,
        PackageFileInventory inventories)
    {
        if (!PackageCatalog.All.Any(package => package.Id == packageId)) throw Invalid("Unknown package identity: " + packageId);
        var expected = inventories.Variants.Where(variant => variant.Id == packageId).SelectMany(variant => variant.Files)
            .Where(file => !file.Path.Contains("/ArchiveDocuments/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.Path.Split('/')[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key,
                group => group.Select(file => file.Path[(group.Key.Length + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        if (expected.Count == 0) throw Invalid("No destination contract for " + packageId);
        var files = archiveFiles.Select(PackageFileInventory.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (files.Count != archiveFiles.Count) throw Invalid("Duplicate or case-colliding archive files.");
        var roots = new List<DetectedPackageRoot>(detectedRoots);

        // Without manifest/layout, structural inspection may mistake a content subfolder
        // for the package root. A direct known witness can resolve this, but never discard
        // a separately detected package wrapper or authorize a root from its ZIP filename.
        if (files.Any(file => ContentFolders.Contains(file.Split('/')[0])) &&
            roots.All(root => root.RelativePath.Length > 0 && ContentFolders.Contains(root.RelativePath.Split('/')[0])))
        {
            var candidates = expected.Where(pair => HasWitness(packageId, pair.Key, pair.Value, files)).Select(pair => pair.Key).ToArray();
            if (candidates.Length == 1) roots = [new("", candidates[0])];
        }

        // A complete package plus a manifest-less intentional overlay is legitimate. The
        // structural inspector returns complete roots first, so retain allowed overlays too.
        foreach (var file in files)
        {
            var parts = file.Split('/');
            for (var index = 0; index < parts.Length - 1; index++)
            {
                if (!expected.ContainsKey(parts[index])) continue;
                var relative = string.Join('/', parts[..(index + 1)]);
                if (roots.Any(root => root.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase))) continue;
                if (roots.Any(root => Contains(root.RelativePath, relative))) continue;
                roots.Add(new(relative, parts[index]));
            }
        }
        if (roots.Count == 0) throw Invalid("No package roots were found.");
        var validated = new List<DetectedPackageRoot>();
        foreach (var root in roots)
        {
            var relative = root.RelativePath.Length == 0 ? "" : PackageFileInventory.Normalize(root.RelativePath);
            if (relative.Length != 0 && !relative.Split('/')[^1].Equals(root.FolderName, StringComparison.OrdinalIgnoreCase))
                throw Invalid("The declared root does not match its archive directory: " + relative);
            var contents = files.Where(file => Contains(relative, file)).Select(file => Strip(relative, file)).ToArray();
            string destination;
            var canonical = expected.Keys.FirstOrDefault(key => key.Equals(root.FolderName, StringComparison.OrdinalIgnoreCase));
            if (canonical is not null) destination = canonical;
            else
            {
                // A ZIP directly containing a package has no authoritative folder name.
                // Map its content to a single known destination, never the archive filename.
                // Stable mission archives historically also allowed a wrapper renamed by users.
                if (relative.Length != 0 && packageId != "ANDREW_MISSION_PACK")
                    throw Invalid("Unrelated package root: " + root.FolderName);
                var candidates = expected.Where(pair => HasWitness(packageId, pair.Key, pair.Value, contents)).Select(pair => pair.Key).ToArray();
                if (candidates.Length != 1) throw Invalid("Package root identity is ambiguous: " + root.FolderName);
                destination = candidates[0];
            }
            if (!HasWitness(packageId, destination, expected[destination], contents))
                throw Invalid("Package content does not identify " + destination);
            validated.Add(new(relative, destination));
        }
        if (validated.Select(root => root.FolderName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != validated.Count)
            throw Invalid("Multiple archive roots target the same package.");
        if (validated.Any(left => validated.Any(right => !ReferenceEquals(left, right) && Contains(left.RelativePath, right.RelativePath))))
            throw Invalid("Nested package roots are not permitted.");
        if (!validated.Any(root => IsPrimary(packageId, root.FolderName)))
            throw Invalid("Only an overlay was supplied; the selected package is missing.");

        foreach (var file in files)
        {
            var owner = validated.SingleOrDefault(root => Contains(root.RelativePath, file));
            if (owner is null)
            {
                if (!IsDocument(file)) throw Invalid("Unowned content outside the selected package roots: " + file);
                continue;
            }
            // Catch a foreign package hidden below an otherwise authorized root, even if the
            // structural detector was supplied/incomplete. Metadata belongs at the root only.
            var child = Strip(owner.RelativePath, file);
            if (child.Contains('/') && (child.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) ||
                child.EndsWith("/layout.json", StringComparison.OrdinalIgnoreCase)))
                throw Invalid("Nested package metadata: " + file);
            var parts = child.Split('/');
            var content = Array.FindIndex(parts, ContentFolders.Contains);
            if (content > 0) throw Invalid("Nested package overlay: " + file);
        }
        return validated.OrderBy(root => root.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool HasWitness(string id, string root, HashSet<string> expected, IEnumerable<string> files)
    {
        // These live in the original inventories and mission markers. No content hash gate:
        // newer/customized bytes retain the existing accepted-with-warning behavior.
        return files.Any(file => id == "ANDREW_MISSION_PACK" && root.Equals(MissionRoot, StringComparison.OrdinalIgnoreCase)
            ? file.Equals("hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json", StringComparison.OrdinalIgnoreCase)
            : expected.Contains(file) && file.StartsWith("SimObjects/", StringComparison.OrdinalIgnoreCase) &&
              (!id.EndsWith("VOICE_PACK", StringComparison.Ordinal) || file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) && !IsDocument(file) &&
              !file.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase) && !file.EndsWith("/layout.json", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPrimary(string id, string root) =>
        !root.Equals(SharedRoot, StringComparison.OrdinalIgnoreCase) &&
        !(root.Equals("30west-smoke", StringComparison.OrdinalIgnoreCase) && id == "30WEST_HEMS");

    private static bool Contains(string root, string path) => root.Length == 0 || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    private static string Strip(string root, string path) => root.Length == 0 ? path : path[(root.Length + 1)..];

    private static bool IsDocument(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(name);
        return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
               ((extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) || extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Length == 0) &&
                (name.StartsWith("readme", StringComparison.OrdinalIgnoreCase) || name.StartsWith("license", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("changelog", StringComparison.OrdinalIgnoreCase))) ||
               name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase);
    }

    private static InstallerException Invalid(string detail) => new("ARCHIVE-015", "Package destination identity failed. " + detail);
}
