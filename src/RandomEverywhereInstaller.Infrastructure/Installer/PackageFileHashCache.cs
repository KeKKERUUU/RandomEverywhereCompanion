using System.Security.Cryptography;
using System.Text.Json;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>
/// Thread-safe cache of SHA-256 hashes keyed by path, length, and last-write-time.
/// Timestamps serve only as a performance invalidation hint; they are never version authority.
/// </summary>
internal static class PackageFileHashCache
{
    private sealed record CacheEntry(string Path, long Size, long WriteTimeUtcTicks, string Sha256);
    private sealed record CacheStore(int Version, Dictionary<string, CacheEntry> Entries);

    private static readonly object Sync = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static string? CacheFilePath;

    internal static void Initialize(string dataRoot)
    {
        lock (Sync)
        {
            var path = Path.Combine(dataRoot, "PackageIntegrity", "hash-cache.json");
            if (CacheFilePath == path) return;
            Cache.Clear();
            CacheFilePath = path;
            try
            {
                if (File.Exists(path))
                {
                    var store = JsonSerializer.Deserialize<CacheStore>(File.ReadAllText(path));
                    if (store is { Version: 1, Entries: not null })
                    {
                        foreach (var (key, entry) in store.Entries)
                        {
                            if (entry.Sha256.Length == 64 && entry.Size >= 0)
                                Cache[key] = entry;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Unreadable or corrupted cache starts empty.
            }
        }
    }

    internal static string GetOrComputeHash(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists) throw new FileNotFoundException("File not found for hash calculation", filePath);
        var size = fileInfo.Length;
        var ticks = fileInfo.LastWriteTimeUtc.Ticks;
        var nowTicks = DateTime.UtcNow.Ticks;
        var key = Path.GetFullPath(filePath).ToUpperInvariant();

        // Must open the stream to verify file accessibility (e.g. exclusive locks or permissions) before using cached hash
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        lock (Sync)
        {
            // Do not trust cached hashes for files modified within the timestamp granularity window (< 2 seconds)
            // to guard against the filesystem timestamp collision / racy write problem.
            if (Math.Abs(nowTicks - ticks) >= TimeSpan.FromSeconds(2).Ticks &&
                Cache.TryGetValue(key, out var cached) && cached.Size == size && cached.WriteTimeUtcTicks == ticks)
            {
                return cached.Sha256;
            }
        }

        string hash = Convert.ToHexString(SHA256.HashData(stream));

        lock (Sync)
        {
            Cache[key] = new CacheEntry(key, size, ticks, hash);
        }

        return hash;
    }

    internal static bool Matches(string filePath, long expectedSize, string expectedSha256)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists || fileInfo.Length != expectedSize) return false;
        var actualHash = GetOrComputeHash(filePath);
        return actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static void Persist()
    {
        lock (Sync)
        {
            if (CacheFilePath is null || Cache.Count == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CacheFilePath)!);
                var json = JsonSerializer.Serialize(new CacheStore(1, Cache));
                File.WriteAllText(CacheFilePath, json);
            }
            catch (Exception)
            {
                // Best-effort cache persistence.
            }
        }
    }

    internal static void Clear()
    {
        lock (Sync)
        {
            Cache.Clear();
            CacheFilePath = null;
        }
    }
}

