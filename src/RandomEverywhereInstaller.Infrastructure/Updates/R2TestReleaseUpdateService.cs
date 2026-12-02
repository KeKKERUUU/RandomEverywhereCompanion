using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>Reads the public test feed and downloads verified files without private-repository credentials.</summary>
public sealed class R2TestReleaseUpdateService : IApplicationUpdateService, IApplicationReleaseNotesSource, IDisposable
{
    internal const int MaximumManifestBytes = 256 * 1024;
    internal const int MaximumNotesBytes = 64 * 1024;
    internal const long MaximumAssetBytes = int.MaxValue;
    private const string SetupAsset = "RandomEverywhereCompanionSetup.exe";
    private const string PortableAsset = "RandomAndEverywhereCompanion.exe";
    private readonly Uri? _baseUri;
    private readonly string _installedBuildId;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _downloadTimeout;

    public ApplicationReleaseNotes? LastReleaseNotes { get; private set; }

    /// <summary>The level the user follows (see <see cref="ReleaseRings"/>); without it only the single latest record is read.</summary>
    public Func<string>? FollowedRing { get; init; }
    // A public stable build need not have an immutable R2 record.
    public long? InstalledStableBuildNumber { get; init; }
    // Publication sequences increase independently of the visible app version.
    public long MinimumPreviewSequence { get; init; }
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public R2TestReleaseUpdateService(string? baseUrl, string? installedBuildId)
        : this(baseUrl, installedBuildId, new GuardedHttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None
        })
    {
    }

    internal R2TestReleaseUpdateService(string? baseUrl, string? installedBuildId, HttpMessageHandler handler,
        TimeSpan? downloadTimeout = null)
    {
        _baseUri = ParseBaseUri(baseUrl);
        _installedBuildId = installedBuildId?.ToLowerInvariant() ?? string.Empty;
        _downloadTimeout = downloadTimeout ?? TimeSpan.FromMinutes(10);
        if (_downloadTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(downloadTimeout));
        // Each operation owns a deadline that also covers streamed response bodies.
        _httpClient = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-TestUpdates/1.0");
    }

    public async Task<ApplicationUpdateInfo?> CheckForUpdateAsync(
        Version currentVersion, string assetName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        LastReleaseNotes = null;
        RequireAssetName(assetName);
        var root = RequireBaseUri();
        var feed = FollowedRing is null ? null : await ReadRingsAsync(cancellationToken).ConfigureAwait(false);
        TestRelease latest;
        if (feed is { Published: true })
        {
            var followed = ReleaseRings.Normalize(FollowedRing!());
            var picked = ReleaseRings.All.Where(ring => ReleaseRings.Includes(followed, ring))
                .Select(feed.Of).OfType<TestRelease>().MaxBy(release => release.Sequence);
            if (picked is null)
            {
                var own = await ReadInstalledManifestAsync(currentVersion, false, cancellationToken).ConfigureAwait(false);
                LastReleaseNotes = own is null ? null : NotesFor(own);
                return null;
            }
            latest = picked;
        }
        else if (InstalledStableBuildNumber.HasValue)
            return null; // Opt-in previews require a published channel pointer.
        else
            latest = await ReadManifestAsync(new Uri(root, "test/latest.json"), cancellationToken).ConfigureAwait(false)
                ?? throw new ApplicationUpdateException("UPDATE-TEST-NO-RELEASE", "No test update has been published yet.");

        if (latest.Version == currentVersion && latest.BuildId == _installedBuildId)
        {
            LastReleaseNotes = NotesFor(latest);
            return null;
        }

        if (latest.Version <= currentVersion)
        {
            var installed = await ReadInstalledManifestAsync(currentVersion, latest.Version == currentVersion && !InstalledStableBuildNumber.HasValue, cancellationToken).ConfigureAwait(false);
            LastReleaseNotes = installed is null ? null : NotesFor(installed);
            if (latest.Version < currentVersion || !IsForward(latest, currentVersion, installed))
                return null;
        }

        LastReleaseNotes = NotesFor(latest);
        return ToUpdate(latest, assetName);
    }

    private bool IsForward(TestRelease release, Version running, TestRelease? installed) =>
        release.Version > running || release.Version == running && release.BuildId != _installedBuildId &&
        (installed is not null ? release.Sequence > installed.Sequence :
            InstalledStableBuildNumber is > 0 && release.BuildNumber > InstalledStableBuildNumber);

    /// <summary>The three level records. An alpha past its lifetime moves to the candidate level and leaves the alpha one empty.</summary>
    private async Task<RingFeed> ReadRingsAsync(CancellationToken token)
    {
        var root = RequireBaseUri();
        async Task<TestRelease?> Read(string ring)
        {
            var record = await ReadManifestAsync(new Uri(root, $"test/channels/{ring}.json"), token).ConfigureAwait(false);
            return record?.Sequence >= MinimumPreviewSequence ? record : null;
        }
        var stable = await Read(ReleaseRings.Stable).ConfigureAwait(false);
        var candidate = await Read(ReleaseRings.Candidate).ConfigureAwait(false);
        var alpha = await Read(ReleaseRings.Alpha).ConfigureAwait(false);
        var published = stable is not null || candidate is not null || alpha is not null;
        TestRelease? aged = null;
        if (alpha is not null && Clock() - alpha.PublishedAtUtc > ReleaseRings.AlphaLifetime)
        {
            aged = alpha;
            if (candidate is null || candidate.Sequence < alpha.Sequence) candidate = alpha;
            alpha = null;
        }
        return new RingFeed(stable, candidate, alpha, aged, published);
    }

    /// <summary>What each level holds and whether this installation may move there: forward only, plus alpha back to stable.</summary>
    public async Task<IReadOnlyList<ReleaseRingBuild>> ListRingsAsync(string assetName, Version runningVersion, CancellationToken token)
    {
        RequireAssetName(assetName);
        var feed = await ReadRingsAsync(token).ConfigureAwait(false);
        var installed = await ReadInstalledManifestAsync(runningVersion, false, token).ConfigureAwait(false);
        var installedRing =
            feed.Stable?.BuildId == _installedBuildId ? ReleaseRings.Stable :
            feed.Candidate?.BuildId == _installedBuildId || feed.AgedAlpha?.BuildId == _installedBuildId ? ReleaseRings.Candidate :
            InstalledStableBuildNumber.HasValue ? ReleaseRings.Stable :
            installed?.Ring is ReleaseRings.Stable or ReleaseRings.Candidate ? installed.Ring : ReleaseRings.Alpha;
        return ReleaseRings.All.Select(ring =>
        {
            if (feed.Of(ring) is not { } release || release.Assets.All(item => item.Name != assetName))
                return new ReleaseRingBuild(ring, null, ReleaseRingState.Empty);
            var forward = IsForward(release, runningVersion, installed);
            var state =
                release.BuildId == _installedBuildId && release.Version == runningVersion ? ReleaseRingState.Installed :
                forward ||
                installedRing == ReleaseRings.Alpha && ring == ReleaseRings.Stable ? ReleaseRingState.Available : ReleaseRingState.Older;
            return new ReleaseRingBuild(ring, ToUpdate(release, assetName) with { Ring = ring }, state) { IsNewer = forward };
        }).ToArray();
    }

    /// <summary>Checks again, just before the download, that the chosen level still holds this exact build and that moving to it is allowed.</summary>
    public async Task VerifyRingSelectionAsync(ApplicationUpdateInfo selected, Version runningVersion, CancellationToken token)
    {
        var rows = await ListRingsAsync(selected.AssetName, runningVersion, token).ConfigureAwait(false);
        var row = rows.FirstOrDefault(item => item.Ring == selected.Ring);
        if (row is null || row.Update != selected)
            throw new ApplicationUpdateException("UPDATE-CATALOG", "This build was withdrawn or changed. Refresh the list.");
        var record = await ReadManifestAsync(new Uri(RequireBaseUri(), $"test/builds/{selected.BuildId}/release.json"), token).ConfigureAwait(false);
        if (record is null || ToUpdate(record, selected.AssetName) with { Ring = selected.Ring } != selected) throw InvalidManifest();
        if (row.State != ReleaseRingState.Available)
            throw new ApplicationUpdateException("UPDATE-COMPATIBILITY", "Moving back to this build is not allowed.");
    }

    private ApplicationUpdateInfo ToUpdate(TestRelease latest, string assetName)
    {
        var root = RequireBaseUri();
        var asset = latest.Assets.SingleOrDefault(item => item.Name == assetName)
            ?? throw new ApplicationUpdateException("UPDATE-ASSET", "This test release does not include the file needed by this installation.");
        return new ApplicationUpdateInfo(latest.Version, latest.ReleaseTag, asset.Name,
            new Uri(root, asset.Path), asset.Size, asset.Sha256)
        {
            Notes = latest.Notes, BuildId = latest.BuildId, ReleaseTag = latest.ReleaseTag,
            Sequence = latest.Sequence, Channel = "test", BuildNumber = latest.BuildNumber
        };
    }

    private async Task<TestRelease?> ReadInstalledManifestAsync(Version currentVersion, bool required, CancellationToken token)
    {
        if (!IsLowerHex(_installedBuildId, 10))
        {
            if (required) throw UnknownInstalledBuild();
            return null;
        }
        var installed = await ReadManifestAsync(new Uri(RequireBaseUri(), $"test/builds/{_installedBuildId}/release.json"), token).ConfigureAwait(false);
        if (installed is null || installed.BuildId != _installedBuildId || installed.Version != currentVersion)
        {
            if (required) throw UnknownInstalledBuild();
            return null;
        }
        return installed;
    }

    public async Task<string> DownloadAsync(ApplicationUpdateInfo update, string destinationDirectory,
        IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ValidateDownload(update);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetFullPath(destinationDirectory);
        CompanionStoragePaths.RejectLinks(directory);
        Directory.CreateDirectory(directory);
        var finalPath = CompanionStoragePaths.ManagedPath(directory, update.AssetName);
        var partialPath = CompanionStoragePaths.ManagedPath(directory, update.AssetName + ".partial");
        File.Delete(partialPath);
        var created = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);

        try
        {
            using var response = await GetAsync(update.DownloadUri, "UPDATE-DOWNLOAD", deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new ApplicationUpdateException("UPDATE-DOWNLOAD", $"The test update download returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength is { } length && length != update.Size)
                throw new ApplicationUpdateException("UPDATE-SIZE", "The downloaded file size does not match this test release.");
            if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new ApplicationUpdateException("UPDATE-DOWNLOAD", "The test update was returned in an unexpected format.");

            long received = 0;
            string actualHash;
            {
                await using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using var destination = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                created = true;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                var lastProgress = 0L;
                try
                {
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        if (received + read > update.Size)
                            throw new ApplicationUpdateException("UPDATE-SIZE", "The downloaded file is larger than this test release declares.");
                        await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, read);
                        received += read;
                        var now = Stopwatch.GetTimestamp();
                        if (lastProgress == 0 || now - lastProgress >= Stopwatch.Frequency / 10 || received == update.Size)
                        {
                            progress?.Report(new ApplicationUpdateProgress(received, update.Size));
                            lastProgress = now;
                        }
                    }
                    await destination.FlushAsync(deadline.Token).ConfigureAwait(false);
                    actualHash = Convert.ToHexString(hash.GetHashAndReset());
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }

            if (received != update.Size)
                throw new ApplicationUpdateException("UPDATE-SIZE", "The test update download is incomplete.");
            progress?.Report(new ApplicationUpdateProgress(received, update.Size) { Phase = DownloadPhase.Verifying });
            if (!actualHash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ApplicationUpdateException("UPDATE-HASH", "The test update did not pass its file integrity check.");
            deadline.Token.ThrowIfCancellationRequested();
            CompanionStoragePaths.RejectLinks(finalPath);
            CompanionStoragePaths.RejectLinks(partialPath);
            File.Move(partialPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch (Exception error)
        {
            if (created)
            {
                CompanionStoragePaths.RejectLinks(partialPath);
                File.Delete(partialPath);
            }
            if (error is OperationCanceledException && !cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
                throw new ApplicationUpdateException("UPDATE-DOWNLOAD", "The test update download timed out. Check your connection and try again.", error);
            throw;
        }
    }

    private void ValidateDownload(ApplicationUpdateInfo update)
    {
        var root = RequireBaseUri();
        RequireAssetName(update.AssetName);
        if (update.Channel != "test" || !IsLowerHex(update.BuildId, 10) || update.Sequence <= 0 ||
            update.ReleaseTag != $"v{update.Version}-test.{update.BuildId}" || update.TagName != update.ReleaseTag ||
            update.Size is <= 0 or > MaximumAssetBytes || !IsSha256(update.Sha256) ||
            !SameAddress(update.DownloadUri, new Uri(root, $"test/builds/{update.BuildId}/{update.AssetName}")))
            throw InvalidManifest();
    }

    private Task<TestRelease?> ReadManifestAsync(Uri uri, CancellationToken token) =>
        ReadDocumentAsync(uri, ParseManifest, token);

    public async Task<IReadOnlyList<ApplicationUpdateInfo>> ListCatalogAsync(string assetName, CancellationToken token)
    {
        RequireAssetName(assetName);
        var uri = new Uri(RequireBaseUri(), "test/catalog.json");
        return await ReadDocumentAsync(uri, root =>
        {
            RequireObject(root);
            if (!root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
                !root.TryGetProperty("builds", out var builds) || builds.ValueKind != JsonValueKind.Array || builds.GetArrayLength() > 16)
                throw InvalidManifest();
            var ids = new HashSet<string>();
            var sequences = new HashSet<long>();
            var rows = new List<ApplicationUpdateInfo>();
            foreach (var item in builds.EnumerateArray())
            {
                var release = ParseManifest(item);
                if (!ids.Add(release.BuildId) || !sequences.Add(release.Sequence)) throw InvalidManifest();
                if (release.Sequence >= MinimumPreviewSequence && release.Assets.Any(a => a.Name == assetName)) rows.Add(ToUpdate(release, assetName));
            }
            return rows;
        }, token).ConfigureAwait(false) ?? throw new ApplicationUpdateException("UPDATE-CATALOG", "The optional test build catalog is unavailable.");
    }

    public async Task VerifySelectionAsync(ApplicationUpdateInfo selected, Version runningVersion, bool runningTest, CancellationToken token)
    {
        var rows = await ListCatalogAsync(selected.AssetName, token).ConfigureAwait(false);
        if (!rows.Contains(selected)) throw new ApplicationUpdateException("UPDATE-CATALOG", "This build was withdrawn or changed. Refresh the catalog.");
        var record = await ReadManifestAsync(new Uri(RequireBaseUri(), $"test/builds/{selected.BuildId}/release.json"), token).ConfigureAwait(false);
        if (record is null || ToUpdate(record, selected.AssetName) != selected) throw InvalidManifest();
        if (selected.Version > runningVersion) return;
        if (runningTest && selected.Version == runningVersion)
        {
            var installed = await ReadInstalledManifestAsync(runningVersion, true, token).ConfigureAwait(false);
            if (installed!.Sequence < selected.Sequence) return;
        }
        throw new ApplicationUpdateException("UPDATE-COMPATIBILITY", "Compatibility with this older or equal build has not been established.");
    }

    private async Task<T?> ReadDocumentAsync<T>(Uri uri, Func<JsonElement, T> parse, CancellationToken token) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await GetAsync(uri, "UPDATE-CHECK", timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new ApplicationUpdateException("UPDATE-CHECK", $"The test update check returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > MaximumManifestBytes) throw InvalidManifest();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (bytes.Length + read > MaximumManifestBytes) throw InvalidManifest();
            bytes.Write(buffer, 0, read);
        }
        try
        {
            using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, checked((int)bytes.Length)),
                new JsonDocumentOptions { MaxDepth = 16 });
            return parse(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw InvalidManifest(error); }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, string errorCode, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 ||
            response.RequestMessage?.RequestUri is { } final && !SameAddress(final, uri))
        {
            response.Dispose();
            throw new ApplicationUpdateException(errorCode, "The test update address changed unexpectedly. No update was accepted.");
        }
        return response;
    }

    private static TestRelease ParseManifest(JsonElement root)
    {
        RequireObject(root);
        if (!root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
            Text(root, "application", 64) != "RandomAndEverywhereCompanion" || Text(root, "channel", 16) != "test")
            throw InvalidManifest();
        var versionText = Text(root, "version", 64);
        if (!Version.TryParse(versionText, out var version) || version.Build < 0 || version.Revision >= 0 || version.ToString(3) != versionText)
            throw InvalidManifest();
        var buildId = Text(root, "buildId", 10);
        var commit = Text(root, "sourceCommit", 40);
        var tag = Text(root, "releaseTag", 128);
        if (!IsLowerHex(buildId, 10) || !IsLowerHex(commit, 40) || !commit.StartsWith(buildId, StringComparison.Ordinal) ||
            tag != $"v{versionText}-test.{buildId}") throw InvalidManifest();
        if (!root.TryGetProperty("sequence", out var sequenceElement) || sequenceElement.ValueKind != JsonValueKind.Number ||
            !sequenceElement.TryGetInt64(out var sequence) || sequence <= 0)
            throw InvalidManifest();
        var publishedText = Text(root, "publishedAtUtc", 64);
        if ((!publishedText.EndsWith('Z') && !publishedText.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !root.GetProperty("publishedAtUtc").TryGetDateTimeOffset(out var published) || published.Offset != TimeSpan.Zero)
            throw InvalidManifest();
        var notes = Text(root, "notes", MaximumNotesBytes);
        if (Encoding.UTF8.GetByteCount(notes) > MaximumNotesBytes) throw InvalidManifest();
        if (!root.TryGetProperty("assets", out var assetsElement) || assetsElement.ValueKind != JsonValueKind.Array ||
            assetsElement.GetArrayLength() is < 1 or > 2) throw InvalidManifest();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var assets = new List<TestAsset>();
        foreach (var item in assetsElement.EnumerateArray())
        {
            RequireObject(item);
            var name = Text(item, "name", 64);
            if (!IsKnownAsset(name) || !names.Add(name)) throw InvalidManifest();
            var path = Text(item, "path", 128);
            if (path != $"test/builds/{buildId}/{name}") throw InvalidManifest();
            var sha256 = Text(item, "sha256", 64);
            if (!IsSha256(sha256) || !item.TryGetProperty("size", out var sizeElement) || sizeElement.ValueKind != JsonValueKind.Number ||
                !sizeElement.TryGetInt64(out var size) || size is <= 0 or > MaximumAssetBytes) throw InvalidManifest();
            assets.Add(new TestAsset(name, path, size, sha256.ToUpperInvariant()));
        }
        // Optional progressive build number (commit count) shown by the application; absent in records published before it existed.
        long buildNumber = 0;
        if (root.TryGetProperty("buildNumber", out var buildNumberElement) &&
            (buildNumberElement.ValueKind != JsonValueKind.Number || !buildNumberElement.TryGetInt64(out buildNumber) || buildNumber is <= 0 or > 9_999_999))
            throw InvalidManifest();
        // Optional level the build was published to; absent means alpha.
        var ring = root.TryGetProperty("ring", out var ringElement) && ringElement.ValueKind == JsonValueKind.String ? ringElement.GetString()! : string.Empty;
        return new TestRelease(version, buildId, tag, sequence, notes, assets) { BuildNumber = buildNumber, PublishedAtUtc = published, Ring = ring };
    }

    private static ApplicationReleaseNotes NotesFor(TestRelease release) => new(release.Version, release.ReleaseTag, release.Notes)
    {
        BuildId = release.BuildId, ReleaseTag = release.ReleaseTag, Sequence = release.Sequence, Channel = "test"
    };

    private Uri RequireBaseUri() => _baseUri ?? throw new ApplicationUpdateException("UPDATE-CONFIG", "Test updates are not configured for this build.");

    private static Uri? ParseBaseUri(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Contains('%') || baseUrl.Contains('\\') ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.Split('/').Any(part => part is "." or ".." || part.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))) return null;
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/", UriKind.Absolute);
    }

    private static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw InvalidManifest();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject()) if (!names.Add(property.Name)) throw InvalidManifest();
    }

    private static string Text(JsonElement element, string property, int maximumLength)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text || text.Length > maximumLength) throw InvalidManifest();
        return text;
    }

    private static bool IsKnownAsset(string name) => name is SetupAsset or PortableAsset;
    private static bool SameAddress(Uri left, Uri right) => left.IsAbsoluteUri &&
        string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal);
    private static void RequireAssetName(string name)
    {
        if (!IsKnownAsset(name)) throw new ApplicationUpdateException("UPDATE-ASSET", "The requested application file is not supported.");
    }

    private static bool IsLowerHex(string value, int length) => value.Length == length &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static ApplicationUpdateException InvalidManifest(Exception? error = null) =>
        new("UPDATE-MANIFEST", "The test update information is incomplete or invalid. No update was accepted.", error);
    private static ApplicationUpdateException UnknownInstalledBuild() =>
        new("UPDATE-TEST-BUILD-UNKNOWN", "This installed build is not listed in the test update history. Install the latest test release once to enable updates.");

    public void Dispose() => _httpClient.Dispose();

    private sealed record TestAsset(string Name, string Path, long Size, string Sha256);
    private sealed record TestRelease(Version Version, string BuildId, string ReleaseTag, long Sequence, string Notes, List<TestAsset> Assets)
    {
        public long BuildNumber { get; init; }
        public DateTimeOffset PublishedAtUtc { get; init; }
        public string Ring { get; init; } = string.Empty;
    }

    private sealed record RingFeed(TestRelease? Stable, TestRelease? Candidate, TestRelease? Alpha, TestRelease? AgedAlpha, bool Published)
    {
        public TestRelease? Of(string ring) => ring switch { ReleaseRings.Stable => Stable, ReleaseRings.Candidate => Candidate, _ => Alpha };
    }
}
