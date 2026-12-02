using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>
/// Conditional requests for the GitHub API. The answer of a release or commit lookup is kept with its ETag; the next lookup sends it back and a "not modified" answer
/// costs neither time nor quota of the unauthenticated limit (60 requests an hour). When the limit is reached the last answer is served instead of an error.
/// Only GET requests to api.github.com are touched; nothing else passes through the cache.
/// </summary>
internal sealed class ETagCacheHandler : DelegatingHandler
{
    private const long MaximumBodyBytes = 8L * 1024 * 1024;
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(15);
    private readonly string _directory;

    internal static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RandomAndEverywhereCompanion", "HttpCache");

    public ETagCacheHandler(HttpMessageHandler inner, string? directory = null) : base(inner) => _directory = directory ?? DefaultDirectory;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { IsAbsoluteUri: true } uri || !uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var key = Key(uri);
        var cached = Read(key);
        // A recent answer is served without asking again: opening the application, the 30-minute timer and every page that needs the same
        // release must not each cost a request. A check the person asked for (UpdateNetworkPolicy.Force) always goes to the network.
        if (cached is { } recent && !UpdateNetworkPolicy.IsForced && Age(key) < FreshFor) return Serve(recent.Body, request);
        if (cached is not null) request.Headers.TryAddWithoutValidation("If-None-Match", cached.Value.ETag);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (cached is { } kept && (response.StatusCode == HttpStatusCode.NotModified || IsRateLimited(response)))
        {
            response.Dispose();
            // "Not modified" confirms the answer: it is fresh again. A limit or an outage does not, so the next call tries the network.
            if (response.StatusCode == HttpStatusCode.NotModified) Touch(key); else UpdateNetworkPolicy.NoteLimitServed();
            return Serve(kept.Body, request);
        }
        if (response.StatusCode == HttpStatusCode.OK && response.Headers.ETag is { } etag &&
            (response.Content.Headers.ContentLength ?? 0) is > 0 and <= MaximumBodyBytes)
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            Write(key, etag.ToString(), body);
            var type = response.Content.Headers.ContentType;
            response.Content = new ByteArrayContent(body);
            response.Content.Headers.ContentType = type;
        }
        return response;
    }

    // Limit (403/429) or a GitHub outage (5xx): the last good answer is better than an error.
    private static bool IsRateLimited(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429 || (int)response.StatusCode >= 500;

    private static HttpResponseMessage Serve(byte[] body, HttpRequestMessage request)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
    }

    private static string Key(Uri uri) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

    private (string ETag, byte[] Body)? Read(string key)
    {
        try
        {
            var tag = Path.Combine(_directory, key + ".etag");
            var body = Path.Combine(_directory, key + ".json");
            return File.Exists(tag) && File.Exists(body) ? (File.ReadAllText(tag, Encoding.ASCII).Trim(), File.ReadAllBytes(body)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private TimeSpan Age(string key)
    {
        try { return DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(_directory, key + ".etag")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return TimeSpan.MaxValue; }
    }

    private void Touch(string key)
    {
        try { File.SetLastWriteTimeUtc(Path.Combine(_directory, key + ".etag"), DateTime.UtcNow); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void Write(string key, string etag, byte[] body)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var bodyPath = Path.Combine(_directory, key + ".json");
            var tagPath = Path.Combine(_directory, key + ".etag");
            // The body goes first and the tag last: a tag is never found without its body.
            WriteAtomic(bodyPath, body);
            WriteAtomic(tagPath, Encoding.ASCII.GetBytes(etag));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
