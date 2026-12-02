using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void LegacyStorageIsReadOnly()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var sessions = Directory.CreateDirectory(Path.Combine(root, ".RandomAndEverywhereInstaller", "Sessions", "old-operation")).FullName;
            var backup = Path.Combine(sessions, "backup.bin");
            File.WriteAllText(backup, "recovery evidence");
            var audio = Directory.CreateDirectory(Path.Combine(root, ".RandomEverywhereCompanion", "Audio")).FullName;
            File.WriteAllText(Path.Combine(audio, "voice.onnx"), "voice");
            var unrelated = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
            File.WriteAllText(Path.Combine(unrelated, "private.txt"), "not inventoried");
            var result = LegacyStorageInventory.Inspect(community, Path.Combine(root, "AppData"), []);
            Equal(2, result.Count);
            True(result.Any(p => p.Kind == "Sessions" && p.RecoveryNeedsReview), "Legacy recovery was not identified.");
            True(result.Any(p => p.Path == audio), "Legacy audio was not identified.");
            Equal("recovery evidence", File.ReadAllText(backup));
            True(!Directory.Exists(Path.Combine(root, "AppData")), "Inventory created a missing directory.");
            True(!result.Any(p => p.Path.Contains("unrelated", StringComparison.Ordinal)), "Inventory swept unrelated folders.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void LegacyStoreAudioMigration()
    {
        var root = CreateTemporaryDirectory();
        var cacheLink = Path.Combine(root, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache");
        string? nested = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheLink)!);
            var physical = Directory.CreateDirectory(Path.Combine(root, "physical-store")).FullName;
            CreateTestJunction(cacheLink, physical);
            var source = Directory.CreateDirectory(Path.Combine(cacheLink, "Packages", ".RandomEverywhereCompanion", "Audio")).FullName;
            File.WriteAllText(Path.Combine(source, "voice.onnx"), "legacy model");
            File.WriteAllText(Path.Combine(source, "voice-settings.json"), "legacy preferences");
            var destination = Path.Combine(root, "new-audio");
            var result = VerifiedDataMigration.CopyAudio(source, destination, CancellationToken.None);
            Equal(2, result.Copied);
            Equal("legacy model", File.ReadAllText(Path.Combine(destination, "voice.onnx")));
            Equal("legacy preferences", File.ReadAllText(Path.Combine(destination, "voice-settings.json")));
            Equal("legacy model", File.ReadAllText(Path.Combine(source, "voice.onnx")));
            var external = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
            File.WriteAllText(Path.Combine(external, "private.txt"), "do not follow");
            nested = Path.Combine(source, "nested-link");
            CreateTestJunction(nested, external);
            var rejected = false;
            var next = Path.Combine(root, "blocked-destination");
            try { VerifiedDataMigration.CopyAudio(source, next, CancellationToken.None); }
            catch (IOException) { rejected = true; }
            True(rejected && !Directory.Exists(next), "Legacy migration followed a nested link or wrote before preflight.");
            rejected = false;
            try { RandomEverywhereInstaller.Storage.CompanionStoragePaths.ValidateRoot(source); }
            catch (IOException) { rejected = true; }
            True(rejected, "Read-only migration exception relaxed runtime destination guards.");
        }
        finally
        {
            if (nested is not null && Directory.Exists(nested)) Directory.Delete(nested);
            if (Directory.Exists(cacheLink)) Directory.Delete(cacheLink);
            Directory.Delete(root, true);
        }
    }

    private static void VerifiedMigrationPreservesData()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var destination = Path.Combine(root, "destination");
            var missingSource = Path.Combine(root, "missing-source");
            var unavailableRejected = false;
            try { VerifiedDataMigration.Copy(missingSource, destination, CancellationToken.None); }
            catch (DirectoryNotFoundException) { unavailableRejected = true; }
            catch (FileNotFoundException) { unavailableRejected = true; }
            True(unavailableRejected && !Directory.Exists(destination), "Missing configured source was treated as an empty successful migration.");
            var firstUse = VerifiedDataMigration.Copy(missingSource, Path.Combine(root, "first-use"), CancellationToken.None, allowMissingSource: true);
            Equal(0, firstUse.Copied + firstUse.Reused);
            Directory.CreateDirectory(Path.Combine(source, "Audio"));
            File.WriteAllText(Path.Combine(source, "Audio", "voice.onnx"), "model fixture");
            File.WriteAllText(Path.Combine(source, "notes.txt"), "user data");
            File.WriteAllText(Path.Combine(source, "settings.json"), "bootstrap preserved separately");
            var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
            using var cancellation = new CancellationTokenSource();
            var cancelled = false;
            try { VerifiedDataMigration.Copy(source, destination, cancellation.Token, _ => cancellation.Cancel()); }
            catch (OperationCanceledException) { cancelled = true; }
            True(cancelled, "Cancellation did not interrupt migration.");
            True(before.All(p => File.ReadAllBytes(p.Key).SequenceEqual(p.Value)), "Cancellation changed source data.");
            var resumed = VerifiedDataMigration.Copy(source, destination, CancellationToken.None);
            Equal(2, resumed.Copied + resumed.Reused);
            True(resumed.Reused > 0, "Retry did not reuse a verified copy.");
            True(File.ReadAllText(resumed.JournalPath).Contains("Verified", StringComparison.Ordinal), "Migration lacks durable verified summary.");
            True(!File.Exists(Path.Combine(destination, "settings.json")), "Bootstrap file bypassed settings relocation.");
            Equal("model fixture", File.ReadAllText(Path.Combine(destination, "Audio", "voice.onnx")));
            File.WriteAllText(Path.Combine(destination, "notes.txt"), "destination customization");
            var rejected = false;
            try { VerifiedDataMigration.Copy(source, destination, CancellationToken.None); }
            catch (IOException) { rejected = true; }
            True(rejected, "Conflicting destination was accepted.");
            Equal("destination customization", File.ReadAllText(Path.Combine(destination, "notes.txt")));
            True(before.All(p => File.ReadAllBytes(p.Key).SequenceEqual(p.Value)), "Migration removed or modified original data.");
            rejected = false;
            try { VerifiedDataMigration.Copy(source, Path.Combine(source, "nested"), CancellationToken.None); }
            catch (IOException) { rejected = true; }
            True(rejected && !Directory.Exists(Path.Combine(source, "nested")), "Overlapping migration wrote inside its source.");
            var changingDestination = Path.Combine(root, "changing-destination");
            rejected = false;
            try
            {
                VerifiedDataMigration.Copy(source, changingDestination, CancellationToken.None,
                    _ => File.WriteAllText(Path.Combine(source, "created-during-copy.txt"), "new user data"));
            }
            catch (IOException) { rejected = true; }
            True(rejected, "Migration authorized switching despite a new uncopied source file.");
            Equal("new user data", File.ReadAllText(Path.Combine(source, "created-during-copy.txt")));
            var pendingJournal = Directory.GetFiles(Path.Combine(changingDestination, ".Migration"), "*.json").Single();
            True(File.ReadAllText(pendingJournal).Contains("Copying", StringComparison.Ordinal), "Failed inventory validation was marked verified.");
            var retry = VerifiedDataMigration.Copy(source, changingDestination, CancellationToken.None);
            Equal(3, retry.Copied + retry.Reused);
            Equal("new user data", File.ReadAllText(Path.Combine(changingDestination, "created-during-copy.txt")));
            var failedDestination = Path.Combine(root, "io-failure-destination");
            var sourceBeforeFailure = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var ioFailed = false;
            try
            {
                VerifiedDataMigration.Copy(source, failedDestination, CancellationToken.None,
                    _ => throw new IOException("Injected destination I/O failure after a verified file copy"));
            }
            catch (IOException) { ioFailed = true; }
            True(ioFailed && sourceBeforeFailure.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)),
                "Partial migration I/O failure modified source data or returned success.");
            var failedJournal = Directory.GetFiles(Path.Combine(failedDestination, ".Migration"), "*.json").Single();
            True(File.ReadAllText(failedJournal).Contains("Copying", StringComparison.Ordinal), "I/O failure incorrectly recorded a completed migration.");
            var recovered = VerifiedDataMigration.Copy(source, failedDestination, CancellationToken.None);
            True(recovered.Reused > 0 && recovered.Copied + recovered.Reused == 3,
                "Retry after I/O failure did not reuse the verified partial copy and finish remaining files.");
        }
        finally { Directory.Delete(root, true); }
    }
}
