using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>Upstream R&E publication channel. Checks never write to Community or download a full mission.</summary>
public sealed class MissionUpdateService : IMissionUpdateService, IDisposable
{
    internal const string Repository = "davierosoft/HEMS-random-everywhere-mission";
    internal const string Api = "https://api.github.com/repos/" + Repository + "/releases/latest";
    internal const long MaximumMissionBytes = 256L * 1024 * 1024;
    private readonly HttpClient _client;
    private readonly TimeSpan _inactivityTimeout;
    private readonly TimeSpan _retryDelay;

    private readonly UpdateIndexService? _index;

    public MissionUpdateService() : this(new ETagCacheHandler(new GuardedHttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None
    }), null, new UpdateIndexService()) { }

    internal MissionUpdateService(HttpMessageHandler handler, TimeSpan? inactivityTimeout = null, UpdateIndexService? index = null, TimeSpan? retryDelay = null)
    {
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
        _index = index;
        _inactivityTimeout = inactivityTimeout ?? TimeSpan.FromSeconds(45);
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(5) };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-MissionUpdates/1.0");
    }

    public async Task<MissionUpdateInfo> CheckAsync(CancellationToken cancellationToken)
    {
        // The index file of the repository answers first (one request that the API limit does not count); the release API is the fallback.
        if (_index is not null && await _index.GetAsync(cancellationToken).ConfigureAwait(false) is { Mission: { } published } &&
            MissionReleaseVersion.FromTag(published.Tag) is { } indexed)
        {
            var indexedAsset = new Uri($"https://github.com/{Repository}/releases/download/{published.Tag}/everywhere_all.json", UriKind.Absolute);
            if (IsInitialAsset(indexedAsset))
            {
                // The notes travel in the index when the release publishes them; otherwise the text of that release is read once (best effort: it never blocks or fails the update).
                var notes = published.Notes.Length > 0 ? published.Notes : await TryReleaseNotesAsync(published.Tag, cancellationToken).ConfigureAwait(false);
                return new(indexed, published.Tag, notes, indexedAsset, published.Size, published.Sha256, "R&E update index");
            }
        }
        // GitHub is the only source: the release of the repository, never a copy elsewhere.
        using var response = await GetAsync(new Uri(Api), cancellationToken).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(response, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) throw Invalid("A draft is not a published mission release.");
        var tag = Text(root, "tag_name");
        var version = MissionReleaseVersion.FromTag(tag) ?? MissionReleaseVersion.FromTag(Text(root, "name"))
            ?? throw Invalid("The release has no supported mission revision.");
        var assets = root.GetProperty("assets").EnumerateArray().Where(a => Text(a, "name").Equals("everywhere_all.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (assets.Length != 1) throw Invalid("The release must contain exactly one everywhere_all.json asset.");
        var asset = assets[0];
        var size = asset.GetProperty("size").GetInt64();
        ValidateSize(size);
        var url = new Uri(Text(asset, "browser_download_url"), UriKind.Absolute);
        if (!IsInitialAsset(url)) throw Invalid("The mission asset is not from the configured repository.");
        var digest = Text(asset, "digest");
        string? hash = null;
        if (digest.Length > 0)
        {
            if (!Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                throw Invalid("The asset digest is invalid.");
            hash = digest[7..];
        }
        return new(version, tag, Text(root, "body"), url, size, hash, "GitHub release");
    }

    private async Task<string> TryReleaseNotesAsync(string tag, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await GetAsync(new Uri($"https://api.github.com/repos/{Repository}/releases/tags/{Uri.EscapeDataString(tag)}"), cancellationToken).ConfigureAwait(false);
            var bytes = await ReadLimitedAsync(response, 1024 * 1024, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            return Text(document.RootElement, "body");
        }
        catch (Exception error) when ((Retryable(error) || error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException) && !cancellationToken.IsCancellationRequested)
        {
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] mission release notes not read; status={Status(error)}");
            return string.Empty;
        }
    }

    public async Task<string> DownloadAsync(MissionUpdateInfo update, string destinationFile,
        IProgress<ApplicationUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        ValidateSize(update.Size);
        if (!IsInitialAsset(update.DownloadUri)) throw Invalid("Unsupported mission source.");
        var path = Path.GetFullPath(destinationFile);
        RequireUnlinkedParent(path);
        var created = false;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var phase = DownloadPhase.Waiting;
        void Report(DownloadPhase next, long received)
        {
            if (phase != next)
                System.Diagnostics.Trace.TraceInformation("Mission update phase={0}; elapsedMs={1}; bytes={2}", next, timer.ElapsedMilliseconds, received);
            phase = next;
            progress?.Report(new(received, update.Size) { Phase = next });
        }
        Report(DownloadPhase.Waiting, 0);
        try
        {
            using var response = await GetMissionAsync(update, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } length && length != update.Size)
                throw Invalid("The published size changed; check for updates again.");
            string hash;
            long received = 0;
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = true;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                var lastProgress = Environment.TickCount64;
                int count;
                while ((count = await WithDeadlineAsync(token => input.ReadAsync(buffer.AsMemory(), token).AsTask(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    received += count;
                    if (received > update.Size || received > MaximumMissionBytes) throw Invalid("The mission exceeds its published size.");
                    digest.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    if (phase == DownloadPhase.Waiting || Environment.TickCount64 - lastProgress >= 100)
                    {
                        Report(DownloadPhase.Downloading, received);
                        lastProgress = Environment.TickCount64;
                    }
                }
                hash = Convert.ToHexString(digest.GetHashAndReset());
            }
            if (received != update.Size) throw Invalid("The mission download is incomplete.");
            Report(DownloadPhase.Verifying, received);
            if (update.Sha256 is { } expected && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw Invalid("The mission SHA-256 does not match its published digest.");
            await using var file = File.OpenRead(path);
            using var json = await JsonDocument.ParseAsync(file, new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 }, cancellationToken).ConfigureAwait(false);
            var version = MissionReleaseVersion.FromTitle(Text(json.RootElement, "title"));
            if (Text(json.RootElement, "id") != MissionReleaseVersion.MissionId || version is null || MissionReleaseVersion.Compare(version, update.Version) != 0)
                throw Invalid("The downloaded mission identity or revision differs from the announced release.");
            System.Diagnostics.Trace.TraceInformation("Mission update verified; elapsedMs={0}; bytes={1}", timer.ElapsedMilliseconds, received);
            return hash;
        }
        catch
        {
            System.Diagnostics.Trace.TraceInformation("Mission update stopped; phase={0}; elapsedMs={1}; cancelled={2}", phase, timer.ElapsedMilliseconds, cancellationToken.IsCancellationRequested);
            // Only this attempt's newly created file is owned; never remove a pre-existing target.
            if (created) { RequireUnlinkedParent(path); File.Delete(path); }
            throw;
        }
    }

    private static bool Retryable(Exception error) =>
        error is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests }
        || error is ApplicationUpdateException { Code: "MISSION-TIMEOUT" };

    private static string Status(Exception error) => error is HttpRequestException { StatusCode: { } code } ? "HTTP " + (int)code : error is ApplicationUpdateException { Code: "MISSION-TIMEOUT" } ? "no answer" : error is HttpRequestException ? "no connection" : "unreadable answer";

    /// <summary>
    /// Issue 86: the release-download gateway of GitHub answers 504 now and then while the file is fine. The tag URL is tried three times,
    /// then the same asset through the API, then the file on main, which is accepted only when its SHA-256 is the published one.
    /// Whatever source answers, the caller still checks size, SHA-256 and mission identity before the file is installed.
    /// </summary>
    private async Task<HttpResponseMessage> GetMissionAsync(MissionUpdateInfo update, CancellationToken cancellationToken)
    {
        var tried = new List<string>();
        Exception? last = null;

        async Task<HttpResponseMessage?> Try(Uri url, string? accept, bool anyHttpFailure = false)
        {
            tried.Add(url.AbsoluteUri);
            try
            {
                var served = await WithDeadlineAsync(token => GetAsync(url, token, accept), cancellationToken).ConfigureAwait(false);
                if (tried.Count > 1) RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[INFO] [UPDATE] mission served by a fallback source; url={url.AbsoluteUri}; attempts={tried.Count}");
                return served;
            }
            catch (HttpRequestException missing) when (missing.StatusCode == HttpStatusCode.NotFound && url == update.DownloadUri && !cancellationToken.IsCancellationRequested)
            {
                // Issue 167: the index announced a build whose release is still a draft or was removed: not a network failure, not worth three retries
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] announced mission release not published; url={url.AbsoluteUri}; status=HTTP 404");
                throw new ApplicationUpdateException("MISSION-NOT-PUBLISHED", "The announced mission release is not published yet. Try again in a few minutes.", missing);
            }
            catch (Exception error) when ((Retryable(error) || (anyHttpFailure && error is HttpRequestException)) && !cancellationToken.IsCancellationRequested)
            {
                last = error;
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] mission source failed; url={url.AbsoluteUri}; status={Status(error)}");
                return null;
            }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(_retryDelay * attempt, cancellationToken).ConfigureAwait(false);
            if (await Try(update.DownloadUri, null).ConfigureAwait(false) is { } direct) return direct;
        }

        // The id of the asset is in the release listing; the API serves the same bytes through another gateway.
        try
        {
            var release = new Uri($"https://api.github.com/repos/{Repository}/releases/tags/{Uri.EscapeDataString(update.Tag)}");
            tried.Add(release.AbsoluteUri);
            using var listing = await WithDeadlineAsync(token => GetAsync(release, token), cancellationToken).ConfigureAwait(false);
            var bytes = await ReadLimitedAsync(listing, 1024 * 1024, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            var asset = document.RootElement.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => Text(a, "name").Equals("everywhere_all.json", StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("id", out var id) && id.TryGetInt64(out var assetId) && assetId > 0 &&
                await Try(new Uri($"https://api.github.com/repos/{Repository}/releases/assets/{assetId}"), "application/octet-stream", true).ConfigureAwait(false) is { } viaApi)
                return viaApi;
        }
        catch (Exception error) when ((Retryable(error) || error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException) && !cancellationToken.IsCancellationRequested)
        {
            last ??= error;
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] mission release listing failed; url={tried[^1]}; status={Status(error)}");
        }

        // The file on main is the last source and only a published digest can vouch for it.
        if (update.Sha256 is not null &&
            await Try(new Uri($"https://raw.githubusercontent.com/{Repository}/main/everywhere_all.json"), null, true).ConfigureAwait(false) is { } fromMain)
            return fromMain;

        if (last is ApplicationUpdateException { Code: "MISSION-TIMEOUT" } timeout) throw timeout;
        var reason = last is null ? "no source" : Status(last);
        throw new ApplicationUpdateException("MISSION-SOURCE",
            $"GitHub did not answer ({reason}). Try again in a few minutes. First address: {update.DownloadUri.AbsoluteUri}. Last address tried: {(tried.Count > 0 ? tried[^1] : update.DownloadUri.AbsoluteUri)}.", last);
    }

    private async Task<T> WithDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken caller)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(_inactivityTimeout);
        try { return await operation(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!caller.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ApplicationUpdateException("MISSION-TIMEOUT", "The mission download stopped responding. Check your connection and try again.", error);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token, string? accept = null)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!Allowed(url)) throw Invalid("The mission source redirected to an untrusted host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (accept is not null) request.Headers.Accept.ParseAdd(accept);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var target = response.Headers.Location;
                response.Dispose();
                if (target is null) throw Invalid("The source returned an empty redirect.");
                url = target.IsAbsoluteUri ? target : new Uri(url, target);
                continue;
            }
            if (!response.IsSuccessStatusCode) { var status = response.StatusCode; response.Dispose(); throw new HttpRequestException($"Mission source HTTP {(int)status}.", null, status); }
            return response;
        }
        throw Invalid("Too many mission download redirects.");
    }

    private static bool IsInitialAsset(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Host == "github.com" && uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.Ordinal);

    private static bool Allowed(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.Host is "api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "raw.githubusercontent.com";

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        await using var stream = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        while (bytes.Length < limit)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - bytes.Length)), token).ConfigureAwait(false);
            if (count == 0) return bytes.ToArray();
            bytes.Write(buffer, 0, count);
        }
        if (await stream.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) > 0)
            throw Invalid("Release metadata exceeds the safety limit.");
        return bytes.ToArray();
    }

    internal static void RequireUnlinkedParent(string file)
    {
        for (var parent = new DirectoryInfo(Path.GetDirectoryName(file)!); parent is not null; parent = parent.Parent)
            if (!parent.Exists || (parent.Attributes & FileAttributes.ReparsePoint) != 0 && !IsStoreLocalCache(parent))
                throw Invalid("The mission cache path must exist and cannot traverse links.");
        if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw Invalid("The mission cache file cannot be a link.");
    }

    /// <summary>Windows itself redirects the LocalCache of a Store app (MSFS Store edition): %LOCALAPPDATA%\Packages\<package>\LocalCache. It is the only link tolerated.</summary>
    internal static bool IsStoreLocalCache(DirectoryInfo directory) =>
        directory.Name.Equals("LocalCache", StringComparison.OrdinalIgnoreCase) &&
        directory.Parent?.Parent is { } packages && packages.Name.Equals("Packages", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement value, string name) => value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;
    private static void ValidateSize(long size) { if (size <= 0 || size > MaximumMissionBytes) throw Invalid("The published mission size is invalid."); }
    private static ApplicationUpdateException Invalid(string message) => new("MISSION-UPDATE", message);
    public void Dispose() => _client.Dispose();
}
