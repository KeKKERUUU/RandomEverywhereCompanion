using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Paths;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>The published custom script: the commit it comes from, its git blob hash, its size and the version written inside it (SCRIPT_BUILD, like "169.94"), when known.</summary>
public sealed record TrainScriptInfo(string Commit, string BlobSha, long Size, string? Version = null);

/// <summary>
/// train.json is the custom mission script that sits next to everywhere_all.json. It lives at the root of the mission repository, is edited by hand
/// by users and is not part of the mission package, so it is checked and fetched on its own: the published copy is pinned to a commit and verified
/// against its git blob hash before it replaces anything.
/// </summary>
public sealed class TrainScriptService : IDisposable
{
    public const string Repository = "davierosoft/HEMS-random-everywhere-mission";
    public const string FileName = "train.json";
    internal const long MaximumBytes = 4L * 1024 * 1024;
    private readonly HttpClient _client;
    private readonly string _commitUrl, _contentsUrl, _rawBase;

    public TrainScriptService() : this(CreateClient(), "https://api.github.com/repos/" + Repository + "/commits/main",
        "https://api.github.com/repos/" + Repository + "/contents/" + FileName + "?ref={commit}", "https://raw.githubusercontent.com/" + Repository + "/", new UpdateIndexService()) { }

    private readonly UpdateIndexService? _index;

    internal TrainScriptService(HttpClient client, string commitUrl, string contentsUrl, string rawBase, UpdateIndexService? index = null)
    { _client = client; _commitUrl = commitUrl; _contentsUrl = contentsUrl; _rawBase = rawBase; _index = index; }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new ETagCacheHandler(new GuardedHttpClientHandler { AllowAutoRedirect = true }), disposeHandler: true) { Timeout = TimeSpan.FromMinutes(2) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-TrainScript/1.0");
        return client;
    }

    /// <summary>The git blob hash, as git and GitHub compute it.</summary>
    public static string BlobSha(ReadOnlySpan<byte> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + content.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
        hash.AppendData(content);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// The version as the script itself writes it: the value of its SCRIPT_BUILD line (major*1000+minor, 169094 is "169.94"), the same number the mission shows for its build.
    /// Null when the script has no such line. The git hash is only how the program tells two files apart; people are shown this.
    /// </summary>
    public static string? ReadVersion(ReadOnlySpan<byte> content)
    {
        var match = System.Text.RegularExpressions.Regex.Match(Encoding.UTF8.GetString(content), "\"local\"\\s*:\\s*\"SCRIPT_BUILD\"\\s*\\}\\s*,\\s*\"value\"\\s*:\\s*(\\d{4,9})",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var build)) return null;
        return (build / 1000).ToString(CultureInfo.InvariantCulture) + "." + (build % 1000).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Compares two versions as the script writes them ("170.12": the number before the dot, then the one after, as integers). Null when either is not in that form.</summary>
    public static int? CompareVersions(string? left, string? right)
    {
        static (int, int)? Parse(string? value)
        {
            var parts = (value ?? string.Empty).Split('.');
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ? (major, minor) : null;
        }
        return Parse(left) is { } a && Parse(right) is { } b ? a.CompareTo(b) : null;
    }

    /// <summary>The version written in the local copy, or null when there is no file or no version line.</summary>
    public static string? LocalVersion(string path)
    {
        try { return File.Exists(path) ? ReadVersion(File.ReadAllBytes(path)) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The hash of the local copy, or null when there is none.</summary>
    public static string? LocalSha(string path)
    {
        try { return File.Exists(path) ? BlobSha(File.ReadAllBytes(path)) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task<TrainScriptInfo> CheckAsync(CancellationToken token)
    {
        // The index file says which copy is published (hash, size, version): no API call. The download takes the file from the main branch
        // and checks it against that hash, so a file that is not the published one is never written.
        if (_index is not null && await _index.GetAsync(token).ConfigureAwait(false) is { Train: { } train })
            return new("main", train.BlobSha, train.Size, train.Version);
        using var commitDocument = JsonDocument.Parse(await _client.GetStringAsync(_commitUrl, token).ConfigureAwait(false));
        var commit = commitDocument.RootElement.GetProperty("sha").GetString();
        if (commit is not { Length: 40 } || !commit.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid mission commit identity.");
        using var document = JsonDocument.Parse(await _client.GetStringAsync(_contentsUrl.Replace("{commit}", commit, StringComparison.Ordinal), token).ConfigureAwait(false));
        var sha = document.RootElement.GetProperty("sha").GetString();
        var size = document.RootElement.GetProperty("size").GetInt64();
        if (sha is not { Length: 40 } || !sha.All(Uri.IsHexDigit) || size <= 0 || size > MaximumBytes) throw new InvalidDataException("Invalid train.json description.");
        // The contents answer carries small files inline: the version is read from the very bytes the hash vouches for.
        string? version = null;
        if (document.RootElement.TryGetProperty("content", out var inline) && inline.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                var bytes = Convert.FromBase64String(encoded.Replace("\n", string.Empty, StringComparison.Ordinal));
                if (BlobSha(bytes).Equals(sha, StringComparison.OrdinalIgnoreCase)) version = ReadVersion(bytes);
            }
            catch (FormatException) { }
        }
        return new(commit, sha.ToLowerInvariant(), size, version);
    }

    /// <summary>Downloads the pinned copy, verifies size and hash, then replaces the destination in one step. A copy that fails the check is never written.</summary>
    /// <param name="backupFolder">When the destination exists, its previous content is kept here first (the file is edited by hand).</param>
    public async Task<string?> DownloadAsync(TrainScriptInfo info, string destination, string? backupFolder, CancellationToken token, string? community = null)
    {
        // Pin before network I/O, not after the user may have retargeted the link.
        PackageDirectory? package = null;
        string? relativeFile = null;
        if (community is not null)
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(community), Path.GetFullPath(destination)).Replace('\\', '/');
            var parts = relative.Split('/', 2);
            if (parts.Length != 2) throw new IOException("Custom script is outside its Community package.");
            package = CommunityPackagePaths.Package(community, parts[0]);
            relativeFile = parts[1];
            destination = package.File(relativeFile);
        }
        else CompanionStoragePaths.RejectLinks(destination);
        void VerifyDestination()
        {
            if (package is not null) _ = package.File(relativeFile!);
            else CompanionStoragePaths.RejectLinks(destination);
        }
        if (info.Size <= 0 || info.Size > MaximumBytes) throw new InvalidDataException("train.json has an invalid published size; nothing was written.");
        using var response = await _client.GetAsync(_rawBase + info.Commit + "/" + FileName, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // Streamed with the published size as hard limit: an oversized answer without Content-Length is never buffered whole.
        byte[] bytes;
        try { bytes = await ResponseBody.ReadExactSizeAsync(response, info.Size, MaximumBytes, token).ConfigureAwait(false); }
        catch (InvalidDataException) { throw new InvalidDataException("train.json failed verification; nothing was written."); }
        if (!BlobSha(bytes).Equals(info.BlobSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("train.json failed verification; nothing was written.");
        VerifyDestination();
        var folder = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        string? backup = null;
        if (File.Exists(destination) && backupFolder is not null)
        {
            CompanionStoragePaths.RejectLinks(backupFolder);
            if (package is not null && (backupFolder.Equals(package.PhysicalPath, StringComparison.OrdinalIgnoreCase) || CompanionStoragePaths.IsWithin(backupFolder, package.PhysicalPath)))
                throw new IOException("Custom-script backups must be outside the package.");
            Directory.CreateDirectory(backupFolder);
            backup = Path.Combine(backupFolder, "train-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json");
            // Bytes, not File.Copy: Copy fails ("the file could not be encrypted") when the script carries the NTFS Encrypted attribute and the backup folder is not encrypted.
            var original = await File.ReadAllBytesAsync(destination, token).ConfigureAwait(false);
            VerifyDestination(); CompanionStoragePaths.RejectLinks(backup);
            await File.WriteAllBytesAsync(backup, original, token).ConfigureAwait(false);
        }
        var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            VerifyDestination(); CompanionStoragePaths.RejectLinks(temporary);
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            VerifyDestination(); CompanionStoragePaths.RejectLinks(temporary);
            File.Move(temporary, destination, true);
        }
        finally
        {
            // Never follow a replaced physical ancestor during cleanup.
            if (CompanionStoragePaths.FindLink(temporary) is null && File.Exists(temporary)) File.Delete(temporary);
        }
        return backup;
    }

    public void Dispose() => _client.Dispose();
}
