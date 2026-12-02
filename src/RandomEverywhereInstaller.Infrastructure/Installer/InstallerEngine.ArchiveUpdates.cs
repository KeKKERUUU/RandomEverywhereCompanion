using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

public enum ArchiveUpdateVerdict { NotInstalled, Current, Older, Update }

/// <summary>An archive found for an installed package and what it means for the installed copy.</summary>
public sealed record ArchiveUpdateCandidate(PackageScanResult Package, ArchiveUpdateVerdict Verdict, string ArchiveHash, string Reason);

public sealed partial class InstallerEngine
{
    private string InstalledArchivesPath => Path.Combine(DataStorageRoot, "PackageIntegrity", "installed-archives.json");

    private Dictionary<string, string> ReadInstalledArchives()
    {
        try
        {
            return File.Exists(InstalledArchivesPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(InstalledArchivesPath)) ?? []
                : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>The archive of each package this app installed is remembered by its hash, so the same file never reads as an update again.</summary>
    public void RememberInstalledArchives(IEnumerable<ArchiveUpdateCandidate> installed)
    {
        var known = ReadInstalledArchives();
        foreach (var item in installed) known[item.Package.Definition.Id] = item.ArchiveHash;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(InstalledArchivesPath)!);
            File.WriteAllText(InstalledArchivesPath, JsonSerializer.Serialize(known));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Compares the archives that belong to an installed package with the installed copy: new version, same version, or older.</summary>
    public async Task<IReadOnlyList<ArchiveUpdateCandidate>> FindArchiveUpdatesAsync(
        IReadOnlyCollection<string> archivePaths,
        SimulatorType simulator,
        string communityPath,
        IProgress<InstallerProgress> progress,
        CancellationToken cancellationToken)
    {
        if (archivePaths.Count == 0) return [];
        var scans = await ScanPackagesAsync(archivePaths, simulator, progress, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var community = ValidateCommunityPath(communityPath, requireWrite: false);
            var remembered = ReadInstalledArchives();
            var result = new List<ArchiveUpdateCandidate>();
            foreach (var scan in scans.Where(item => item.CanInstall && item.ArchivePath is not null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string hash;
                using (var stream = new FileStream(scan.ArchivePath!, FileMode.Open, FileAccess.Read, FileShare.Read)) hash = Convert.ToHexString(SHA256.HashData(stream));
                var report = FileInventories.Inspect(scan.Definition.Id, community, DataStorageRoot);
                var (verdict, reason) = JudgeArchive(report, hash, remembered.GetValueOrDefault(scan.Definition.Id),
                    FileInventories.Variants.FirstOrDefault(variant => variant.Id == scan.Definition.Id && variant.ArchiveHash.Equals(hash, StringComparison.OrdinalIgnoreCase)),
                    () => ArchiveMatchesInstalled(scan, community, cancellationToken));
                result.Add(new ArchiveUpdateCandidate(scan, verdict, hash, reason));
            }
            // An archive proven identical to the installed files is remembered, so the next check does not read it again.
            RememberInstalledArchives(result.Where(item => item.Verdict == ArchiveUpdateVerdict.Current && item.Reason.StartsWith("installed files are identical", StringComparison.Ordinal)));
            return (IReadOnlyList<ArchiveUpdateCandidate>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>True when every file the archive would install is already on disk with the same size and bytes.
    /// This is the proof that does not depend on how the package got there (this app, manual copy, another tool, an older app).</summary>
    private bool ArchiveMatchesInstalled(PackageScanResult scan, string community, CancellationToken token)
    {
        try
        {
            using var archive = ArchivePackageInspector.Open(scan.ArchivePath!);
            var compared = 0;
            foreach (var root in scan.Roots)
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                var normalized = ArchivePackageInspector.ValidateEntry(entry);
                if (string.IsNullOrEmpty(normalized) || entry.IsDirectory) continue;
                var relative = ArchiveDestination(scan, root, normalized);
                if (string.IsNullOrEmpty(relative)) continue;
                var logical = root.FolderName + "/" + relative.Replace('\\', '/');
                if (PackageIntegrityOverrides.CanOverride(logical)) continue;
                // RULE (docs/decisions/0016): only the HEMS Objects pack owns the shared std-objects; the copy that every other 68ponyGT archive carries is never installed, so it is no evidence either way.
                if (!scan.Definition.Id.Equals("H145_HEMS_OBJECTS", StringComparison.OrdinalIgnoreCase) && logical.StartsWith(SharedPackageProtection.PackageName + "/", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var path = PackageFileInventory.InstalledFile(community, logical);
                    if (!File.Exists(path)) { if (PackageFileInventory.IsArchiveDocument(logical)) continue; return false; }
                    if (new FileInfo(path).Length != entry.Size) return false;
                    byte[] installedHash, archiveHash;
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) installedHash = SHA256.HashData(file);
                    using (var stream = entry.OpenEntryStream()) archiveHash = SHA256.HashData(stream);
                    if (!installedHash.AsSpan().SequenceEqual(archiveHash)) return false;
                    compared++;
                }
                catch (Exception error) when (PackageFileInventory.IsStoreProtected(error)) { compared++; /* only the simulator can read it: not evidence of a difference */ }
            }
            return compared > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InstallerException) { return false; }
    }

    internal static (ArchiveUpdateVerdict, string) JudgeArchive(PackageIntegrityReport installed, string archiveHash, string? rememberedHash, PackageInventoryVariant? knownArchive, Func<bool>? contentMatches = null)
    {
        if (!installed.Present) return (ArchiveUpdateVerdict.NotInstalled, "not installed");
        if (rememberedHash is not null && rememberedHash.Equals(archiveHash, StringComparison.OrdinalIgnoreCase) && installed.Verdict != IntegrityVerdict.Incomplete)
            return (ArchiveUpdateVerdict.Current, "installed from this archive");
        if (contentMatches?.Invoke() == true) return (ArchiveUpdateVerdict.Current, "installed files are identical to the archive");
        if (installed.Verdict == IntegrityVerdict.Incomplete) return (ArchiveUpdateVerdict.Update, "installed copy is incomplete");
        if (installed.Outdated) return (ArchiveUpdateVerdict.Update, "installed files are older than the archive");
        if (installed.VariantHash.Equals(archiveHash, StringComparison.OrdinalIgnoreCase) && installed.Verdict == IntegrityVerdict.Exact)
            return (ArchiveUpdateVerdict.Current, "same version");
        if (knownArchive is not null)
        {
            if (installed.Verdict == IntegrityVerdict.Exact && installed.VariantDate is { } installedDate && knownArchive.ArchiveDate is { } archiveDate)
                return archiveDate > installedDate ? (ArchiveUpdateVerdict.Update, "newer known version") : (ArchiveUpdateVerdict.Older, "older known version");
            return (ArchiveUpdateVerdict.Current, "installed copy is newer or customized");
        }
        // An archive no inventory knows, and nothing says it is the installed one: it is a newer download.
        return (ArchiveUpdateVerdict.Update, "archive version not known to the app");
    }
}
