using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>The backup folder chosen on the Updates page, read by the local update source on every check.</summary>
internal static class UpdateBackupFolder
{
    public static string? Current { get; set; }
}

/// <summary>The release level followed by the user, read by the update source on every check.</summary>
internal static class FollowedReleaseRing
{
    public static string Current { get; set; } = ReleaseRings.Stable;
}

/// <summary>One update source per compiled edition (plus the optional local backup folder); private repository credentials never reach the app.</summary>
internal static class ApplicationUpdateServiceFactory
{
    private static long InstalledBuildNumber => long.TryParse(AppEdition.BuildNumber, out var number) ? number : 0;

    public static IApplicationUpdateService Create() =>
        new FallbackApplicationUpdateService(Create(AppEdition.UpdateChannel, AppEdition.TestUpdateBaseUrl, AppEdition.BuildId),
            new LocalFolderUpdateService(() => UpdateBackupFolder.Current, InstalledBuildNumber, AppEdition.UpdateChannel == "stable" ? 512 : 0));

    internal static IApplicationUpdateService Create(string channel, string? testBaseUrl, string? buildId) => channel switch
    {
        "stable" => new StableEditionUpdates(new GitHubReleaseUpdateService(), CreateRingFeed(channel, testBaseUrl, buildId)),
        "test" => CreateRingFeed(channel, testBaseUrl, buildId),
        _ => new UnconfiguredUpdateService()
    };

    internal static R2TestReleaseUpdateService CreateRingFeed(string edition, string? url, string? buildId)
    {
        return new(url, buildId)
        {
            FollowedRing = () => FollowedReleaseRing.Current,
            InstalledStableBuildNumber = edition == "stable" ? InstalledBuildNumber : null,
            // Sequences 1 through 5 belong to the previews published before 1.0.0.
            MinimumPreviewSequence = edition == "stable" ? 6 : 0
        };
    }

    internal sealed class StableEditionUpdates(IApplicationUpdateService stable, IApplicationUpdateService previews)
        : IApplicationUpdateService, IApplicationReleaseNotesSource, IDisposable
    {
        public ApplicationReleaseNotes? LastReleaseNotes { get; private set; }

        public async Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken)
        {
            var source = FollowedReleaseRing.Current == ReleaseRings.Stable ? stable : previews;
            LastReleaseNotes = null;
            var update = await source.CheckForUpdateAsync(currentVersion, assetName, cancellationToken).ConfigureAwait(false);
            LastReleaseNotes = (source as IApplicationReleaseNotesSource)?.LastReleaseNotes;
            return update;
        }

        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory, IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken) =>
            (update.Channel == "test" ? previews : stable).DownloadAsync(update, destinationDirectory, progress, cancellationToken);

        public void Dispose()
        {
            (stable as IDisposable)?.Dispose();
            (previews as IDisposable)?.Dispose();
        }
    }

    private sealed class UnconfiguredUpdateService : IApplicationUpdateService
    {
        public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken) =>
            Task.FromException<ApplicationUpdateInfo?>(NotConfigured());

        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory,
            IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken) =>
            Task.FromException<string>(NotConfigured());

        private static ApplicationUpdateException NotConfigured() =>
            new("UPDATE-CONFIG", "Automatic updates are not configured for this build.");
    }
}
