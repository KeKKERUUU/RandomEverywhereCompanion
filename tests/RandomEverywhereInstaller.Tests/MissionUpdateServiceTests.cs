using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string MissionAssetUrl = "https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/v0.997-169.45/everywhere_all.json";
    private static byte[] PublishedMission(string id = "HEMSRandE", string revision = "169.45") => Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { id, title = "HEMS RANDOM AND EVERYWHERE MISSIONS 0.997 " + revision, padding = new string(' ', 5000) }));
    private static MissionUpdateInfo MissionInfo(byte[] bytes) => new(new("0.997", "169.45", null), "v0.997-169.45", "Release notes",
        new Uri(MissionAssetUrl), bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), "GitHub release");
    private static HttpResponseMessage BytesResponse(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class OversizedPackContent : HttpContent
    {
        public bool BodyRead { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 9 * 1024 * 1024; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BodyRead = true;
            throw new InvalidOperationException("Oversized response must be rejected before buffering.");
        }
    }

    private sealed class WaitingPackStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class WaitingPackContent(WaitingPackStream stream) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(stream);
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            throw new InvalidOperationException("Pack body must be streamed, not buffered.");
    }

    private static void PackBodyCancellation() => PackBodyCancellationAsync().GetAwaiter().GetResult();

    private static async Task PackBodyCancellationAsync()
    {
        using var stream = new WaitingPackStream();
        using var cancellation = new CancellationTokenSource();
        using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com") return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new WaitingPackContent(stream) };
        }));
        var operation = service.CheckAsync("FR", cancellation.Token);
        try
        {
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            var cancelled = false;
            try { await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { cancelled = true; }
            True(cancelled, "Cancellation during pack body reading must not return a usable update");
        }
        finally { cancellation.Cancel(); }
    }

    private static void PackRequiresCompleteXml()
    {
        var valid = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><!-- pack --><voicepack name=\"EN\" version=\"24\"><message key=\"A\"><o>Hello</o></message></voicepack>");
        Equal(24, PackUpdateService.ReadVersion(valid, "EN").Version);
        foreach (var xml in new[]
        {
            "<voicepack name=\"EN\" version=\"24\"><message>",
            "<voicepack name=\"EN\" version=\"24\"/><extra/>",
            "<wrapper><voicepack name=\"EN\" version=\"24\"/></wrapper>",
            "<voicepack xmlns=\"urn:foreign\" name=\"EN\" version=\"24\"/>",
            "<!DOCTYPE voicepack [<!ENTITY x 'hello'>]><voicepack name=\"EN\" version=\"24\">&x;</voicepack>"
        })
        {
            var rejected = false;
            try { PackUpdateService.ReadVersion(Encoding.UTF8.GetBytes(xml), "EN"); }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException) { rejected = true; }
            True(rejected, "Invalid complete pack XML must be rejected: " + xml);
        }
    }

    private static void PackReleaseIdentityAndSize()
    {
        const string url = "https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/voicepack-EN/EN.xml";
        var xml = Encoding.UTF8.GetBytes("<voicepack name=\"EN\" version=\"24\"/>");
        var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(xml));
        foreach (var scenario in new[] { "valid", "tag", "path", "file", "query", "port", "size", "digest" })
        {
            var assetUrl = scenario switch
            {
                "path" => url.Replace("voicepack-EN", "voicepack-DE"),
                "file" => url.Replace("/EN.xml", "/DE.xml"),
                "query" => url + "?other=true",
                "port" => url.Replace("github.com/", "github.com:444/"),
                _ => url
            };
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new
            {
                tag_name = scenario == "tag" ? "voicepack-DE" : "voicepack-EN",
                assets = new[] { new { name = "EN.xml", size = xml.Length + (scenario == "size" ? 1 : 0),
                    browser_download_url = assetUrl, digest = scenario == "digest" ? "sha256:" + new string('0', 64) : hash } }
            });
            var downloads = 0;
            using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
            {
                if (request.RequestUri!.Host == "api.github.com") return BytesResponse(metadata);
                downloads++;
                return BytesResponse(xml);
            }));
            var rejected = false;
            try
            {
                var result = service.CheckAsync("EN", CancellationToken.None).GetAwaiter().GetResult();
                True(result is { Version: 24, Source: "GitHub release" }, "Valid release result");
            }
            catch (InvalidDataException) { rejected = true; }
            Equal(scenario != "valid", rejected);
            Equal(scenario is "valid" or "size" or "digest" ? 1 : 0, downloads);
        }
    }

    private static void PackRedirectsStayBounded()
    {
        const string asset = "https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/voicepack-EN/EN.xml";
        var xml = Encoding.UTF8.GetBytes("<voicepack name=\"EN\" version=\"24\"/>");
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "voicepack-EN", assets = new[] {
            new { name = "EN.xml", size = xml.Length, browser_download_url = asset } } });
        foreach (var target in new[] {
            "https://release-assets.githubusercontent.com/asset?signature=example",
            "https://objects.githubusercontent.com/asset",
            "https://unexpected.example/asset",
            "http://release-assets.githubusercontent.com/asset",
            "https://release-assets.githubusercontent.com:444/asset",
            "https://user@release-assets.githubusercontent.com/asset",
            "/another/repository/releases/download/tag/EN.xml",
            asset })
        {
            var visited = new List<string>();
            using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                visited.Add(url);
                if (request.RequestUri.Host == "api.github.com") return BytesResponse(metadata);
                if (url != asset) return BytesResponse(xml);
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
                return response;
            }));
            var accepted = target.StartsWith("https://release-assets.githubusercontent.com/", StringComparison.Ordinal) ||
                target.StartsWith("https://objects.githubusercontent.com/", StringComparison.Ordinal);
            var rejected = false;
            try { service.CheckAsync("EN", CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { rejected = true; }
            Equal(!accepted, rejected);
            Equal(accepted ? 3 : target == asset ? 7 : 2, visited.Count);
        }
        using var metadataRedirect = new PackUpdateService(new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://unexpected.example/metadata");
            return response;
        }));
        var metadataRejected = false;
        try { metadataRedirect.CheckAsync("EN", CancellationToken.None).GetAwaiter().GetResult(); }
        catch (InvalidDataException) { metadataRejected = true; }
        True(metadataRejected, "Metadata cannot redirect away from its exact endpoint");
    }

    private static void PackRejectsOversizedBeforeBuffering()
    {
        foreach (var fallback in new[] { false, true })
        {
            using var content = new OversizedPackContent();
            using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
                fallback && request.RequestUri!.Host == "api.github.com"
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
            var rejected = false;
            try { service.CheckAsync("FR", CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { rejected = true; }
            True(rejected, "Oversized metadata or fallback pack is rejected");
            True(!content.BodyRead, "Oversized response was never buffered");
        }
    }

    /// <summary>The MSFS Store edition keeps Community under a LocalCache link made by Windows; any other link stays refused.</summary>
    private static void StoreLocalCacheLinkIsTolerated()
    {
        var profile = Path.Combine(Path.GetTempPath(), "store-layout-fixture", "AppData", "Local");
        True(MissionUpdateService.IsStoreLocalCache(new DirectoryInfo(Path.Combine(profile, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache"))), "Store LocalCache link");
        True(!MissionUpdateService.IsStoreLocalCache(new DirectoryInfo(Path.Combine(profile, "Games", "LocalCache"))), "A LocalCache outside Packages is not tolerated");
        True(!MissionUpdateService.IsStoreLocalCache(new DirectoryInfo(Path.Combine(profile, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalState"))), "Other package links are not tolerated");
    }

    /// <summary>FR is committed under voicepacks/ before its release exists: the channel falls back to the repository file.</summary>
    private static void PackFallsBackToRepositoryFile() => PackFallsBackToRepositoryFileAsync().GetAwaiter().GetResult();

    /// <summary>Issue 86: a 504 from the release gateway must not hide a pack that the repository holds.</summary>
    private static void PackSurvivesGatewayFailure()
    {
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><voicepack name=\"FR\" language=\"FR\" version=\"14\" basever=\"24\"><message key=\"A\"><o>Salut</o></message></voicepack>");
        using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
            request.RequestUri!.Host == "api.github.com" ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout) : BytesResponse(xml)));
        var pack = service.CheckAsync("FR", CancellationToken.None).GetAwaiter().GetResult();
        True(pack is { Version: 14, Source: "GitHub repository" }, "A 504 on the release channel did not fall back to the repository file");
    }

    private static async Task PackFallsBackToRepositoryFileAsync()
    {
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><voicepack name=\"FR\" language=\"FR\" version=\"14\" basever=\"24\"><message key=\"A\"><o>Salut</o></message></voicepack>");
        var urls = new List<string>();
        using var service = new PackUpdateService(new StubHttpMessageHandler(request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri.Host == "api.github.com" ? new HttpResponseMessage(HttpStatusCode.NotFound) : BytesResponse(xml);
        }));
        var pack = await service.CheckAsync("FR", CancellationToken.None);
        True(pack is { Version: 14, BaseVersion: 24, Source: "GitHub repository" }, "FR pack from the repository");
        True(urls.Count == 2 && urls[1] == "https://raw.githubusercontent.com/davierosoft/HEMS-random-everywhere-mission/main/voicepacks/FR.xml", "Fallback URL: " + string.Join(" ", urls));
        using var none = new PackUpdateService(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        True(await none.CheckAsync("XX", CancellationToken.None) is null, "Nothing published anywhere gives null");
    }

    private static void MissionUpdateMetadata()
    {
        var bytes = PublishedMission();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "v0.997-169.45", body = "## Improvements\nDetails", draft = false,
            assets = new[] { new { name = "everywhere_all.json", size = bytes.Length, browser_download_url = MissionAssetUrl, digest = "sha256:" + MissionInfo(bytes).Sha256 } } });
        var calls = 0;
        using var service = new MissionUpdateService(new StubHttpMessageHandler(request =>
        {
            Equal(MissionUpdateService.Api, request.RequestUri!.AbsoluteUri); calls++;
            return BytesResponse(metadata);
        }));
        var update = service.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Equal("0.997 169.45", update.Version.Display);
        Equal("## Improvements\nDetails", update.Notes);
        Equal(1, calls);
        Equal(bytes.Length, (int)update.Size);
    }

    private static void MissionDownloadValidation()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var valid = PublishedMission();
            foreach (var (payload, update, accepted) in new[]
            {
                (valid, MissionInfo(valid), true),
                (valid, MissionInfo(valid) with { Sha256 = new string('0', 64) }, false),
                (PublishedMission("OTHER"), MissionInfo(PublishedMission("OTHER")), false),
                (PublishedMission(revision: "169.9"), MissionInfo(PublishedMission(revision: "169.9")), false),
                (Encoding.UTF8.GetBytes("{broken json"), MissionInfo(Encoding.UTF8.GetBytes("{broken json")), false),
                (valid, MissionInfo(valid) with { Size = valid.Length + 1 }, false)
            })
            {
                var path = Path.Combine(directory, Guid.NewGuid() + ".json");
                using var service = new MissionUpdateService(new StubHttpMessageHandler(_ => BytesResponse(payload)));
                var succeeded = false;
                try { service.DownloadAsync(update, path, null, CancellationToken.None).GetAwaiter().GetResult(); succeeded = true; }
                catch (Exception e) when (e is ApplicationUpdateException or JsonException) { }
                Equal(accepted, succeeded);
                Equal(accepted, File.Exists(path));
                if (accepted) True(File.ReadAllBytes(path).SequenceEqual(valid), "Verified mission bytes changed.");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void MissionDownloadSurvivesGatewayFailure()
    {
        // Issue 86: GitHub's release-download gateway answers 504 while the file is fine.
        var directory = CreateTemporaryDirectory();
        try
        {
            var bytes = PublishedMission();
            var delay = TimeSpan.FromMilliseconds(1);
            var listing = Encoding.UTF8.GetBytes("{\"assets\":[{\"name\":\"everywhere_all.json\",\"id\":4242}]}");
            HttpResponseMessage Gateway(HttpRequestMessage request, bool api, bool main, List<string> urls)
            {
                var url = request.RequestUri!.AbsoluteUri;
                urls.Add(url);
                if (url.StartsWith("https://github.com/", StringComparison.Ordinal)) return new(HttpStatusCode.GatewayTimeout);
                if (url.EndsWith("/releases/tags/v0.997-169.45", StringComparison.Ordinal)) return BytesResponse(listing);
                if (url.EndsWith("/releases/assets/4242", StringComparison.Ordinal)) return api ? BytesResponse(bytes) : new(HttpStatusCode.BadGateway);
                if (url.StartsWith("https://raw.githubusercontent.com/", StringComparison.Ordinal)) return main ? BytesResponse(bytes) : new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.NotFound);
            }

            // D01: the tag URL is retried, then the API asset serves the file.
            var urls = new List<string>();
            var path = Path.Combine(directory, "api.json");
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => Gateway(r, true, true, urls)), null, null, delay))
                service.DownloadAsync(MissionInfo(bytes), path, null, CancellationToken.None).GetAwaiter().GetResult();
            True(File.ReadAllBytes(path).SequenceEqual(bytes), "The API asset was not installed");
            Equal(3, urls.Count(u => u.StartsWith("https://github.com/", StringComparison.Ordinal)));
            True(urls.Any(u => u.EndsWith("/releases/assets/4242", StringComparison.Ordinal)), "The API asset was not tried");
            True(!urls.Any(u => u.StartsWith("https://raw.githubusercontent.com/", StringComparison.Ordinal)), "main was tried although the API answered");
            var log = RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Snapshot();
            True(log.Contains("mission source failed; url=https://github.com/") && log.Contains("status=HTTP 504") && log.Contains("mission served by a fallback source; url=https://api.github.com/repos/") && log.Contains("/releases/assets/4242"), "The log lacks the URL and status of each attempt or the source that served the file");

            // D02: main is used only with a published SHA-256, and a file with another hash is refused.
            urls = [];
            path = Path.Combine(directory, "main.json");
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => Gateway(r, false, true, urls)), null, null, delay))
                service.DownloadAsync(MissionInfo(bytes), path, null, CancellationToken.None).GetAwaiter().GetResult();
            True(File.ReadAllBytes(path).SequenceEqual(bytes), "The file on main was not installed");
            urls = [];
            var refused = Path.Combine(directory, "refused.json");
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => Gateway(r, false, true, urls)), null, null, delay))
            {
                try { service.DownloadAsync(MissionInfo(bytes) with { Sha256 = new string('0', 64) }, refused, null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A file with another SHA-256 was installed"); }
                catch (ApplicationUpdateException) { }
            }
            True(!File.Exists(refused), "A refused file stayed on disk");
            urls = [];
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => Gateway(r, false, true, urls)), null, null, delay))
            {
                try { service.DownloadAsync(MissionInfo(bytes) with { Sha256 = null }, Path.Combine(directory, "nohash.json"), null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("main used without a published SHA-256"); }
                catch (ApplicationUpdateException) { }
            }
            True(!urls.Any(u => u.StartsWith("https://raw.githubusercontent.com/", StringComparison.Ordinal)), "main was requested without a published SHA-256");

            // D03: every source failing gives a clear message with the status and the addresses.
            urls = [];
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => Gateway(r, false, false, urls)), null, null, delay))
            {
                try { service.DownloadAsync(MissionInfo(bytes), Path.Combine(directory, "none.json"), null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Download succeeded with every source failing"); }
                catch (ApplicationUpdateException error)
                {
                    True(error.Message.Contains("GitHub did not answer") && error.Message.Contains("Try again in a few minutes") && error.Message.Contains(MissionAssetUrl) && error.Message.Contains("raw.githubusercontent.com"),
                        "Message lacks status or addresses: " + error.Message);
                }
            }
            Equal(0, Directory.GetFiles(directory, "none.json").Length);

            // D04 (issue 167): the index announced a build whose release is not published yet: the tag URL answers 404; one request, a clear code, no retries and no fallback sources.
            urls = [];
            using (var service = new MissionUpdateService(new StubHttpMessageHandler(r => { urls.Add(r.RequestUri!.AbsoluteUri); return new(HttpStatusCode.NotFound); }), null, null, delay))
            {
                try { service.DownloadAsync(MissionInfo(bytes), Path.Combine(directory, "missing.json"), null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A 404 asset was accepted"); }
                catch (ApplicationUpdateException error) { True(error.Code == "MISSION-NOT-PUBLISHED" && error.Message.Contains("not published yet"), "The 404 gave another error: " + error.Code + " " + error.Message); }
            }
            Equal(1, urls.Count);
            Equal(0, Directory.GetFiles(directory, "missing.json").Length);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void MissionRedirectGuard()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var calls = 0;
            using var service = new MissionUpdateService(new StubHttpMessageHandler(_ =>
            {
                calls++;
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://untrusted.example/mission.json"); return response;
            }));
            try { service.DownloadAsync(MissionInfo(PublishedMission()), Path.Combine(directory, "mission.json"), null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Untrusted redirect accepted."); }
            catch (ApplicationUpdateException) { }
            Equal(1, calls);
            Equal(0, Directory.GetFiles(directory).Length);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void MissionFallback()
    {
        var calls = 0;
        using var service = new MissionUpdateService(new StubHttpMessageHandler(request =>
        {
            calls++;
            Equal(MissionUpdateService.Api, request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.Forbidden);
        }));
        try { service.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A failed check returned a version."); }
        catch (HttpRequestException) { }
        Equal(1, calls);
    }

    private static void ETagCache()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            const string url = "https://api.github.com/repos/x/y/releases/latest";
            string? sent = null;
            var step = 0;
            var stub = new StubHttpMessageHandler(request =>
            {
                sent = request.Headers.TryGetValues("If-None-Match", out var values) ? values.First() : null;
                step++;
                if (step == 1)
                {
                    var first = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"v\":1}") };
                    first.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\"");
                    return first;
                }
                return new(step == 2 ? HttpStatusCode.NotModified : HttpStatusCode.Forbidden);
            });
            using var client = new HttpClient(new ETagCacheHandler(stub, directory));
            Equal("{\"v\":1}", client.GetStringAsync(url).GetAwaiter().GetResult());
            Equal(null, sent);
            // This test is about the conditional request and the limit, so it asks the network each time (a recent answer is otherwise served without asking).
            using var asking = UpdateNetworkPolicy.Force();
            Equal("{\"v\":1}", client.GetStringAsync(url).GetAwaiter().GetResult());
            Equal("\"abc\"", sent);
            // The limit is reached: the last answer is served instead of the error.
            Equal("{\"v\":1}", client.GetStringAsync(url).GetAwaiter().GetResult());
            // Without a cached copy the error goes through, and other hosts are never cached.
            try { client.GetStringAsync(url + "2").GetAwaiter().GetResult(); throw new InvalidOperationException("An uncached failure was hidden."); }
            catch (HttpRequestException) { }
            try { client.GetStringAsync("https://example.com/a").GetAwaiter().GetResult(); throw new InvalidOperationException("A foreign host was answered."); }
            catch (HttpRequestException) { }
            Equal(1, Directory.GetFiles(directory, "*.etag").Length);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void TrainScriptCheckAndInstall()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var content = Encoding.UTF8.GetBytes("{\"mission\":\"train\"}");
            var blob = TrainScriptService.BlobSha(content);
            var commit = new string('a', 40);
            var corrupt = false;
            using var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.EndsWith("/commits/main", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + commit + "\"}") };
                if (url.Contains("/contents/train.json", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + blob + "\",\"size\":" + content.Length + "}") };
                Equal("https://raw.example/" + commit + "/train.json", url);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? Encoding.UTF8.GetBytes("{\"mission\":\"edit\"}") : content) };
            })), "https://api.example/commits/main", "https://api.example/contents/train.json?ref={commit}", "https://raw.example/");
            var info = service.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            Equal(commit, info.Commit); Equal(blob, info.BlobSha);
            var path = Path.Combine(directory, "train.json");
            Equal(null, TrainScriptService.LocalSha(path));
            Equal(null, service.DownloadAsync(info, path, Path.Combine(directory, "bak"), CancellationToken.None).GetAwaiter().GetResult());
            Equal(blob, TrainScriptService.LocalSha(path));
            // A hand-edited copy is replaced only after it was kept.
            File.WriteAllText(path, "mine");
            var backup = service.DownloadAsync(info, path, Path.Combine(directory, "bak"), CancellationToken.None).GetAwaiter().GetResult();
            Equal("mine", File.ReadAllText(backup!)); Equal(blob, TrainScriptService.LocalSha(path));
            // A copy that fails the hash is never written.
            File.WriteAllText(path, "mine"); corrupt = true;
            try { service.DownloadAsync(info, path, null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("A corrupt script was accepted."); }
            catch (InvalidDataException) { }
            Equal("mine", File.ReadAllText(path));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>Issue 66 C02: the backup of an NTFS-encrypted train.json is made from its bytes and the new script still lands.</summary>
    private static void TrainScriptBackupOfAnEncryptedFile()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var content = Encoding.UTF8.GetBytes("{\"mission\":\"train\"}");
            var blob = TrainScriptService.BlobSha(content);
            var commit = new string('b', 40);
            using var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.EndsWith("/commits/main", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + commit + "\"}") };
                if (url.Contains("/contents/train.json", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + blob + "\",\"size\":" + content.Length + "}") };
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            })), "https://api.example/commits/main", "https://api.example/contents/train.json?ref={commit}", "https://raw.example/");
            var info = service.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            var path = Path.Combine(directory, "train.json");
            File.WriteAllText(path, "my encrypted copy");
            if (!OperatingSystem.IsWindows()) throw new TestRun.UnavailableException("Requires Windows EFS.");
            try { File.Encrypt(path); }
            catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            { throw new TestRun.UnavailableException("EFS is unavailable on this test volume: " + error.GetType().Name); }
            True(File.GetAttributes(path).HasFlag(FileAttributes.Encrypted), "Fixture is not encrypted");
            var backup = service.DownloadAsync(info, path, Path.Combine(directory, "bak"), CancellationToken.None).GetAwaiter().GetResult();
            Equal("my encrypted copy", File.ReadAllText(backup!));
            Equal(blob, TrainScriptService.LocalSha(path));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void TrainScriptShowsTheVersionWrittenInsideIt()
    {
        var script = Encoding.UTF8.GetBytes("{\"objectives\":[{\"commands\":[{\"set\": {\"local\": \"MIN_BUILD\"}, \"value\": 169089},\n  {\"set\": {\"local\": \"SCRIPT_BUILD\"}, \"value\": 169094}]}]}");
        Equal("169.94", TrainScriptService.ReadVersion(script));
        Equal("170.1", TrainScriptService.ReadVersion(Encoding.UTF8.GetBytes("{\"set\":{\"local\":\"SCRIPT_BUILD\"},\"value\":170001}")));
        Equal(null, TrainScriptService.ReadVersion(Encoding.UTF8.GetBytes("{\"mission\":\"train\"}")));
        var blob = TrainScriptService.BlobSha(script);
        var commit = new string('b', 40);
        using var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/commits/main", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + commit + "\"}") };
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"sha\":\"" + blob + "\",\"size\":" + script.Length + ",\"encoding\":\"base64\",\"content\":\"" + Convert.ToBase64String(script, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\\n", StringComparison.Ordinal) + "\"}") };
        })), "https://api.example/commits/main", "https://api.example/contents/train.json?ref={commit}", "https://raw.example/");
        Equal("169.94", service.CheckAsync(CancellationToken.None).GetAwaiter().GetResult().Version);
        var directory = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "train.json");
            Equal(null, TrainScriptService.LocalVersion(path));
            File.WriteAllBytes(path, script);
            Equal("169.94", TrainScriptService.LocalVersion(path));
        }
        finally { Directory.Delete(directory, true); }
    }
    private static void MissionDownloadOwnership()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "existing.json");
            File.WriteAllText(path, "user data");
            var bytes = PublishedMission();
            using var service = new MissionUpdateService(new StubHttpMessageHandler(_ => BytesResponse(bytes)));
            try { service.DownloadAsync(MissionInfo(bytes), path, null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Existing file replaced."); }
            catch (IOException) { }
            Equal("user data", File.ReadAllText(path));
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var cancelledPath = Path.Combine(directory, "cancelled.json");
            try { service.DownloadAsync(MissionInfo(bytes), cancelledPath, null, cancellation.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Cancellation ignored."); }
            catch (OperationCanceledException) { }
            False(File.Exists(cancelledPath), "Cancelled download left a file.");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void MissionCacheOwnership()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var original = Path.Combine(community, "untouched.txt");
            File.WriteAllText(original, "original");
            var appData = Path.Combine(root, "AppData");
            var oldCache = Directory.CreateDirectory(Path.Combine(root, ".RandomEverywhereCompanion", "MissionDownloads")).FullName;
            File.WriteAllText(Path.Combine(oldCache, "legacy-recovery.txt"), "preserve");
            var cache = MissionDownloadCache.Create(community, 100, appData);
            True(cache.FilePath.StartsWith(appData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Cache did not use the chosen application storage.");
            False(cache.FilePath.StartsWith(community + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Cache was created inside Community.");
            var unexpected = Path.Combine(Path.GetDirectoryName(cache.FilePath)!, "preserve.txt");
            File.WriteAllText(unexpected, "not owned");
            File.WriteAllText(cache.FilePath, "downloaded fixture");
            cache.Dispose();
            False(File.Exists(cache.FilePath), "Owned download was not cleaned up.");
            Equal("not owned", File.ReadAllText(unexpected));
            Equal("original", File.ReadAllText(original));
            Equal("preserve", File.ReadAllText(Path.Combine(oldCache, "legacy-recovery.txt")));
            Equal(1, Directory.GetFileSystemEntries(community).Length);
        }
        finally { Directory.Delete(root, true); }
    }
}
