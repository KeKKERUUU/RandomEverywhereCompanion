using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>The mission release as the index describes it: enough to offer and verify the download without asking the GitHub API.</summary>
public sealed record UpdateIndexMission(string Tag, long Size, string Sha256, string Notes);

/// <summary>The published custom script (train.json): blob hash, size and the version the script writes itself.</summary>
public sealed record UpdateIndexTrain(string BlobSha, long Size, string? Version);

/// <summary>A screen-language file of the mission texts (uitexts/&lt;CODE&gt;.json): where it is, its size, its identity and how many keys it carries (issue 95).</summary>
public sealed record UpdateIndexLanguage(string Code, string File, long Size, string Sha256, int Keys, string Version = "");

/// <summary>A voice pack of the mission (voicepacks/&lt;CODE&gt;.xml) with the version it declares inside.</summary>
public sealed record UpdateIndexVoicePack(string Code, string File, long Size, string Sha256, int Version, int BaseVersion);

/// <summary>One file of the authored Basepack: path relative to basepack/, size and git blob hash.</summary>
public sealed record UpdateIndexBasepackFile(string Path, long Size, string BlobSha);

/// <summary>The authored Basepack as the index lists it: the git tree hash of basepack/ and every file, so no GitHub API call is needed to compare it.</summary>
public sealed record UpdateIndexBasepack(string Tree, IReadOnlyList<UpdateIndexBasepackFile> Files);

public sealed record UpdateIndex(UpdateIndexMission? Mission, UpdateIndexTrain? Train, IReadOnlyList<UpdateIndexLanguage>? Languages = null,
    IReadOnlyList<UpdateIndexVoicePack>? VoicePacks = null, UpdateIndexBasepack? Basepack = null);

/// <summary>
/// One file at the root of the R&amp;E repository, ui-texts.json, already published with every build, carries an "updates" block that says what is
/// published: the mission release (tag, size, SHA-256) and the custom script (hash, size, version). The mission tool tools/ui-texts.js computes it from the
/// files of the repository. It is read from raw.githubusercontent.com, which is not subject to the 60-requests-an-hour limit of the unauthenticated GitHub API,
/// so a check costs one request instead of several API calls. Anything missing or wrong in the file means "unknown": callers then fall back to the API.
/// </summary>
public sealed class UpdateIndexService : IDisposable
{
    public const string Repository = "davierosoft/HEMS-random-everywhere-mission";
    public const string FileName = "ui-texts.json";
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10), Absent = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    private static (DateTime At, UpdateIndex? Value, string Source)? s_shared;
    private readonly HttpClient _client;
    private readonly Uri _uri;
    private readonly bool _shared;

    public UpdateIndexService() : this(new HttpClient(new GuardedHttpClientHandler { AllowAutoRedirect = true, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) },
        new Uri("https://raw.githubusercontent.com/" + Repository + "/main/" + FileName), true) { }

    internal UpdateIndexService(HttpClient client, Uri uri, bool shared = false)
    {
        _client = client; _uri = uri; _shared = shared;
        if (_client.DefaultRequestHeaders.UserAgent.Count == 0) _client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-UpdateIndex/1.0");
    }

    /// <summary>The published index, or null when it cannot be read or is not valid. The answer is kept for ten minutes, unless a manual check forces a new read.</summary>
    public async Task<UpdateIndex?> GetAsync(CancellationToken token)
    {
        var force = UpdateNetworkPolicy.IsForced;
        if (_shared)
        {
            lock (Gate) { if (!force && s_shared is { } kept && DateTime.UtcNow - kept.At < Fresh) return kept.Value; }
        }
        UpdateIndex? value = null;
        try
        {
            using var response = await _client.GetAsync(_uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var bytes = await ReadLimitedAsync(response, token).ConfigureAwait(false);
                value = Parse(bytes);
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidDataException)
        {
            if (token.IsCancellationRequested) throw;
            System.Diagnostics.Trace.TraceWarning("Update index unavailable: {0}", error.Message);
        }
        if (_shared) lock (Gate) s_shared = (DateTime.UtcNow, value, _uri.AbsoluteUri);
        return value;
    }

    internal static void ResetSharedForTests() { lock (Gate) s_shared = null; }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > MaximumBytes) throw new InvalidDataException("The update index is too large.");
        await using var stream = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaximumBytes) throw new InvalidDataException("The update index is too large.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Parses the file. A part that is missing or invalid is left out (null); the rest stays usable. Unknown schema versions give null.</summary>
    public static UpdateIndex? Parse(ReadOnlySpan<byte> content)
    {
        using var document = JsonDocument.Parse(content.ToArray());
        var top = document.RootElement;
        if (top.ValueKind != JsonValueKind.Object || !top.TryGetProperty("version", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 1
            || !top.TryGetProperty("updates", out var root) || root.ValueKind != JsonValueKind.Object) return null;
        UpdateIndexMission? mission = null;
        if (root.TryGetProperty("mission", out var m) && m.ValueKind == JsonValueKind.Object)
        {
            var tag = Text(m, "tag"); var sha = Text(m, "sha256").ToLowerInvariant();
            var size = m.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : 0;
            if (MissionReleaseVersion.FromTag(tag) is not null && Regex.IsMatch(sha, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
                && size > 0 && size <= MissionUpdateService.MaximumMissionBytes)
                {
                // Optional release text of that build (what the release page shows); a missing or oversized text leaves the notes empty, never blocks the update.
                var notes = Text(m, "notes");
                mission = new UpdateIndexMission(tag, size, sha, notes.Length <= 32 * 1024 ? notes : string.Empty);
            }
        }
        UpdateIndexTrain? train = null;
        if (root.TryGetProperty("train", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            var blob = Text(t, "blobSha").ToLowerInvariant();
            var size = t.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : 0;
            if (Regex.IsMatch(blob, "^[a-f0-9]{40}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) && size > 0 && size <= TrainScriptService.MaximumBytes)
                train = new UpdateIndexTrain(blob, size, Text(t, "version") is { Length: > 0 } version ? version : null);
        }
        var languages = new List<UpdateIndexLanguage>();
        if (root.TryGetProperty("languages", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in l.EnumerateObject())
            {
                var code = entry.Name;
                if (entry.Value.ValueKind != JsonValueKind.Object || !Regex.IsMatch(code, "^[A-Z]{2}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) continue;
                var file = Text(entry.Value, "file"); var sha = Text(entry.Value, "sha256").ToLowerInvariant();
                var size = entry.Value.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : 0;
                var keys = entry.Value.TryGetProperty("keys", out var k) && k.ValueKind == JsonValueKind.Number && k.TryGetInt32(out var count) ? count : 0;
                // The file is always uitexts/<CODE>.json: no other path is ever requested.
                if (file == "uitexts/" + code + ".json" && size > 0 && size <= Companion.MissionTextLanguageUpdateService.MaximumBytes &&
                    Regex.IsMatch(sha, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    {
                    // The mission build the translation was published with (issue 99); an older index has none and the language stays unversioned.
                    var version = Text(entry.Value, "version").Trim();
                    languages.Add(new UpdateIndexLanguage(code, file, size, sha, keys, version.Length <= 40 && version.All(c => c is >= ' ' and <= '~') ? version : string.Empty));
                }
            }
        }
        var packs = new List<UpdateIndexVoicePack>();
        if (root.TryGetProperty("voicepacks", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in v.EnumerateObject())
            {
                var code = entry.Name;
                if (entry.Value.ValueKind != JsonValueKind.Object || !Regex.IsMatch(code, "^[A-Z]{2}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) continue;
                var file = Text(entry.Value, "file"); var sha = Text(entry.Value, "sha256").ToLowerInvariant();
                var size = entry.Value.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : 0;
                var version = entry.Value.TryGetProperty("version", out var ve) && ve.ValueKind == JsonValueKind.Number && ve.TryGetInt32(out var vn) ? vn : 0;
                var basever = entry.Value.TryGetProperty("basever", out var bv) && bv.ValueKind == JsonValueKind.Number && bv.TryGetInt32(out var bn) ? bn : 0;
                if (file == "voicepacks/" + code + ".xml" && size > 0 && size <= PackUpdateService.MaximumPackBytes && version >= 1 &&
                    Regex.IsMatch(sha, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    packs.Add(new UpdateIndexVoicePack(code, file, size, sha, version, basever));
            }
        }
        UpdateIndexBasepack? basepack = null;
        if (root.TryGetProperty("basepack", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var tree = Text(b, "tree").ToLowerInvariant();
            var files = new List<UpdateIndexBasepackFile>();
            var valid = Regex.IsMatch(tree, "^[a-f0-9]{40}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { valid = false; break; }
                var path = Text(item, "path"); var sha = Text(item, "sha").ToLowerInvariant();
                var size = item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : -1;
                if (path.Length == 0 || size < 0 || !Regex.IsMatch(sha, "^[a-f0-9]{40}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) { valid = false; break; }
                files.Add(new UpdateIndexBasepackFile(path, size, sha));
            }
            // Path rules are enforced by the Basepack service when it builds its plan; an index that breaks them is ignored there.
            if (valid && files.Count > 0) basepack = new UpdateIndexBasepack(tree, files);
        }
        return new UpdateIndex(mission, train, languages, packs, basepack);
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    public void Dispose() => _client.Dispose();
}

/// <summary>The handler of the real update clients: it connects like <see cref="HttpClientHandler"/>, except in a test run (RE_NO_NETWORK=1), where it fails at once.</summary>
internal sealed class GuardedHttpClientHandler : HttpClientHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        UpdateNetworkPolicy.Offline ? throw new HttpRequestException("Network access is disabled in this run (RE_NO_NETWORK=1).") : base.SendAsync(request, cancellationToken);
}

/// <summary>
/// Lets a check the person asked for (the Recheck button) bypass the freshness window of the update caches, so that "check now" really asks.
/// Background checks keep using the cached answers.
/// </summary>
public static class UpdateNetworkPolicy
{
    private static readonly AsyncLocal<bool> Forced = new();
    private static long s_limitTicks;
    internal static bool IsForced => Forced.Value;

    /// <summary>True when the environment variable RE_NO_NETWORK is 1 (test runs): the real update handlers refuse to connect.</summary>
    internal static bool Offline => Environment.GetEnvironmentVariable("RE_NO_NETWORK") == "1";

    /// <summary>When a saved answer was last served because GitHub refused the request (limit reached or outage); null if it never happened in this run.</summary>
    public static DateTime? LimitServedAtUtc => Interlocked.Read(ref s_limitTicks) is var ticks and > 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;
    internal static void NoteLimitServed() => Interlocked.Exchange(ref s_limitTicks, DateTime.UtcNow.Ticks);
    public static IDisposable Force() { var previous = Forced.Value; Forced.Value = true; return new Restore(previous); }
    private sealed class Restore(bool previous) : IDisposable { public void Dispose() => Forced.Value = previous; }
}
