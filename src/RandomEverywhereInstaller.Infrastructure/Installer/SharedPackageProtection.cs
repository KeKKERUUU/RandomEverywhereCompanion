using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Prevents known country overlays from downgrading shared HEMS objects. RULE (docs/decisions/0016): only the HEMS Objects pack writes this root; the copy in any other 68ponyGT pack is never installed.</summary>
internal sealed class SharedPackageProtection
{
    public const string PackageName = "68ponygt-actionpack-std-objects";
    private static readonly Lazy<SharedPackageProtection> Embedded = new(LoadEmbedded);
    private readonly Dictionary<string, Fingerprint> _canonical = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Fingerprint>> _older = new(StringComparer.OrdinalIgnoreCase);
    public static SharedPackageProtection Default => Embedded.Value;
    internal int CanonicalCount => _canonical.Count;
    internal sealed record Repair(string RelativePath, string? LocalSource)
    {
        internal string PhysicalPackage { get; init; } = string.Empty;
    }

    internal IReadOnlyList<Repair> InspectRepairs(string packageRoot)
    {
        var logicalRoot = Path.GetFullPath(packageRoot);
        packageRoot = ResolveInstalledRoot(logicalRoot);
        if (!Directory.Exists(packageRoot)) return [];
        var verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var older = new List<string>();
        var absent = new List<string>();
        foreach (var pair in _canonical)
        {
            // These are generated after repair, not restored from a historical package.
            if (pair.Key is "layout.json" or "manifest.json") continue;
            var path = SafePath(packageRoot, pair.Key);
            if (!File.Exists(path)) { absent.Add(pair.Key); continue; }
            var size = new FileInfo(path).Length;
            var candidates = _older.TryGetValue(pair.Key, out var knownOlder) ? knownOlder : [];
            if (size != pair.Value.Size && !candidates.Any(item => item.Size == size)) continue;
            var hash = Hash(path);
            if (hash.Equals(pair.Value.Hash, StringComparison.OrdinalIgnoreCase)) verified.TryAdd(hash, path);
            else if (candidates.Any(item => item.Size == size && item.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))) older.Add(pair.Key);
            // Unknown versions and user modifications are not downgraded on assumptions.
        }
        // Missing-file inference requires positive evidence of this known package baseline.
        if (verified.Count > 0) older.AddRange(absent);
        RequireSameRoot(logicalRoot, packageRoot);
        return older.Select(relative => new Repair(relative, verified.GetValueOrDefault(_canonical[relative].Hash)) { PhysicalPackage = packageRoot }).ToArray();
    }

    internal void StageLocalRepairs(string packageRoot, string stagingRoot, IReadOnlyList<Repair> repairs)
    {
        foreach (var repair in repairs)
        {
            var physical = ResolveInstalledRoot(packageRoot);
            PackagePathException.RequireSameTarget(packageRoot, repair.PhysicalPackage, physical);
            var source = repair.LocalSource;
            var canonical = _canonical[repair.RelativePath];
            if (source is null || !source.StartsWith(physical.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A verified source archive is required to repair shared HEMS objects.");
            source = SafePath(physical, Path.GetRelativePath(physical, source));
            var target = SafePath(stagingRoot, repair.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(source, target, false);
            if (new FileInfo(target).Length != canonical.Size || !Hash(target).Equals(canonical.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Local repair source changed; supply the HEMS Objects ZIP.");
            RequireSameRoot(packageRoot, physical);
        }
    }

    private static string ResolveInstalledRoot(string logicalRoot)
    {
        try
        {
            return Paths.CommunityPackagePaths.Package(Path.GetDirectoryName(Path.GetFullPath(logicalRoot))!, Path.GetFileName(logicalRoot), allowMissing: true).PhysicalPath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new PackagePathException(logicalRoot, error.Message, error); }
    }

    private static void RequireSameRoot(string logical, string physical)
    {
        PackagePathException.RequireSameTarget(logical, physical, ResolveInstalledRoot(logical));
    }

    private static string SafePath(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new PackagePathException(path, "Repair path escaped package root.");
        var ancestorLink = CompanionStoragePaths.FindLink(fullRoot);
        if (ancestorLink is not null) throw new PackagePathException(ancestorLink, "Repair root follows an unsupported link.");
        for (string? current = path; current is not null && current.Length >= fullRoot.Length; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new PackagePathException(current, "Nested package links are not supported for repair."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    internal SharedPackageProtection(Stream json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1 || root.GetProperty("package").GetString() != PackageName)
            throw new InvalidDataException("Unsupported shared-package fingerprint.");
        foreach (var entry in root.GetProperty("canonicalFiles").EnumerateArray())
        {
            var (path, fingerprint) = Parse(entry);
            _canonical.Add(path, fingerprint);
        }
        foreach (var entry in root.GetProperty("olderCounterparts").EnumerateArray())
        {
            var (path, fingerprint) = Parse(entry);
            if (!_canonical.ContainsKey(path)) throw new InvalidDataException("An older fingerprint has no canonical counterpart.");
            if (!_older.TryGetValue(path, out var list)) _older[path] = list = [];
            list.Add(fingerprint);
        }
        if (_canonical.Count == 0) throw new InvalidDataException("Shared-package fingerprint is empty.");
    }

    public bool ShouldCopy(string relative, string incoming, string installed, out string reason)
    {
        reason = "missing-file";
        if (!File.Exists(installed)) return true;
        relative = relative.Replace('\\', '/');
        if (!_canonical.TryGetValue(relative, out var canonical))
        {
            reason = "preserve-unlisted-installed-content";
            return false;
        }
        var installedSize = new FileInfo(installed).Length;
        var candidates = _older.TryGetValue(relative, out var old) ? old : [];
        if (installedSize != canonical.Size && !candidates.Any(item => item.Size == installedSize))
        {
            reason = "preserve-unknown-installed-content";
            return false;
        }
        var installedHash = Hash(installed);
        if (installedHash.Equals(canonical.Hash, StringComparison.OrdinalIgnoreCase))
        {
            reason = "preserve-canonical-installed-content";
            return false;
        }
        if (!candidates.Any(item => item.Size == installedSize && item.Hash.Equals(installedHash, StringComparison.OrdinalIgnoreCase)))
        {
            reason = "preserve-unknown-installed-content";
            return false;
        }
        if (new FileInfo(incoming).Length == canonical.Size && Hash(incoming).Equals(canonical.Hash, StringComparison.OrdinalIgnoreCase))
        {
            reason = "upgrade-known-older-to-canonical";
            return true;
        }
        reason = "incoming-is-not-a-verified-upgrade";
        return false;
    }

    private static SharedPackageProtection LoadEmbedded()
    {
        using var stream = typeof(SharedPackageProtection).Assembly.GetManifestResourceStream("SharedPackageFingerprints.std-objects.json")
            ?? throw new InvalidDataException("Shared-package protection data is missing.");
        return new SharedPackageProtection(stream);
    }

    private static (string Path, Fingerprint Value) Parse(JsonElement element)
    {
        var path = element.GetProperty("path").GetString()!.Replace('\\', '/');
        var size = element.GetProperty("size").GetInt64();
        var hash = element.GetProperty("sha256").GetString()!;
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains(':') ||
            path.Split('/').Any(segment => segment is ".." or "." or "") || size < 0 || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid shared-package fingerprint entry.");
        return (path, new Fingerprint(size, hash));
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private sealed record Fingerprint(long Size, string Hash);
}
