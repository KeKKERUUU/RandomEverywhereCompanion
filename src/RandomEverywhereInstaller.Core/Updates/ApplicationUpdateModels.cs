namespace RandomEverywhereInstaller.Core.Updates;

/// <summary>
/// Describes a verified application executable from its selected release channel.
/// </summary>
public sealed record ApplicationUpdateInfo(
    Version Version,
    string TagName,
    string AssetName,
    Uri DownloadUri,
    long Size,
    string Sha256)
{
    /// <summary>Unmodified body of the same release that supplied the target asset.</summary>
    public string Notes { get; init; } = string.Empty;
    public string BuildId { get; init; } = string.Empty;
    public string ReleaseTag { get; init; } = TagName;
    public long Sequence { get; init; }
    /// <summary>Progressive build number (commit count) when the source publishes one; 0 when unknown.</summary>
    public long BuildNumber { get; init; }
    /// <summary>The release level this build was chosen from (see <see cref="ReleaseRings"/>); empty outside the level list.</summary>
    public string Ring { get; init; } = string.Empty;
    public string Channel { get; init; } = "stable";
    public string DisplayVersion => ApplicationUpdateIdentity.DisplayVersion(Version, BuildId);
    /// <summary>A generated directory segment, never an unchecked release tag or server path.</summary>
    public string CacheIdentity => ApplicationUpdateIdentity.CacheIdentity(Version, BuildId, Channel);
}

/// <summary>
/// Reports streaming download progress without buffering the executable in memory.
/// </summary>
public sealed record ApplicationUpdateProgress(long BytesReceived, long? TotalBytes)
{
    public DownloadPhase Phase { get; init; } = DownloadPhase.Downloading;
    public double Percent => TotalBytes is > 0
        ? Math.Clamp(100d * BytesReceived / TotalBytes.Value, 0d, 100d)
        : 0d;
}

public enum DownloadPhase { Waiting, Downloading, Verifying }

/// <summary>Published notes are metadata, not permission to reinstall the same/older application.</summary>
public sealed record ApplicationReleaseNotes(Version Version, string TagName, string Notes)
{
    public string BuildId { get; init; } = string.Empty;
    public string ReleaseTag { get; init; } = TagName;
    public long Sequence { get; init; }
    public string Channel { get; init; } = "stable";
    public string DisplayVersion => ApplicationUpdateIdentity.DisplayVersion(Version, BuildId);
    public string CacheIdentity => ApplicationUpdateIdentity.CacheIdentity(Version, BuildId, Channel);
}

internal static class ApplicationUpdateIdentity
{
    internal static string DisplayVersion(Version version, string buildId) =>
        ValidBuildId(buildId) ? version + "+" + buildId : version.ToString();

    internal static string CacheIdentity(Version version, string buildId, string channel) =>
        ValidBuildId(buildId)
            ? version + (channel == "test" ? "-test." : "-stable.") + buildId
            : version.ToString();

    private static bool ValidBuildId(string value) =>
        value is { Length: 10 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public interface IApplicationReleaseNotesSource
{
    ApplicationReleaseNotes? LastReleaseNotes { get; }
}

public interface IApplicationUpdateService
{
    Task<ApplicationUpdateInfo?> CheckForUpdateAsync(
        Version currentVersion,
        string assetName,
        CancellationToken cancellationToken);

    Task<string> DownloadAsync(
        ApplicationUpdateInfo update,
        string destinationDirectory,
        IProgress<ApplicationUpdateProgress>? progress,
        CancellationToken cancellationToken);
}

public sealed class ApplicationUpdateException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}
