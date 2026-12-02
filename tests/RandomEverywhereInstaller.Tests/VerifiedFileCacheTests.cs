using System.Security.Cryptography;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void VerifiedFileCacheSkipsUnchangedFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Path.Combine(root, "Community"); Directory.CreateDirectory(community);
            var data = Path.Combine(root, "data");
            var file = Path.Combine(community, "package.bin");
            File.WriteAllText(file, "original content");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
            var expected = new ExpectedPackageFile("package/package.bin", new FileInfo(file).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

            var cache = VerifiedFileCache.For(data, community);
            True(cache.Matches(file, expected), "A file with the expected hash must verify");
            cache.Save();
            True(Directory.EnumerateFiles(Path.Combine(data, "VerifiedFiles"), "*.json").Any(), "What was proven must be remembered on disk");

            // Same size, same time, different bytes: the remembered proof is trusted (that is the point of the cache).
            var time = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "OriginAL content");
            File.SetLastWriteTimeUtc(file, time);
            True(cache.Matches(file, expected), "An unchanged size and time keep the remembered proof");

            // A new modification time means the file is hashed again, and a wrong content fails.
            File.SetLastWriteTimeUtc(file, time.AddMinutes(3));
            True(!cache.Matches(file, expected), "A file touched after the proof must be hashed again and rejected when it differs");

            // A different size fails at once, and a different expected hash is never answered from the cache.
            File.WriteAllText(file, "original content");
            File.SetLastWriteTimeUtc(file, time);
            True(cache.Matches(file, expected), "The restored content must verify again");
            True(!cache.Matches(file, expected with { Sha256 = new string('0', 64) }), "Another expected hash must not be answered by the proof of this one");
            True(!cache.Matches(file, expected with { Size = expected.Size + 1 }), "A different size must fail");
            True(!VerifiedFileCache.None.Matches(file, expected with { Sha256 = new string('0', 64) }), "The cache-less verifier hashes every file");
        }
        finally { Directory.Delete(root, true); }
    }
}
