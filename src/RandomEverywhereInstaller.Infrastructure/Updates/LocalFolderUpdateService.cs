using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>
/// Local source of program builds: a folder (a backup copy of the next build) holding <c>latest.json</c> and the files it lists.
/// <code>{ "version": "1.2.64", "build": 306, "buildId": "a5d6c9caa5", "notes": "...",
///   "setup": { "file": "RandomEverywhereCompanionSetup.exe", "sha256": "...", "size": 123 },
///   "portable": { "file": "RandomAndEverywhereCompanion.exe", "sha256": "...", "size": 123 } }</code>
/// The build number rises with every push of the application to GitHub. An empty, missing or unreadable folder, a bad index, a
/// file that does not match its hash or a build that is not newer all answer "no update": nothing is reported to the user.
/// </summary>
public sealed class LocalFolderUpdateService(Func<string?> folder, long installedBuild, long minimumBuild = 0) : IApplicationUpdateService
{
    public const string IndexName = "latest.json";
    private const long MaxIndexBytes = 256 * 1024;

    public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken) =>
        Task.FromResult(Find(currentVersion, assetName, folder(), installedBuild, minimumBuild));

    /// <summary>The newer build offered by the folder for that asset, or null; never throws.</summary>
    internal static ApplicationUpdateInfo? Find(Version currentVersion, string assetName, string? directory, long installedBuild, long minimumBuild = 0)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
            var indexPath = Path.Combine(directory, IndexName);
            var indexInfo = new FileInfo(indexPath);
            if (!indexInfo.Exists || indexInfo.Length is 0 or > MaxIndexBytes || indexInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(indexPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Version.TryParse(Text(root, "version"), out var version)) return null;
            var build = root.TryGetProperty("build", out var buildElement) && buildElement.TryGetInt64(out var number) && number > 0 ? number : 0;
            if (minimumBuild > 0 && version >= new Version(1, 2, 0) && version <= new Version(1, 2, 64) && build < minimumBuild) return null;
            var newer = version > currentVersion || version == currentVersion && build > installedBuild && installedBuild > 0;
            if (!newer) return null;
            foreach (var kind in new[] { "setup", "portable" })
            {
                if (!root.TryGetProperty(kind, out var entry) || entry.ValueKind != JsonValueKind.Object) continue;
                var file = Text(entry, "file");
                if (!file.Equals(assetName, StringComparison.OrdinalIgnoreCase) || file != Path.GetFileName(file)) continue;
                var sha = Text(entry, "sha256").ToUpperInvariant();
                var path = Path.Combine(directory, file);
                var info = new FileInfo(path);
                if (sha.Length != 64 || !sha.All(Uri.IsHexDigit) || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
                if (entry.TryGetProperty("size", out var size) && size.TryGetInt64(out var declared) && declared != info.Length) return null;
                var buildId = Text(root, "buildId").ToLowerInvariant();
                return new ApplicationUpdateInfo(version, "local-build-" + build.ToString(CultureInfo.InvariantCulture), file, new Uri(path), info.Length, sha)
                {
                    Notes = Text(root, "notes"), BuildId = buildId, Channel = "local", Sequence = build, BuildNumber = build
                };
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or UriFormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public async Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory, IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        if (!update.DownloadUri.IsFile) throw new ApplicationUpdateException("UPDATE-LOCAL", "The update is not a local file.");
        Directory.CreateDirectory(destinationDirectory);
        var target = Path.Combine(destinationDirectory, Path.GetFileName(update.AssetName));
        var temporary = target + ".part";
        try
        {
            await using (var source = new FileStream(update.DownloadUri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                using var hash = SHA256.Create();
                var buffer = new byte[81920]; long total = 0; int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hash.TransformBlock(buffer, 0, read, null, 0); total += read;
                    progress?.Report(new ApplicationUpdateProgress(total, update.Size));
                }
                hash.TransformFinalBlock([], 0, 0);
                if (total != update.Size || !Convert.ToHexString(hash.Hash!).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ApplicationUpdateException("UPDATE-LOCAL", "The local update file does not match its published size and hash.");
            }
            File.Move(temporary, target, true);
            return target;
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}

/// <summary>
/// Primary release channel plus the local folder. The folder answers first when it holds a newer build; every failure of either source
/// is hidden while the other one can answer. Downloads follow the source of the chosen update.
/// </summary>
public sealed class FallbackApplicationUpdateService(IApplicationUpdateService primary, IApplicationUpdateService local) : IApplicationUpdateService, IApplicationReleaseNotesSource, IDisposable
{
    public ApplicationReleaseNotes? LastReleaseNotes => (primary as IApplicationReleaseNotesSource)?.LastReleaseNotes;

    public async Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version currentVersion, string assetName, CancellationToken cancellationToken)
    {
        ApplicationUpdateInfo? fromFolder = null;
        try { fromFolder = await local.CheckForUpdateAsync(currentVersion, assetName, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
        if (fromFolder is not null) return fromFolder;
        return await primary.CheckForUpdateAsync(currentVersion, assetName, cancellationToken).ConfigureAwait(false);
    }

    public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory, IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken) =>
        (update.Channel == "local" ? local : primary).DownloadAsync(update, destinationDirectory, progress, cancellationToken);

    public void Dispose() { if (primary is IDisposable disposable) disposable.Dispose(); }
}
