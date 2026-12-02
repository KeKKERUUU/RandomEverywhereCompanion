using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundReceiptDescribesCommittedBytes()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(community, "pack")).FullName;
            var target = Path.Combine(package, "sound.xml");
            File.WriteAllText(target, "original");
            var after = Encoding.UTF8.GetBytes("committed XML bytes");
            var expected = PackageIntegrityOverrides.Describe(community, target, after);
            var receipt = new SoundXmlPatchTransaction.Receipt(Path.GetFullPath(community), 2, [expected]);
            var data = Path.Combine(root, "data");
            var operation = SoundXmlPatchTransaction.Apply(data,
                [new(target, SoundXmlPatchTransaction.Hash(File.ReadAllBytes(target)), after)],
                path => path == target, () => false, CancellationToken.None, receipt: receipt);
            True(SoundXmlIntegrationService.HasPendingRecovery(data), "Commit-before-receipt restart window was not recorded.");
            // A later author/user edit must not be stamped as our authorized patch by receipt replay.
            File.WriteAllText(target, "external new content");
            using var service = new SoundXmlIntegrationService(() => false);
            var result = service.RunAsync(community, data, false, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Applied, result.State);
            Equal(operation, result.BackupDirectory);
            True(result.Messages.Any(message => message.Contains("pack/sound.xml", StringComparison.Ordinal)), "Receipt completion omitted the per-file summary.");
            Equal("external new content", File.ReadAllText(target));
            var stored = PackageIntegrityOverrides.Read(data, community)["pack/sound.xml"];
            Equal(SoundXmlPatchTransaction.Hash(after), stored.Sha256);
            Equal((long)after.Length, stored.Size);
            False(PackageFileInventory.Matches(target, stored), "External edits were incorrectly certified as authorized patch bytes.");
            False(SoundXmlIntegrationService.HasPendingRecovery(data), "Receipt replay remained pending.");
            True(PackageIntegrityOverrides.CanOverride("pack/SOUND.XML"), "Windows metadata names must be case-insensitive.");
            PackageIntegrityOverrides.RecordExpected(data, community, [stored with { Path = "pack/SOUND.XML" }]);
            Equal(1, PackageIntegrityOverrides.Read(data, community).Count);
            var receiptPath = Directory.GetFiles(Path.Combine(data, "PackageIntegrity"), "*.json").Single();
            File.WriteAllText(receiptPath, "{\"Community\":null,\"Files\":null}");
            var invalid = false;
            try { PackageIntegrityOverrides.Read(data, community); }
            catch (InvalidDataException) { invalid = true; }
            True(invalid, "Malformed receipt must be a recoverable data error, not a null-reference crash.");
        }
        finally { Directory.Delete(root, true); }
    }
}
