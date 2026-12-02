using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string LocalSetupName = "RandomEverywhereCompanionSetup.exe";
    private const string LocalPortableName = "RandomAndEverywhereCompanion.exe";

    private static string BackupFolderWith(string version, long build, byte[]? setup = null, byte[]? portable = null)
    {
        var directory = CreateTemporaryDirectory();
        setup ??= Encoding.UTF8.GetBytes("setup-bytes-" + build);
        portable ??= Encoding.UTF8.GetBytes("portable-bytes-" + build);
        File.WriteAllBytes(Path.Combine(directory, LocalSetupName), setup);
        File.WriteAllBytes(Path.Combine(directory, LocalPortableName), portable);
        File.WriteAllText(Path.Combine(directory, "latest.json"), "{\"version\":\"" + version + "\",\"build\":" + build + ",\"buildId\":\"a5d6c9caa5\",\"notes\":\"FIXES\","
            + "\"setup\":{\"file\":\"" + LocalSetupName + "\",\"sha256\":\"" + Convert.ToHexString(SHA256.HashData(setup)) + "\",\"size\":" + setup.Length + "},"
            + "\"portable\":{\"file\":\"" + LocalPortableName + "\",\"sha256\":\"" + Convert.ToHexString(SHA256.HashData(portable)) + "\",\"size\":" + portable.Length + "}}");
        return directory;
    }

    private static ApplicationUpdateInfo? LocalCheck(string? folder, string asset, string installed = "1.2.64", long build = 305) =>
        new LocalFolderUpdateService(() => folder, build).CheckForUpdateAsync(Version.Parse(installed), asset, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The backup folder of the next build: offered only when newer, setup for the installed program and the portable exe for the portable one; everything else is silent.</summary>
    private static void LocalFolderUpdateSource()
    {
        var newer = BackupFolderWith("1.2.64", 306);
        var sameBuild = BackupFolderWith("1.2.64", 305);
        var nextVersion = BackupFolderWith("1.2.65", 1);
        var tampered = BackupFolderWith("1.2.64", 306);
        try
        {
            var historic = new LocalFolderUpdateService(() => newer, 511, minimumBuild: 512);
            LocalExpect(historic.CheckForUpdateAsync(new Version(1, 0, 0), LocalSetupName, CancellationToken.None).GetAwaiter().GetResult() is null,
                "A historical local preview must not replace the first public stable.");
            LocalExpect(LocalCheck(newer, LocalSetupName)?.AssetName == LocalSetupName, "the installed program is offered the Setup of a newer build");
            LocalExpect(LocalCheck(newer, LocalPortableName)?.AssetName == LocalPortableName, "the portable program is offered the portable exe, never the Setup");
            LocalExpect(LocalCheck(newer, "Other.exe") is null, "an asset the index does not list is not offered");
            LocalExpect(LocalCheck(sameBuild, LocalSetupName) is null && LocalCheck(newer, LocalSetupName, build: 306) is null, "the same or an older build is not offered");
            LocalExpect(LocalCheck(newer, LocalSetupName, build: 0) is null, "an installed build without a number does not guess an order");
            LocalExpect(LocalCheck(nextVersion, LocalSetupName, build: 0) is not null, "a higher version is offered whatever the build");
            foreach (var silent in new string?[] { null, "", "   ", Path.Combine(newer, "does-not-exist"), CreateTemporaryDirectory() })
                LocalExpect(LocalCheck(silent, LocalSetupName) is null, "an empty, missing or news-less folder answers nothing without failing");
            File.WriteAllText(Path.Combine(tampered, "latest.json"), "{ not json");
            LocalExpect(LocalCheck(tampered, LocalSetupName) is null, "a damaged index is ignored");

            var update = LocalCheck(newer, LocalSetupName)!;
            var destination = Path.Combine(newer, "copy");
            var copied = new LocalFolderUpdateService(() => newer, 305).DownloadAsync(update, destination, null, CancellationToken.None).GetAwaiter().GetResult();
            LocalExpect(File.ReadAllBytes(copied).SequenceEqual(File.ReadAllBytes(Path.Combine(newer, LocalSetupName))), "the verified file is copied for the installer");

            // The apply step receives the copied file and the hash of the update (ApplicationUpdateBootstrapper.StartApply(file, update.Sha256)): the copy must equal that hash.
            LocalExpect(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(copied))).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase), "the copied file has the hash handed to the apply step");
            // A file replaced by another of the same size after the check is refused at the copy and leaves nothing behind.
            var original = File.ReadAllBytes(Path.Combine(newer, LocalSetupName));
            var swapped = (byte[])original.Clone(); swapped[0] ^= 0xFF;
            File.WriteAllBytes(Path.Combine(newer, LocalSetupName), swapped);
            var refusedDestination = Path.Combine(newer, "refused");
            var refused = false;
            try { new LocalFolderUpdateService(() => newer, 305).DownloadAsync(update, refusedDestination, null, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (ApplicationUpdateException) { refused = true; }
            LocalExpect(refused && !Directory.EnumerateFiles(refusedDestination).Any(), "a same-size file that differs from its hash is refused and no copy or partial file stays");
            File.WriteAllBytes(Path.Combine(newer, LocalSetupName), original);
            File.WriteAllText(Path.Combine(newer, LocalSetupName), "changed after the index was written");
            LocalExpect(LocalCheck(newer, LocalSetupName) is null, "a file that no longer matches its size is not offered");

            var primaryCalls = 0;
            var primary = new StubUpdateService(() => { primaryCalls++; return null; });
            var failing = new StubUpdateService(() => throw new InvalidOperationException("folder unreadable"));
            var fallback = new FallbackApplicationUpdateService(primary, failing);
            LocalExpect(fallback.CheckForUpdateAsync(new Version(1, 2, 64), LocalSetupName, CancellationToken.None).GetAwaiter().GetResult() is null && primaryCalls == 1, "a failing folder never stops the primary check");
        }
        finally { foreach (var directory in new[] { newer, sameBuild, nextVersion, tampered }) Directory.Delete(directory, true); }
    }

    private static void LocalExpect(bool condition, string message) { if (!condition) throw new InvalidOperationException("Update backup folder: " + message); }

    private sealed class StubUpdateService(Func<ApplicationUpdateInfo?> check) : IApplicationUpdateService
    {
        public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken) => Task.FromResult(check());
        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory, IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken) => Task.FromResult(string.Empty);
    }
}
