using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>A voice pack published on the pack channel: the release <c>voicepack-NAME</c> with the asset <c>NAME.xml</c>.</summary>
public sealed record PackUpdateInfo(string Name, int Version, int BaseVersion, string Tag, string Notes, string Source, byte[] Content, string Sha256);

/// <summary>
/// Reads the published text packs of the mission (EN, DE) from the public releases of the Companion repository. Packs are small XML files:
/// the check downloads them in memory, verifies size, origin and digest, and reports the version declared inside; nothing is written until
/// the caller installs the content through the voice runtime.
/// </summary>
public sealed class PackUpdateService : IDisposable
{
    internal const string Repository = "davierosoft/HEMS-random-everywhere-mission";
    internal const long MaximumPackBytes = 8L * 1024 * 1024;
    private readonly HttpClient _client;

    private readonly Func<CancellationToken, Task<UpdateIndex?>>? _index;

    public PackUpdateService() : this(new ETagCacheHandler(new GuardedHttpClientHandler { AllowAutoRedirect = false, UseCookies = false }))
    {
        _index = async token => { using var service = new UpdateIndexService(); return await service.GetAsync(token).ConfigureAwait(false); };
    }

    internal PackUpdateService(HttpMessageHandler handler, Func<CancellationToken, Task<UpdateIndex?>>? index = null)
    {
        _index = index;
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(2) };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-PackUpdates/1.0");
    }

    /// <summary>The published pack: its release, else the file of the repository (a pack such as FR may be committed before it is released); null when neither exists.</summary>
    public async Task<PackUpdateInfo?> CheckAsync(string name, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(name, "^[A-Z]{2}$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Unsupported pack name.");
        // Headers-only requests must retain a deadline while streaming their bodies too.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        cancellationToken = deadline.Token;
        if (await CheckIndexAsync(name, cancellationToken).ConfigureAwait(false) is { } indexed) return indexed;
        try { return await CheckReleaseAsync(name, cancellationToken).ConfigureAwait(false); }
        // Issue 86: the release gateway of GitHub answers 5xx now and then; the pack committed to the same repository is the same text.
        catch (HttpRequestException error) when ((error.StatusCode is null or >= HttpStatusCode.InternalServerError) && !cancellationToken.IsCancellationRequested)
        {
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[WARN] [UPDATE] pack release failed; pack={name}; status={(error.StatusCode is { } code ? "HTTP " + (int)code : "no answer")}; trying the repository file");
            return await CheckRepositoryAsync(name, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PackUpdateInfo?> CheckReleaseAsync(string name, CancellationToken cancellationToken)
    {
        var tag = "voicepack-" + name;
        using var response = await GetAsync(new Uri($"https://api.github.com/repos/{Repository}/releases/tags/{tag}"), false, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return await CheckRepositoryAsync(name, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var metadata = await ReadLimitedAsync(response, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(metadata);
        var root = document.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return await CheckRepositoryAsync(name, cancellationToken).ConfigureAwait(false);
        if (!Text(root, "tag_name").Equals(tag, StringComparison.Ordinal))
            throw new InvalidDataException("The published pack belongs to a different release channel.");
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(item => Text(item, "name").Equals(name + ".xml", StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind != JsonValueKind.Object) return await CheckRepositoryAsync(name, cancellationToken).ConfigureAwait(false);
        var size = asset.GetProperty("size").GetInt64();
        if (size is <= 0 or > MaximumPackBytes) throw new InvalidDataException("The published pack has an unsupported size.");
        var url = new Uri(Text(asset, "browser_download_url"), UriKind.Absolute);
        var expectedPath = $"/{Repository}/releases/download/{tag}/{Text(asset, "name")}";
        if (url.Scheme != Uri.UriSchemeHttps || !url.AbsolutePath.Equals(expectedPath, StringComparison.Ordinal) ||
            !url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidDataException("The pack asset is not from the configured repository.");
        string? expected = null;
        var digest = Text(asset, "digest");
        if (digest.Length > 0)
        {
            if (!Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant)) throw new InvalidDataException("The pack digest is invalid.");
            expected = digest[7..];
        }
        using var download = await GetAsync(url, true, cancellationToken).ConfigureAwait(false);
        download.EnsureSuccessStatusCode();
        var content = await ReadLimitedAsync(download, MaximumPackBytes, cancellationToken).ConfigureAwait(false);
        if (content.LongLength != size) throw new InvalidDataException("The pack size does not match its published asset.");
        var hash = Convert.ToHexString(SHA256.HashData(content));
        if (expected is not null && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The pack SHA-256 does not match its published digest.");
        var (version, baseVersion) = ReadVersion(content, name);
        return new PackUpdateInfo(name, version, baseVersion, tag, Text(root, "body"), "GitHub release", content, hash);
    }

    /// <summary>
    /// The pack the mission index lists (updates.voicepacks): one raw download of voicepacks/NAME.xml checked against the published size and SHA-256,
    /// no GitHub API call. Null when the index does not list it or the file does not match; the release channel and the repository file follow.
    /// </summary>
    private async Task<PackUpdateInfo?> CheckIndexAsync(string name, CancellationToken cancellationToken)
    {
        if (_index is null) return null;
        UpdateIndex? index;
        try { index = await _index(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException) { if (cancellationToken.IsCancellationRequested) throw; return null; }
        if (index?.VoicePacks?.FirstOrDefault(pack => pack.Code == name) is not { } entry) return null;
        try
        {
            using var download = await GetAsync(new Uri($"https://raw.githubusercontent.com/{Repository}/main/{entry.File}", UriKind.Absolute), false, cancellationToken).ConfigureAwait(false);
            if (download.StatusCode != HttpStatusCode.OK) return null;
            var content = await ReadLimitedAsync(download, MaximumPackBytes, cancellationToken).ConfigureAwait(false);
            if (Companion.MissionTextLanguageUpdateService.ContentHash(content) != entry.Sha256) return null;
            var (version, baseVersion) = ReadVersion(content, name);
            if (version != entry.Version) return null;
            return new PackUpdateInfo(name, version, baseVersion, "main", string.Empty, "mission index", content, Convert.ToHexString(SHA256.HashData(content)));
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or XmlException) { return null; }
    }

    /// <summary>The pack file committed under voicepacks/ on the main branch, read only when the release channel has nothing for that pack.</summary>
    private async Task<PackUpdateInfo?> CheckRepositoryAsync(string name, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://raw.githubusercontent.com/{Repository}/main/voicepacks/{name}.xml", UriKind.Absolute);
        using var download = await GetAsync(url, false, cancellationToken).ConfigureAwait(false);
        if (download.StatusCode == HttpStatusCode.NotFound) return null;
        download.EnsureSuccessStatusCode();
        var content = await ReadLimitedAsync(download, MaximumPackBytes, cancellationToken).ConfigureAwait(false);
        var (version, baseVersion) = ReadVersion(content, name);
        return new PackUpdateInfo(name, version, baseVersion, "main", string.Empty, "GitHub repository", content, Convert.ToHexString(SHA256.HashData(content)));
    }

    private async Task<HttpResponseMessage> GetAsync(Uri initial, bool releaseAsset, CancellationToken token)
    {
        var url = initial;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            var allowed = url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
                url.UserInfo.Length == 0 && url.Fragment.Length == 0 &&
                (url == initial || (releaseAsset &&
                    url.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"));
            if (!allowed) throw new InvalidDataException("The pack source redirected to an unexpected destination.");
            var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var target = response.Headers.Location;
            response.Dispose();
            if (target is null) throw new InvalidDataException("The pack source returned an empty redirect.");
            url = target.IsAbsoluteUri ? target : new Uri(url, target);
        }
        throw new InvalidDataException("Too many pack download redirects.");
    }

    internal static (int Version, int BaseVersion) ReadVersion(byte[] content, string name)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0 };
        using var stream = new MemoryStream(content, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "voicepack" || reader.NamespaceURI.Length != 0)
            throw new InvalidDataException("The file is not a voice pack.");
        if (!string.Equals(reader.GetAttribute("name"), name, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The pack name differs from the release.");
        if (!int.TryParse(reader.GetAttribute("version"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version < 1)
            throw new InvalidDataException("The pack has no valid version.");
        _ = int.TryParse(reader.GetAttribute("basever"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var baseVersion);
        // Reading only the opening element would accept truncated or malformed downloads.
        while (reader.Read()) { }
        return (version, baseVersion);
    }

    private static string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, long limit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } length && length > limit) throw new InvalidDataException("The response is larger than allowed.");
        await using var input = await ResponseBody.OpenAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("The response is larger than allowed.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose() => _client.Dispose();
}
