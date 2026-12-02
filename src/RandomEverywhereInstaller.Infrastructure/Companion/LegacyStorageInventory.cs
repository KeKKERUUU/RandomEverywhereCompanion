using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record LegacyStorageLocation(string Kind, string Path, bool RecoveryNeedsReview, string? Warning = null);

/// <summary>Read-only inventory of exact historical application paths; never traverses their contents.</summary>
public static class LegacyStorageInventory
{
    public static IReadOnlyList<LegacyStorageLocation> Inspect(string community, string localAppData, IEnumerable<string> previousRoots)
    {
        const string runtime = "RandomAndEverywhereInstaller";
        var candidates = new List<(string Kind, string Path, bool Recovery)>();
        if (!string.IsNullOrWhiteSpace(community))
        {
            var full = Path.GetFullPath(community);
            var parent = Path.GetDirectoryName(full);
            candidates.Add(("Sessions", Path.Combine(full, "." + runtime, "Sessions"), true));
            if (parent is not null)
            {
                candidates.Add(("Sessions", Path.Combine(parent, "." + runtime, "Sessions"), true));
                candidates.Add(("MissionDownloads", Path.Combine(parent, ".RandomEverywhereCompanion", "MissionDownloads"), false));
                candidates.Add(("Audio", Path.Combine(parent, ".RandomEverywhereCompanion", "Audio"), false));
            }
        }
        candidates.Add(("Sessions", Path.Combine(localAppData, runtime, "Sessions"), true));
        candidates.Add(("Logs", Path.Combine(localAppData, runtime, "Logs"), false));
        candidates.AddRange(previousRoots.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => ("Previous", p, false)));
        var result = new List<LegacyStorageLocation>();
        foreach (var candidate in candidates.DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Path.IsPathFullyQualified(candidate.Path)) throw new IOException("Historical data path is not absolute.");
                if (!Directory.Exists(candidate.Path) && new DirectoryInfo(candidate.Path).LinkTarget is null) continue;
                var physical = SoundXmlTargetDiscovery.ResolveCommunity(candidate.Path);
                CompanionStoragePaths.RejectLinks(physical);
                if (Directory.Exists(physical) && Directory.EnumerateFileSystemEntries(physical).Any())
                    result.Add(new(candidate.Kind, physical, candidate.Recovery));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { result.Add(new(candidate.Kind, candidate.Path, candidate.Recovery, error.Message)); }
        }
        return result;
    }
}
