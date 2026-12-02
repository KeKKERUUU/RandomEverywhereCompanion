using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

internal sealed record ExpectedPackageFile(string Path, long Size, string Sha256, string? ArchivePath = null);
internal sealed record PackageInventoryVariant(string Id, string ArchiveHash, IReadOnlyList<ExpectedPackageFile> Files, DateTime? ArchiveDate = null, string Version = "", bool IsCurrent = true, string TreeFingerprint = "");
internal sealed record SupplementalVariantModel(string Id, string ArchiveHash, string Version, DateTime? ArchiveDate, bool IsCurrent, string TreeFingerprint, List<ExpectedPackageFile> Files);

/// <summary>Exact: the files of a known archive version. ReceiptExact: the files the app installed itself.
/// DifferentVersion: a newer, older or customized installation that is accepted and never repaired back.
/// Incomplete: files are missing or empty.</summary>
internal enum IntegrityVerdict { NotPresent, Exact, ReceiptExact, DifferentVersion, Incomplete }

internal sealed record PackageIntegrityReport(bool Present, int Checked, int Missing, int Changed, IReadOnlyList<string> Problems, IReadOnlyList<string> Roots,
    IntegrityVerdict Verdict = IntegrityVerdict.NotPresent, bool Outdated = false, string VariantHash = "", DateTime? VariantDate = null, string DetectedVersion = "")
{
    internal bool Complete => Verdict is IntegrityVerdict.Exact or IntegrityVerdict.ReceiptExact or IntegrityVerdict.DifferentVersion;
    internal string Detail => Verdict switch
    {
        IntegrityVerdict.DifferentVersion => $"Installed version differs from the known one (newer, older or customized): {Changed} file(s) changed, {Missing} missing of {Checked}. Accepted; it is not repaired back to the old files. " + string.Join("; ", Problems.Take(10)),
        IntegrityVerdict.Incomplete => $"Incomplete: {Missing} of {Checked} expected files missing or empty, {Changed} changed. Reinstall the package ZIP to repair. " + string.Join("; ", Problems.Take(20)),
        _ => $"Verified {Checked} files."
    };
}

/// <summary>Files verified in a staged package: the receipt of what the app installs.</summary>
internal sealed record StagedPackageVerification(IReadOnlyList<ExpectedPackageFile> Files, bool KnownVersion);

/// <summary>Expected data comes from supplied original-archive inventories, never installed layout.json.
/// The inventories describe known versions only; they must never block an unknown newer one.</summary>
internal sealed class PackageFileInventory
{
    private static readonly Lazy<PackageFileInventory> Embedded = new(() =>
    {
        using var stream = typeof(PackageFileInventory).Assembly.GetManifestResourceStream("PackageInventories.zip")
            ?? throw new InvalidDataException("Package inventory resource missing.");
        var baseline = new PackageFileInventory(stream);
        // Versions recorded after the embedded inventory was made (fingerprints/package-inventory-supplemental.json) are known to every check, not only to the catalog.
        var added = PackageCatalogService.LoadSupplementalVariants()
            .Where(sup => !baseline.Variants.Any(known => known.Id == sup.Id && known.ArchiveHash.Equals(sup.ArchiveHash, StringComparison.OrdinalIgnoreCase)))
            .Select(sup => new PackageInventoryVariant(sup.Id, sup.ArchiveHash, sup.Files, sup.ArchiveDate, sup.Version, sup.IsCurrent,
                string.IsNullOrEmpty(sup.TreeFingerprint) ? ComputeTreeFingerprint(sup.Files) : sup.TreeFingerprint)).ToArray();
        return added.Length == 0 ? baseline : new PackageFileInventory(ResolveVariantCurrentness(baseline.Variants.Concat(added)));
    });
    internal static PackageFileInventory Default => Embedded.Value;
    internal IReadOnlyList<PackageInventoryVariant> Variants { get; }
    internal PackageFileInventory(IEnumerable<PackageInventoryVariant> variants) => Variants = variants.ToArray();

    internal static IReadOnlyList<PackageInventoryVariant> ResolveVariantCurrentness(IEnumerable<PackageInventoryVariant> variants)
    {
        var resolved = new List<PackageInventoryVariant>();
        foreach (var group in variants.GroupBy(v => v.Id))
        {
            var latest = group.OrderByDescending(v => v.ArchiveDate ?? DateTime.MinValue)
                              .ThenByDescending(v => v.IsCurrent)
                              .First();
            foreach (var variant in group)
            {
                var isCurrent = variant == latest;
                var version = variant.Version;
                if (string.IsNullOrEmpty(version))
                {
                    var definition = PackageCatalog.All.FirstOrDefault(d => d.Id == variant.Id);
                    if (definition != null)
                    {
                        version = isCurrent ? definition.MinimumVersion : "1.0";
                    }
                }
                resolved.Add(variant with { IsCurrent = isCurrent, Version = version });
            }
        }
        return resolved;
    }

    internal static string ComputeTreeFingerprint(IEnumerable<ExpectedPackageFile> files)
    {
        var sorted = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var canonical = string.Join("\n", sorted.Select(f => $"{f.Path.ToLowerInvariant()}:{f.Size}:{f.Sha256.ToLowerInvariant()}"));
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
    }

    internal PackageFileInventory(Stream source)
    {
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var variants = new List<PackageInventoryVariant>();
        foreach (var index in ReadRows(zip, "_index.csv"))
        {
            var name = index["package"];
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Z0-9_]+(_alt)?$")) throw new InvalidDataException("Invalid inventory name.");
            var rows = ReadRows(zip, name + ".csv");
            var files = rows.Where(row => row["type"] == "file").Select(row =>
                new ExpectedPackageFile(Normalize(row["path"]), long.Parse(row["size"], System.Globalization.CultureInfo.InvariantCulture), row["sha256"])).ToArray();
            if (files.Length != int.Parse(index["files"], System.Globalization.CultureInfo.InvariantCulture) ||
                files.Sum(file => file.Size) != long.Parse(index["total_bytes"], System.Globalization.CultureInfo.InvariantCulture) ||
                files.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
                files.Any(file => file.Size < 0 || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)))
                throw new InvalidDataException("Inconsistent expected package inventory: " + name);
            // Drop only archive wrapper prefixes; every file inside each detected package is retained.
            var roots = files.Where(file => file.Path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.Path[..^"/manifest.json".Length]).OrderByDescending(path => path.Length).ToArray();
            var mapped = new List<ExpectedPackageFile>();
            foreach (var file in files)
            {
                var root = roots.FirstOrDefault(root => file.Path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
                if (root is null)
                {
                    if (roots.Length != 1) throw new InvalidDataException("Inventory file has no unambiguous package destination: " + file.Path);
                    mapped.Add(file with { Path = roots[0].Split('/')[^1] + "/ArchiveDocuments/" + file.Path, ArchivePath = file.Path });
                }
                else mapped.Add(file with { Path = root.Split('/')[^1] + file.Path[root.Length..], ArchivePath = file.Path });
            }
            var id = name.EndsWith("_alt", StringComparison.Ordinal) ? name[..^4] : name;
            id = id switch { "BUNDLE" => "BUNDLE_VOICE_PACK", "DUSTIN" => "DUSTIN_VOICE_PACK", "ITALIAN_VOICE" => "ITALIAN_VOICE_PACK", _ => id };
            DateTime? archiveDate = index.TryGetValue("archive_date", out var dateText) &&
                DateTime.TryParse(dateText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedDate) ? parsedDate : null;
            var isCurrent = !name.EndsWith("_alt", StringComparison.Ordinal);
            var version = index.TryGetValue("version", out var vText) ? vText : string.Empty;
            variants.Add(new(id, index["archive_sha256"], mapped, archiveDate, version, isCurrent, ComputeTreeFingerprint(mapped)));
        }
        Variants = ResolveVariantCurrentness(variants);
    }

    private static List<Dictionary<string, string>> ReadRows(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Missing inventory: " + name);
        if (entry.Length > 8 * 1024 * 1024) throw new InvalidDataException("Inventory exceeds limit.");
        using var reader = new StreamReader(entry.Open());
        using var parser = new TextFieldParser(reader) { HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        var headers = parser.ReadFields() ?? throw new InvalidDataException("Empty inventory.");
        var result = new List<Dictionary<string, string>>();
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields() ?? [];
            if (fields.Length != headers.Length || result.Count >= 100000) throw new InvalidDataException("Invalid inventory rows.");
            result.Add(headers.Select((header, i) => (header, fields[i])).ToDictionary(pair => pair.header, pair => pair.Item2, StringComparer.Ordinal));
        }
        return result;
    }

    internal static string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) ||
            segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0))
            throw new InvalidDataException("Unsafe inventory path: " + path);
        return path;
    }

    internal static string SafeFile(string root, string relative)
    {
        relative = Normalize(relative);
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var file = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Inventory path escaped root.");
        for (var part = file; part is not null && part.Length >= root.Length; part = Path.GetDirectoryName(part))
        {
            try { if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new IOException("Inventory path follows a link: " + part); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return file;
    }

    private static IEnumerable<ExpectedPackageFile> EffectiveFiles(PackageInventoryVariant variant)
    {
        var isHemsCanonical = variant.Id.Equals("H145_HEMS_OBJECTS", StringComparison.OrdinalIgnoreCase);
        foreach (var file in variant.Files)
        {
            // Smoke is a separate optional simulator-specific package, not evidence that HEMS is installed.
            if (variant.Id == "30WEST_HEMS" && file.Path.StartsWith("30west-smoke/", StringComparison.OrdinalIgnoreCase)) continue;
            // C06: Exclude shared roots from non-authoritative packages so overlays do not generate false version differences.
            if (!isHemsCanonical && file.Path.StartsWith(SharedPackageProtection.PackageName + "/", StringComparison.OrdinalIgnoreCase)) continue;
            yield return file;
        }
    }

    // A deliberate decision, not a hash count: the inventories know only some versions of a pack.
    // Deleting a mission file or emptying it is damage; a handful of changed files is a version.
    internal static IntegrityVerdict Classify(int checkedCount, int missing, int changed, bool brokenFile, int extraFiles = 0)
    {
        if (missing == 0 && changed == 0) return IntegrityVerdict.Exact;
        if (brokenFile || missing * 10 >= checkedCount) return IntegrityVerdict.Incomplete;
        // Only deletions, with every other file intact, is damage as well; but a newer version that adds
        // files and renames one (extra files on disk) is a version, not a deletion.
        return changed == 0 && extraFiles == 0 ? IntegrityVerdict.Incomplete : IntegrityVerdict.DifferentVersion;
    }

    private static int CountExtraFiles(string community, IReadOnlyList<ExpectedPackageFile> files)
    {
        var expected = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = 0;
        foreach (var root in files.Select(file => file.Path.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(root => !root.Equals(SharedPackageProtection.PackageName, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var folder = Path.Combine(community, root);
                if (!Directory.Exists(folder)) continue;
                var binding = Paths.CommunityPackagePaths.Package(community, root);
                var physical = binding.PhysicalPath;
                var pending = new Queue<string>(); pending.Enqueue(physical);
                while (pending.TryDequeue(out var directory))
                {
                    binding.Verify();
                    if (!directory.Equals(physical, StringComparison.OrdinalIgnoreCase)) _ = binding.File(Path.GetRelativePath(physical, directory));
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        _ = binding.File(Path.GetRelativePath(physical, entry.FullName));
                        if (entry is DirectoryInfo) { pending.Enqueue(entry.FullName); continue; }
                        var relative = root + "/" + Path.GetRelativePath(physical, entry.FullName).Replace('\\', '/');
                        if (!PackageIntegrityOverrides.CanOverride(relative) && !expected.Contains(relative)) extra++;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return extra;
    }

    // Documentation shipped beside the package (PDF, changelog copies) is installed, but its absence is never damage.
    // A document at the root of the package (a changelog, a PDF) is documentation as well.
    internal static bool IsArchiveDocument(string path) => path.Contains("/ArchiveDocuments/", StringComparison.OrdinalIgnoreCase)
        || (path.Count(c => c == '/') == 1 && Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".pdf" or ".md");

    internal PackageIntegrityReport Inspect(string id, string community, string dataRoot)
    {
        PackageFileHashCache.Initialize(dataRoot);
        var overrides = PackageIntegrityOverrides.Read(dataRoot, community);
        var verified = VerifiedFileCache.For(dataRoot, community);
        try { return InspectCore(id, community, dataRoot, overrides, verified); }
        finally { verified.Save(); }
    }

    private PackageIntegrityReport InspectCore(string id, string community, string dataRoot, Dictionary<string, ExpectedPackageFile> overrides, VerifiedFileCache verified)
    {
        var reports = new List<PackageIntegrityReport>();
        var candidateVariants = Variants.Where(v => v.Id == id).ToList();
        if (ReferenceEquals(this, Default))
        {
            foreach (var catalogVariant in PackageCatalogService.GetCatalogVariants(dataRoot, id))
            {
                if (!candidateVariants.Any(v => v.ArchiveHash.Equals(catalogVariant.ArchiveHash, StringComparison.OrdinalIgnoreCase)))
                    candidateVariants.Add(catalogVariant);
            }
            candidateVariants = ResolveVariantCurrentness(candidateVariants).ToList();
        }
        foreach (var variant in candidateVariants)
        {
            var files = EffectiveFiles(variant).ToArray();
            var roots = files.Select(file => file.Path.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var present = roots.Where(root => !root.Equals(SharedPackageProtection.PackageName, StringComparison.OrdinalIgnoreCase))
                .Any(root => Directory.Exists(Path.Combine(community, root)));
            var missing = 0; var changed = 0; var found = 0; var broken = false;
            var problems = new List<string>();
            if (present)
            foreach (var file in files)
            {
                try
                {
                    var path = InstalledFile(community, file.Path);
                    if (!File.Exists(path))
                    {
                        if (IsArchiveDocument(file.Path)) continue;
                        // The mapping file is created, moved and rewritten by the app on the user's command: its absence is never damage.
                        if (Path.GetFileName(file.Path).Equals("SoundMappings.xml", StringComparison.OrdinalIgnoreCase)) continue;
                        missing++; problems.Add("Missing: " + file.Path);
                        if (Path.GetFileName(file.Path).Equals("aircraft.cfg", StringComparison.OrdinalIgnoreCase)) broken = true;
                        continue;
                    }
                    found++;
                    var expected = PackageIntegrityOverrides.CanOverride(file.Path) && overrides.TryGetValue(file.Path, out var authorized) ? authorized : file;
                    if (PackageIntegrityOverrides.CanOverride(file.Path) && !overrides.ContainsKey(file.Path)) continue; // rewritten by the simulator by design
                    if (new FileInfo(path).Length == 0 && file.Size > 0) { broken = true; changed++; problems.Add("Empty: " + file.Path); continue; }
                    if (!verified.Matches(path, expected))
                    {
                        changed++; problems.Add("Size/hash mismatch: " + file.Path);
                    }
                }
                catch (Exception error) when (IsStoreProtected(error)) { found++; /* Store/APPX content cannot be read by design: not verifiable, not damage. */ }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Unreadable is not proof of corruption, but cannot certify a complete package.
                    // Keep version tolerance separate from a failed verification operation.
                    changed++;
                    broken = true;
                    problems.Add("Not readable, not verified: " + file.Path + " (" + error.GetType().Name + ")");
                }
            }
            // Not one file of the package is on disk (a leftover folder, or a folder shared with another package): the package is not installed, it is not damaged.
            if (present && found == 0 && files.Any(file => !IsArchiveDocument(file.Path))) present = false;
            var extra = present && missing > 0 && changed == 0 && !broken && missing * 10 < files.Length ? CountExtraFiles(community, files) : 0;
            var verdict = !present ? IntegrityVerdict.NotPresent : Classify(files.Length, missing, changed, broken, extra);
            // C01, C04: Outdated ONLY when an exact match for a known older variant is verified.
            // Timestamps are never evidence that a package is old. Unknown/customized versions are accepted as-is without warning of being old.
            var outdated = present && verdict == IntegrityVerdict.Exact && !variant.IsCurrent;
            var detectedVersion = verdict is IntegrityVerdict.Exact or IntegrityVerdict.ReceiptExact ? variant.Version : string.Empty;
            reports.Add(new(present, present ? files.Length : 0, missing, changed, problems, roots, verdict, outdated, variant.ArchiveHash, variant.ArchiveDate, detectedVersion));
        }
        var best = reports.OrderByDescending(report => report.Present).ThenBy(report => report.Verdict).ThenBy(report => report.Missing + report.Changed).FirstOrDefault()
            ?? new(false, 0, 0, 0, [], []);
        // Verdict order: Exact < ReceiptExact < DifferentVersion < Incomplete; the receipt can only improve it.
        var receipt = PackageInstallReceipts.Read(dataRoot, community).GetValueOrDefault(id);
        if (receipt is null || receipt.Count == 0 || (best.Verdict == IntegrityVerdict.Exact && !best.Outdated)) return best;
        var own = InspectReceipt(receipt.Files, community, verified);
        if (!own.Present) return best;
        var isOlderReceipt = false;
        if (receipt.Version.Length > 0)
        {
            isOlderReceipt = Variants.Any(v => v.Id == id && v.IsCurrent && v.Version.Length > 0 &&
                !v.Version.Equals(receipt.Version, StringComparison.OrdinalIgnoreCase) &&
                (v.ArchiveDate is null || receipt.InstalledAtUtc < v.ArchiveDate));
        }
        var receiptOutdated = isOlderReceipt && own.Verdict is IntegrityVerdict.Exact or IntegrityVerdict.ReceiptExact;
        var receiptReport = own with { Outdated = receiptOutdated, DetectedVersion = receipt.Version, VariantHash = receipt.ArchiveHash };
        // Damage needs both witnesses: the receipt (what we installed) and the known inventories must not excuse it.
        return best.Verdict == IntegrityVerdict.NotPresent || own.Verdict <= best.Verdict ? receiptReport : best;
    }

    // The receipt is what this app installed. Damage there is judged strictly; a package that was
    // replaced wholesale by something else (many changed files) is a different version, not damage.
    internal static PackageIntegrityReport InspectReceipt(IReadOnlyList<ExpectedPackageFile> files, string community, VerifiedFileCache? verified = null)
    {
        verified ??= VerifiedFileCache.None;
        var roots = files.Select(file => file.Path.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!roots.Any(root => Directory.Exists(Path.Combine(community, root)))) return new(false, 0, 0, 0, [], roots);
        var missing = 0; var changed = 0; var found = 0; var unreadable = false;
        var problems = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var path = InstalledFile(community, file.Path);
                if (!File.Exists(path)) { missing++; problems.Add("Missing: " + file.Path); continue; }
                found++;
                if (PackageIntegrityOverrides.CanOverride(file.Path)) continue;
                if (new FileInfo(path).Length == 0 && file.Size > 0) { missing++; problems.Add("Empty: " + file.Path); continue; }
                if (!verified.Matches(path, file)) { changed++; problems.Add("Size/hash mismatch: " + file.Path); }
            }
            catch (Exception error) when (IsStoreProtected(error)) { found++; /* Store/APPX content: not verifiable, not damage. */ }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { unreadable = true; changed++; problems.Add(file.Path + ": " + error.Message); }
        }
        if (found == 0 && !unreadable && files.Count > 0) return new(false, 0, 0, 0, [], roots);
        var verdict = unreadable ? IntegrityVerdict.Incomplete
            : missing == 0 && changed == 0 ? IntegrityVerdict.ReceiptExact
            : changed * 10 >= files.Count && missing * 10 < files.Count ? IntegrityVerdict.DifferentVersion
            : IntegrityVerdict.Incomplete;
        return new(true, files.Count, missing, changed, problems, roots, verdict);
    }

    /// <summary>ERROR_APPX_FILE_NOT_ENCRYPTED (0x80070199): a file of a Microsoft Store package that only the simulator can read.</summary>
    internal static bool IsStoreProtected(Exception error) => error is IOException io && io.HResult == unchecked((int)0x80070199);

    // Read-only inspection accepts the same pinned top-level links as sound maintenance.
    // Nested redirects still fail; this does not grant installer write authority.
    internal static string InstalledFile(string community, string relative)
    {
        var parts = Normalize(relative).Split('/', 2);
        if (parts.Length != 2) throw new InvalidDataException("Expected a package-relative file.");
        return Paths.CommunityPackagePaths.Package(community, parts[0], allowMissing: true).File(parts[1]);
    }

    /// <summary>Every file of the archive must be in the staged folder at its size, whatever version the archive is.
    /// The known inventories only label the version; an unknown newer one is installed like any other.</summary>
    internal StagedPackageVerification VerifyStaged(string id, string rootName, string staged, IReadOnlyDictionary<string, long> archiveFiles)
    {
        var problems = new List<string>();
        foreach (var (relative, size) in archiveFiles)
        {
            var path = SafeFile(staged, relative);
            if (!File.Exists(path)) problems.Add("Missing: " + relative);
            else if (new FileInfo(path).Length != size) problems.Add("Size mismatch: " + relative);
        }
        if (problems.Count > 0)
            throw new InvalidDataException($"Archive contents were not completely extracted: {id}/{rootName}. {problems.Count} of {archiveFiles.Count} files invalid. " + string.Join("; ", problems.Take(20)));
        var files = HashTree(rootName, staged);
        var hashes = files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var known = Variants.Where(v => v.Id == id).Any(variant =>
        {
            var expected = variant.Files.Where(file => file.Path.StartsWith(rootName + "/", StringComparison.OrdinalIgnoreCase)).ToArray();
            return expected.Length > 0 && expected.All(file => hashes.TryGetValue(file.Path, out var actual) && actual.Size == file.Size &&
                actual.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
        });
        return new(files, known);
    }

    internal static List<ExpectedPackageFile> HashTree(string rootName, string folder)
    {
        var files = new List<ExpectedPackageFile>();
        var prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(folder, "*", System.IO.SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            files.Add(new(rootName + "/" + Path.GetFullPath(file)[prefix.Length..].Replace('\\', '/'), stream.Length, Convert.ToHexString(SHA256.HashData(stream))));
        }
        return files;
    }

    internal string? AdditionalArchiveDestination(string id, string rootName, string archivePath) => Variants.Where(v => v.Id == id)
        .SelectMany(v => v.Files).FirstOrDefault(file => file.ArchivePath == archivePath &&
            file.Path.StartsWith(rootName + "/ArchiveDocuments/", StringComparison.OrdinalIgnoreCase))?.Path[(rootName.Length + 1)..];

    internal static bool Matches(string path, ExpectedPackageFile expected)
    {
        return PackageFileHashCache.Matches(path, expected.Size, expected.Sha256);
    }
}

/// <summary>
/// Files already proven against their expected SHA-256, remembered with the size and the modification time they had when they were hashed.
/// The startup inventory reads every file of the mission packages: with several GB of aircraft that meant a full hash at every launch (30 s on a
/// large Community folder, nothing usable meanwhile). A file whose size and time are unchanged is the file that was proven; any change, or a
/// different expected hash, is hashed again. Installs and repairs never use this cache.
/// </summary>
internal sealed class VerifiedFileCache
{
    // A proof is trusted only when the file was already older than two seconds when it was hashed: a file rewritten right after the proof can carry the same time stamp.
    private sealed record Entry(long Size, long Ticks, string Sha256, long VerifiedAt);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VerifiedFileCache> Shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly string? _path;
    private Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    private VerifiedFileCache(string? path) { _path = path; }

    /// <summary>A cache that remembers nothing: every file is hashed, as before.</summary>
    internal static VerifiedFileCache None { get; } = new(null);

    internal static VerifiedFileCache For(string dataRoot, string community)
    {
        string path;
        try
        {
            path = PackageFileInventory.SafeFile(dataRoot, "VerifiedFiles/" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(community).ToUpperInvariant()))) + ".json");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return None; }
        return Shared.GetOrAdd(path, key => { var cache = new VerifiedFileCache(key); cache.Load(); return cache; });
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path!)) return;
            var read = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path!));
            // A null or incomplete record is dropped: the file is hashed again.
            if (read is not null) _entries = new Dictionary<string, Entry>(read.Where(pair => pair.Value is { Sha256: not null }), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { _entries = new(StringComparer.OrdinalIgnoreCase); }
    }

    internal bool Matches(string path, ExpectedPackageFile expected)
    {
        if (_path is null) return PackageFileInventory.Matches(path, expected);
        var info = new FileInfo(path);
        if (info.Length != expected.Size) return false;
        var ticks = info.LastWriteTimeUtc.Ticks;
        // A cached identity says nothing about whether the file can be read now (exclusive lock, permissions): open it first, like the hash cache does.
        using var access = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        lock (_lock)
            if (_entries.TryGetValue(path, out var known) && known is not null && known.Sha256 is not null && known.Size == info.Length && known.Ticks == ticks && known.Ticks < known.VerifiedAt - TimeSpan.TicksPerSecond * 2 && known.Sha256.Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        if (!PackageFileInventory.Matches(path, expected)) return false;
        lock (_lock) { _entries[path] = new Entry(info.Length, ticks, expected.Sha256, DateTime.UtcNow.Ticks); _dirty = true; }
        return true;
    }

    /// <summary>Writes what was learned; a failure only means the files are hashed again next time.</summary>
    internal void Save()
    {
        if (_path is null) return;
        byte[] bytes;
        lock (_lock)
        {
            if (!_dirty) return;
            bytes = JsonSerializer.SerializeToUtf8Bytes(_entries);
            _dirty = false;
        }
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, _path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { lock (_lock) _dirty = true; }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

/// <summary>Files the app installed itself, recorded after a committed install. This is what makes the check
/// independent of any hard-coded version: an update changes the receipt, never the app.</summary>
internal sealed record StoredPackageReceipt(
    string PackageId,
    string ArchiveHash,
    string Version,
    DateTime InstalledAtUtc,
    IReadOnlyList<ExpectedPackageFile> Files) : IReadOnlyList<ExpectedPackageFile>
{
    public int Count => Files.Count;
    public ExpectedPackageFile this[int index] => Files[index];
    public IEnumerator<ExpectedPackageFile> GetEnumerator() => Files.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Files.GetEnumerator();
}

internal static class PackageInstallReceipts
{
    private sealed record Receipt(string Community, Dictionary<string, List<ExpectedPackageFile>> Packages, Dictionary<string, ReceiptMeta>? Metadata = null);
    private sealed record ReceiptMeta(string ArchiveHash, string Version, DateTime InstalledAtUtc);

    private static string ReceiptPath(string dataRoot, string community) => PackageFileInventory.SafeFile(dataRoot,
        "PackageIntegrity/" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(community).ToUpperInvariant()))) + ".receipts.json");

    internal static Dictionary<string, StoredPackageReceipt> Read(string dataRoot, string community)
    {
        var path = ReceiptPath(dataRoot, community);
        var empty = new Dictionary<string, StoredPackageReceipt>(StringComparer.Ordinal);
        if (!File.Exists(path)) return empty;
        try
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path));
            if (receipt is null || receipt.Community is null || receipt.Packages is null || !receipt.Community.Equals(Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase)) return empty;
            // Syntactically valid but structurally invalid JSON (null lists, files, paths, hashes) loses the shortcut, never certifies anything.
            if (receipt.Packages.Any(package => package.Key is null || package.Value is null)) return empty;
            foreach (var file in receipt.Packages.Values.SelectMany(list => list))
                if (file is null || file.Path is null || file.Sha256 is null || PackageFileInventory.Normalize(file.Path) != file.Path || file.Size < 0 || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)) return empty;
            
            var result = new Dictionary<string, StoredPackageReceipt>(StringComparer.Ordinal);
            foreach (var (id, files) in receipt.Packages)
            {
                var meta = receipt.Metadata?.GetValueOrDefault(id);
                result[id] = new StoredPackageReceipt(id, meta?.ArchiveHash ?? string.Empty, meta?.Version ?? string.Empty, meta?.InstalledAtUtc ?? DateTime.MinValue, files);
            }
            return result;
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException)
        { return empty; } // an unreadable receipt only loses the shortcut; the known inventories still apply
    }

    internal static void Record(string dataRoot, string community, string id, IEnumerable<ExpectedPackageFile> files, string archiveHash = "", string version = "", Action<string, byte[]>? persist = null)
    {
        var existing = Read(dataRoot, community);
        var incoming = files.ToList();
        // One id may be installed from several roots in separate calls; replace only the roots delivered now.
        var roots = incoming.Select(file => file.Path.Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = existing.GetValueOrDefault(id)?.Files.Where(file => !roots.Contains(file.Path.Split('/')[0])) ?? [];
        var combinedFiles = kept.Concat(incoming).ToList();

        var packagesMap = existing.ToDictionary(pair => pair.Key, pair => pair.Value.Files.ToList(), StringComparer.Ordinal);
        packagesMap[id] = combinedFiles;

        var metaMap = existing.ToDictionary(pair => pair.Key, pair => new ReceiptMeta(pair.Value.ArchiveHash, pair.Value.Version, pair.Value.InstalledAtUtc), StringComparer.Ordinal);
        metaMap[id] = new ReceiptMeta(archiveHash, version, DateTime.UtcNow);

        var destination = ReceiptPath(dataRoot, community);
        var receiptObj = new Receipt(Path.GetFullPath(community), packagesMap, metaMap);
        if (persist is not null) { persist(destination, JsonSerializer.SerializeToUtf8Bytes(receiptObj)); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, receiptObj); output.Flush(true); }
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

/// <summary>Only application-authorized generated/updated files can depart from the original archive hashes.</summary>
internal static class PackageIntegrityOverrides
{
    private sealed record Receipt(string Community, Dictionary<string, ExpectedPackageFile> Files);
    private static readonly HashSet<string> OverrideNames = new(StringComparer.OrdinalIgnoreCase) { "layout.json", "manifest.json", "sound.xml", "SoundMappings.xml", "everywhere_all.json" };
    internal static bool CanOverride(string path) => OverrideNames.Contains(Path.GetFileName(path));
    internal static void Reconcile(string dataRoot, string community, IEnumerable<(string Key, string PhysicalPath)> touchedFiles, Action<string, byte[]> persist)
    {
        var values = Read(dataRoot, community); var changed = false;
        foreach (var (key, path) in touchedFiles)
        {
            if (values.TryGetValue(key, out var expected) && (!File.Exists(path) || !PackageFileInventory.Matches(path, expected)))
                changed |= values.Remove(key);
        }
        if (changed) persist(ReceiptPath(dataRoot, community), JsonSerializer.SerializeToUtf8Bytes(new Receipt(Path.GetFullPath(community), values)));
    }
    private static string ReceiptPath(string dataRoot, string community) => PackageFileInventory.SafeFile(dataRoot,
        "PackageIntegrity/" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(community).ToUpperInvariant()))) + ".json");
    internal static Dictionary<string, ExpectedPackageFile> Read(string dataRoot, string community)
    {
        var path = ReceiptPath(dataRoot, community);
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid package verification receipt.");
        if (string.IsNullOrWhiteSpace(receipt.Community) || receipt.Files is null ||
            !receipt.Community.Equals(Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase) || receipt.Files.Any(pair =>
            pair.Value is null || pair.Key != pair.Value.Path || !CanOverride(pair.Key) || PackageFileInventory.Normalize(pair.Key) != pair.Key ||
            pair.Value.Size < 0 || pair.Value.Sha256 is null || pair.Value.Sha256.Length != 64 || !pair.Value.Sha256.All(Uri.IsHexDigit))) throw new InvalidDataException("Invalid package verification receipt.");
        return new(receipt.Files, StringComparer.OrdinalIgnoreCase);
    }
    internal static void Record(string dataRoot, string community, IEnumerable<string> authorizedFiles, Action<string, byte[]>? persist = null)
    {
        var files = new List<ExpectedPackageFile>();
        foreach (var file in authorizedFiles)
        {
            var relative = RelativePath(community, file);
            if (!CanOverride(relative)) continue;
            var safe = PackageFileInventory.InstalledFile(community, relative);
            using var stream = new FileStream(safe, FileMode.Open, FileAccess.Read, FileShare.Read);
            files.Add(new(relative, stream.Length, Convert.ToHexString(SHA256.HashData(stream))));
        }
        RecordExpected(dataRoot, community, files, persist);
    }

    // Describe the bytes planned for a committed operation, not whatever a later external update put on disk.
    internal static ExpectedPackageFile Describe(string community, string file, byte[] content)
    {
        var relative = RelativePath(community, file);
        if (!CanOverride(relative)) throw new IOException("Unsupported integrity receipt target: " + relative);
        return new(relative, content.LongLength, Convert.ToHexString(SHA256.HashData(content)));
    }

    private static string RelativePath(string community, string file)
    {
        var resolved = SoundXmlTargetDiscovery.ResolveCommunity(community);
        var fullFile = Path.GetFullPath(file);
        // A Store LocalCache junction gives the same file a logical and a physical
        // Community path. Preserve the explicitly named package before considering
        // reverse lookup of an external linked package. This is not write authority:
        // the selected package and every nested path still pass the normal guards.
        foreach (var root in new[] { Path.GetFullPath(community), resolved }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!fullFile.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = PackageFileInventory.Normalize(Path.GetRelativePath(root, fullFile));
            var parts = candidate.Split('/', 2);
            if (parts.Length != 2) throw new IOException("Authorized metadata must belong to a Community package: " + file);
            var physical = Paths.CommunityPackagePaths.Package(community, parts[0]).PhysicalPath;
            _ = PackageFileInventory.SafeFile(physical, parts[1]);
            return candidate;
        }

        string? relative = null;
        foreach (var package in Directory.EnumerateDirectories(resolved))
        {
            string physical;
            try { physical = Paths.CommunityPackagePaths.Package(community, Path.GetFileName(package)).PhysicalPath; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            if (!fullFile.StartsWith(Path.TrimEndingDirectorySeparator(physical) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = Path.GetRelativePath(physical, fullFile).Replace('\\', '/');
            _ = PackageFileInventory.SafeFile(physical, suffix);
            if (relative is not null) throw new IOException("Authorized metadata has multiple Community package aliases; use its logical package path: " + file);
            relative = Path.GetFileName(package) + "/" + suffix;
        }
        return relative ?? throw new IOException("Authorized metadata is not in a resolvable Community package: " + file);
    }

    internal static void RecordExpected(string dataRoot, string community, IEnumerable<ExpectedPackageFile> files, Action<string, byte[]>? persist = null)
    {
        var values = Read(dataRoot, community);
        foreach (var file in files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Path) || PackageFileInventory.Normalize(file.Path) != file.Path ||
                !CanOverride(file.Path) || file.Size < 0 || file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid committed integrity receipt.");
            // A case-insensitive replacement must keep the serialized key and Path identical.
            values.Remove(file.Path);
            values.Add(file.Path, file);
        }
        var destination = ReceiptPath(dataRoot, community);
        if (persist is not null) { persist(destination, JsonSerializer.SerializeToUtf8Bytes(new Receipt(Path.GetFullPath(community), values))); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, new Receipt(Path.GetFullPath(community), values)); output.Flush(true); }
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
