using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

// Issues 141-145 of the pre-stable audit.
internal static partial class Program
{
    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static void WarmedCacheDoesNotCertifyAnUnreadableFile()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var data = Path.Combine(root, "data"); var community = Path.Combine(root, "Community"); Directory.CreateDirectory(community);
            var file = Path.Combine(community, "a.txt");
            File.WriteAllText(file, "payload");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
            var expected = new ExpectedPackageFile("a.txt", new FileInfo(file).Length, Sha("payload"));
            var cache = VerifiedFileCache.For(data, community);
            True(cache.Matches(file, expected) && cache.Matches(file, expected), "141 C01: an unchanged readable file is verified, and the warmed fast path keeps working");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { cache.Matches(file, expected); throw new InvalidOperationException("The locked file was certified from the cache"); }
                catch (IOException) { }
                var report = PackageFileInventory.InspectReceipt([new ExpectedPackageFile("pkg/a.txt", expected.Size, expected.Sha256)], community, cache);
                True(report.Verdict != IntegrityVerdict.ReceiptExact, "141 C02: a locked ordinary file is not reported as an exact receipt");
            }
            True(cache.Matches(file, expected), "141 C03: after unlocking the next check succeeds");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void StructurallyInvalidIntegrityJsonIsDiscarded()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var data = Path.Combine(root, "data"); var community = Path.Combine(root, "Community"); Directory.CreateDirectory(community);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(community).ToUpperInvariant())));
            var receiptFile = PackageFileInventory.SafeFile(data, "PackageIntegrity/" + hash + ".receipts.json");
            Directory.CreateDirectory(Path.GetDirectoryName(receiptFile)!);
            var c = System.Text.Json.JsonSerializer.Serialize(Path.GetFullPath(community));
            var good = "{\"path\":\"pkg/a.txt\",\"size\":1,\"sha256\":\"" + new string('a', 64) + "\"}";
            foreach (var json in new[] { "null", "{}", "{\"Community\":null,\"Packages\":{}}", "{\"Community\":" + c + ",\"Packages\":null}", "{\"Community\":" + c + ",\"Packages\":{\"X\":null}}",
                "{\"Community\":" + c + ",\"Packages\":{\"X\":[null]}}", "{\"Community\":" + c + ",\"Packages\":{\"X\":[{\"Path\":\"pkg/a.txt\",\"Size\":1,\"Sha256\":null}]}}",
                "{\"Community\":" + c + ",\"Packages\":{\"X\":[{\"Path\":null,\"Size\":1,\"Sha256\":\"" + new string('a', 64) + "\"}]}}", "{\"Community\":" + c + ",\"Packages\":{\"X\":5}}" })
            {
                File.WriteAllText(receiptFile, json);
                True(PackageInstallReceipts.Read(data, community).Count == 0, "142 C01/C03: malformed receipt " + json + " is discarded without an exception");
            }
            // The valid control and the verified-file cache.
            PackageInstallReceipts.Record(data, community, "X", [new ExpectedPackageFile("pkg/a.txt", 1, new string('a', 64))]);
            True(PackageInstallReceipts.Read(data, community).ContainsKey("X"), "142 C03: a valid receipt still reads back");
            var file = Path.Combine(community, "a.txt"); File.WriteAllText(file, "payload"); File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
            var cacheFile = PackageFileInventory.SafeFile(data, "VerifiedFiles/" + hash + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            File.WriteAllText(cacheFile, "{" + System.Text.Json.JsonSerializer.Serialize(file) + ":null,\"C:\\\\other\":{\"Size\":1,\"Ticks\":1,\"Sha256\":null,\"VerifiedAt\":1}}");
            var cache = VerifiedFileCache.For(data, community);
            True(cache.Matches(file, new ExpectedPackageFile("a.txt", new FileInfo(file).Length, Sha("payload"))), "142 C02: a null cache entry is dropped and the file is hashed again");
        }
        finally { Directory.Delete(root, true); }
    }

    private static string MappingPackage(string community, string package = "pkg")
    {
        var sound = Path.Combine(community, package, "SimObjects", "Airplanes", "ems", "Sound");
        Directory.CreateDirectory(sound);
        File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(("CPLANDREW1", "AND.cpl.good")));
        File.WriteAllText(Path.Combine(sound, "AND.cpl.good.wav"), "fixture");
        return sound;
    }

    private static void MappingWithoutLocalVarIsRepaired()
    {
        foreach (var damaged in new[] { "<SoundList category=\"B\"><Sound FileName=\"AND.cpl.good\"/></SoundList>", "<SoundList category=\"B\"><Sound LocalVar=\"\" FileName=\"AND.cpl.good\"/></SoundList>", "<SoundList category=\"B\"><Sound LocalVar=\"  \" FileName=\"AND.cpl.good\"/></SoundList>" })
        {
            var community = CreateTemporaryDirectory();
            try
            {
                var sound = MappingPackage(community); var target = Path.Combine(sound, "SoundMappings.xml");
                File.WriteAllText(target, damaged);
                var run = SoundMappingGenerator.Generate(community);
                True(run.Created is [{ Repaired: true, Sounds: 1 }], "143 C01/C04: " + damaged + " is repaired");
                var backup = Directory.GetFiles(sound, "SoundMappings.xml.invalid-*.bak");
                True(backup.Length == 1 && File.ReadAllText(backup[0]) == damaged, "143 C02: the invalid original is kept aside");
                True(MissionSoundCheck.Inspect(community) is { MappingValid: true, Missing.Count: 0 }, "143 C02: the runtime accepts the new mapping");
                var valid = File.ReadAllText(target);
                True(SoundMappingGenerator.Generate(community).Created.Count == 0 && File.ReadAllText(target) == valid, "143 C03: a valid mapping is kept byte for byte and generation is idempotent");
            }
            finally { Directory.Delete(community, true); }
        }
    }

    private static void MappingGeneratorRefusesLinksInsideThePackage()
    {
        foreach (var linked in new[] { "SimObjects", "Airplanes", "ems", "Sound" })
        {
            var community = CreateTemporaryDirectory();
            try
            {
                var external = Directory.CreateDirectory(Path.Combine(community, "..", "external-" + Guid.NewGuid().ToString("N")[..8])).FullName;
                string? linkPath = null;
                try
                {
                    var package = Path.Combine(community, "pkg"); var real = Path.Combine(external, "real");
                    var sound = Path.Combine(real, "SimObjects", "Airplanes", "ems", "Sound"); Directory.CreateDirectory(sound);
                    File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(("CPLANDREW1", "AND.cpl.good"))); File.WriteAllText(Path.Combine(sound, "AND.cpl.good.wav"), "fixture");
                    // The package is a real folder whose chosen level is a link to the external copy.
                    var chain = new[] { "SimObjects", "Airplanes", "ems", "Sound" }; Directory.CreateDirectory(package);
                    var linkParent = package; var targetParent = real;
                    foreach (var part in chain)
                    {
                        if (part == linked) { linkPath = Path.Combine(linkParent, part); CreateTestJunction(linkPath, Path.Combine(targetParent, part)); break; }
                        Directory.CreateDirectory(Path.Combine(linkParent, part)); linkParent = Path.Combine(linkParent, part); targetParent = Path.Combine(targetParent, part);
                    }
                    var report = SoundMappingGenerator.Generate(community);
                    True(report.Created.Count == 0 && !File.Exists(Path.Combine(sound, "SoundMappings.xml")), "144 C01/C02: a link at " + linked + " inside the package never receives a mapping");
                    True(Directory.GetFiles(sound).Length == 2, "144 C02: the external target is untouched");
                }
                finally { if (linkPath is not null && Directory.Exists(linkPath)) Directory.Delete(linkPath, false); Directory.Delete(external, true); }
            }
            finally { Directory.Delete(community, true); }
        }
        var ok = CreateTemporaryDirectory();
        try { MappingPackage(ok); True(SoundMappingGenerator.Generate(ok).Created.Count == 1, "144 C03: an ordinary package is still mapped"); }
        finally { Directory.Delete(ok, true); }
    }
}
