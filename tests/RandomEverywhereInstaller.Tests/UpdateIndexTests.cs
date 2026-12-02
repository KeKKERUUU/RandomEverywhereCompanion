using System.Net;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string IndexSha = "4863a3d0d4a67423aa4c7f3d3a56fe8627cd333acaf4457300fdd121af47c381";
    private const string IndexBlob = "2e9d994387d401460ce66b258ed18641f34d3991";

    private static byte[] IndexFile(string updates, int version = 1) =>
        Encoding.UTF8.GetBytes("{\"version\":" + version + ",\"mission\":\"0.997 170.18\",\"updates\":" + updates + ",\"fields\":[]}");

    private static string ValidUpdates =>
        "{\"mission\":{\"tag\":\"v0.997-170.18\",\"size\":12730424,\"sha256\":\"" + IndexSha + "\",\"notes\":\"## FIXES\\n- a fix\"},\"train\":{\"blobSha\":\"" + IndexBlob + "\",\"size\":77108,\"version\":\"170.12\"}}";

    private static void UpdateIndexParsing()
    {
        var index = UpdateIndexService.Parse(IndexFile(ValidUpdates)) ?? throw new InvalidOperationException("Valid index rejected");
        Equal("v0.997-170.18", index.Mission!.Tag);
        Equal(12730424L, index.Mission.Size);
        Equal(IndexSha, index.Mission.Sha256);
        Equal(IndexBlob, index.Train!.BlobSha);
        Equal("170.12", index.Train.Version);

        // A part that is wrong is left out; the other part stays usable.
        var badMission = UpdateIndexService.Parse(IndexFile("{\"mission\":{\"tag\":\"v0.997-170.18\",\"size\":1,\"sha256\":\"zz\"},\"train\":{\"blobSha\":\"" + IndexBlob + "\",\"size\":77108}}"))!;
        True(badMission.Mission is null && badMission.Train is not null, "A bad mission hash must drop only the mission part");
        var badTag = UpdateIndexService.Parse(IndexFile("{\"mission\":{\"tag\":\"latest\",\"size\":1,\"sha256\":\"" + IndexSha + "\"}}"))!;
        True(badTag.Mission is null, "A tag that is not a mission build must be ignored");
        var badTrain = UpdateIndexService.Parse(IndexFile("{\"train\":{\"blobSha\":\"abc\",\"size\":10}}"))!;
        True(badTrain.Train is null, "A short blob hash must be ignored");
        True(UpdateIndexService.Parse(IndexFile(ValidUpdates, 2)) is null, "An unknown manifest version must be ignored");
        True(UpdateIndexService.Parse(Encoding.UTF8.GetBytes("{\"version\":1,\"fields\":[]}")) is null, "A manifest without updates must be ignored");
    }

    private static void UpdateIndexAnswersWithoutTheApi()
    {
        UpdateIndexService.ResetSharedForTests();
        var apiCalls = 0;
        var indexCalls = 0;
        HttpResponseMessage Answer(HttpRequestMessage request)
        {
            if (request.RequestUri!.Host == "raw.test") { indexCalls++; return new(HttpStatusCode.OK) { Content = new ByteArrayContent(IndexFile(ValidUpdates)) }; }
            apiCalls++;
            return new(HttpStatusCode.Forbidden);
        }
        using var index = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(Answer)), new Uri("https://raw.test/ui-texts.json"));
        using var mission = new MissionUpdateService(new StubHttpMessageHandler(Answer), null, index);
        var published = mission.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Equal("v0.997-170.18", published.Tag);
        Equal(IndexSha, published.Sha256);
        Equal(12730424L, published.Size);
        Equal("https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/v0.997-170.18/everywhere_all.json", published.DownloadUri.AbsoluteUri);
        Equal("## FIXES\n- a fix", published.Notes); // the index carries the release text: no API call is needed to show the changelog
        Equal(0, apiCalls);

        using var train = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(Answer)), "https://api.test/commit", "https://api.test/contents?ref={commit}", "https://raw.test/", index);
        var script = train.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Equal(IndexBlob, script.BlobSha);
        Equal("170.12", script.Version);
        Equal(0, apiCalls);
        Equal(2, indexCalls); // each service owns its reader here: the shared window only applies to the application's own instance
    }

    private static void UpdateIndexWithoutNotesReadsTheReleaseText()
    {
        UpdateIndexService.ResetSharedForTests();
        var noNotes = "{\"mission\":{\"tag\":\"v0.997-170.18\",\"size\":12730424,\"sha256\":\"" + IndexSha + "\"}}";
        HttpResponseMessage Answer(HttpRequestMessage request) => request.RequestUri!.Host == "raw.test"
            ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(IndexFile(noNotes)) }
            : request.RequestUri.AbsoluteUri.Contains("/releases/tags/v0.997-170.18", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = new StringContent("{\"body\":\"## FIXES\\n- from the release\"}") }
                : new(HttpStatusCode.Forbidden);
        using var index = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(Answer)), new Uri("https://raw.test/ui-texts.json"));
        using var mission = new MissionUpdateService(new StubHttpMessageHandler(Answer), null, index);
        Equal("## FIXES\n- from the release", mission.CheckAsync(CancellationToken.None).GetAwaiter().GetResult().Notes);
        // A release text that cannot be read never fails the update check.
        UpdateIndexService.ResetSharedForTests();
        HttpResponseMessage Refuse(HttpRequestMessage request) => request.RequestUri!.Host == "raw.test" ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(IndexFile(noNotes)) } : new(HttpStatusCode.Forbidden);
        using var index2 = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(Refuse)), new Uri("https://raw.test/ui-texts.json"));
        using var mission2 = new MissionUpdateService(new StubHttpMessageHandler(Refuse), null, index2);
        Equal(string.Empty, mission2.CheckAsync(CancellationToken.None).GetAwaiter().GetResult().Notes);
    }

    // Issue 103: a translated pack made for a newer English base pack brings the English update with it, installed first.
    private static void PackUpdatePlanAddsTheEnglishPrerequisite()
    {
        PackPlanItem Pack(string name, int baseVersion, int published, bool available = true) => new(name, baseVersion, published, available);
        var english43 = Pack("EN", 0, 43);
        // The reported session: EN 41 installed, FR 29 and DE 28 need EN 43. Selecting only the translations installs EN first.
        var (install, skipped) = PackUpdatePlan.WithEnglish([Pack("FR", 43, 29), Pack("DE", 43, 28)], english43, 41);
        True(install.SequenceEqual(["EN", "FR", "DE"]) && skipped.Count == 0, "EN joins and goes first: " + string.Join(",", install));
        // EN already selected: not added twice, and it still goes first.
        install = PackUpdatePlan.WithEnglish([Pack("DE", 43, 28), english43], english43, 41).Install;
        True(install.SequenceEqual(["EN", "DE"]), "EN selected with the translation goes first: " + string.Join(",", install));
        // Installed English pack is adequate: nothing is added.
        install = PackUpdatePlan.WithEnglish([Pack("DE", 43, 28)], english43, 43).Install;
        True(install.SequenceEqual(["DE"]), "No prerequisite needed: " + string.Join(",", install));
        // The English update is too old or its file could not be read: the translation is left out and named, the others stay.
        var (kept, left) = PackUpdatePlan.WithEnglish([Pack("DE", 43, 28), Pack("FR", 36, 29)], Pack("EN", 0, 42), 41);
        True(kept.SequenceEqual(["FR"]) && left.SequenceEqual(["DE (EN 43)"]), "A translation without an adequate EN is skipped: " + string.Join(",", kept) + " / " + string.Join(",", left));
        (kept, left) = PackUpdatePlan.WithEnglish([Pack("DE", 43, 28)], Pack("EN", 0, 43, false), 41);
        True(kept.Count == 0 && left.Count == 1, "An unreadable EN update does not install the translation");
        // The English pack itself never depends on another pack.
        True(PackUpdatePlan.WithEnglish([english43], english43, 41).Install.SequenceEqual(["EN"]), "EN alone");
    }

    private static void UpdateIndexFallsBackToTheApi()
    {
        UpdateIndexService.ResetSharedForTests();
        var apiCalls = 0;
        HttpResponseMessage Answer(HttpRequestMessage request)
        {
            if (request.RequestUri!.Host == "raw.test") return new(HttpStatusCode.NotFound);
            apiCalls++;
            var release = "{\"tag_name\":\"v0.997-170.14\",\"name\":\"v0.997-170.14\",\"body\":\"notes\",\"assets\":[{\"name\":\"everywhere_all.json\",\"size\":1000,\"browser_download_url\":\"https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/v0.997-170.14/everywhere_all.json\"}]}";
            return new(HttpStatusCode.OK) { Content = new StringContent(release, Encoding.UTF8, "application/json") };
        }
        using var index = new UpdateIndexService(new HttpClient(new StubHttpMessageHandler(Answer)), new Uri("https://raw.test/ui-texts.json"));
        using var mission = new MissionUpdateService(new StubHttpMessageHandler(Answer), null, index);
        var published = mission.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Equal("v0.997-170.14", published.Tag);
        Equal("notes", published.Notes);
        Equal(1, apiCalls);
    }

    private static void UpdateVersionsNeverRollBack()
    {
        // The reported case: the copy is 170.12 and the saved answer says 169.94. 170.12 is the newer one (12 > 94 is wrong as text, right as the two numbers).
        True(TrainScriptService.CompareVersions("170.12", "169.94") > 0, "170.12 must be newer than 169.94");
        True(TrainScriptService.CompareVersions("169.94", "170.12") < 0, "169.94 must be older than 170.12");
        True(TrainScriptService.CompareVersions("170.9", "170.12") < 0, "Minor numbers compare as integers, not as text");
        Equal(0, TrainScriptService.CompareVersions("170.12", "170.12"));
        True(TrainScriptService.CompareVersions(null, "170.12") is null, "A missing version is not comparable");
        True(TrainScriptService.CompareVersions("abc", "170.12") is null, "A bad version is not comparable");
    }

    private static void UpdateNetworkIsOffInTestRuns()
    {
        using var handler = new GuardedHttpClientHandler();
        using var client = new HttpClient(handler);
        try { client.GetAsync("https://api.github.com/rate_limit").GetAwaiter().GetResult(); throw new InvalidOperationException("A test run reached the real network."); }
        catch (HttpRequestException) { }
        // A saved answer served because of a refusal is remembered, so the application can say so and offer nothing from it.
        var before = UpdateNetworkPolicy.LimitServedAtUtc;
        var directory = CreateTemporaryDirectory();
        try
        {
            var step = 0;
            var uri = new Uri("https://api.github.com/repos/x/y/releases/latest");
            using var cached = new HttpClient(new ETagCacheHandler(new StubHttpMessageHandler(_ =>
            {
                if (++step == 1)
                {
                    var first = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                    first.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"e\"");
                    return first;
                }
                return new(HttpStatusCode.Forbidden);
            }), directory));
            _ = cached.GetStringAsync(uri).GetAwaiter().GetResult();
            True(UpdateNetworkPolicy.LimitServedAtUtc == before, "A normal answer must not be reported as a limit");
            using (UpdateNetworkPolicy.Force()) _ = cached.GetStringAsync(uri).GetAwaiter().GetResult();
            True(UpdateNetworkPolicy.LimitServedAtUtc is { } at && at >= DateTime.UtcNow.AddMinutes(-1), "A saved answer served after a refusal must be reported");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void UpdateCacheServesRecentAnswersUnlessForced()
    {
        var folder = CreateTemporaryDirectory();
        try
        {
            var network = 0;
            var uri = new Uri("https://api.github.com/repos/x/y/releases/latest");
            using var client = new HttpClient(new ETagCacheHandler(new StubHttpMessageHandler(request =>
            {
                network++;
                if (request.Headers.Contains("If-None-Match")) return new(HttpStatusCode.NotModified);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json") };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                return response;
            }), folder));
            Equal("{\"a\":1}", client.GetStringAsync(uri).GetAwaiter().GetResult());
            Equal(1, network);
            Equal("{\"a\":1}", client.GetStringAsync(uri).GetAwaiter().GetResult());
            Equal(1, network); // recent: no request at all
            using (UpdateNetworkPolicy.Force())
            {
                Equal("{\"a\":1}", client.GetStringAsync(uri).GetAwaiter().GetResult());
                Equal(2, network); // asked again, answered "not modified"
            }
            Equal("{\"a\":1}", client.GetStringAsync(uri).GetAwaiter().GetResult());
            Equal(2, network); // and the confirmation made it fresh again
        }
        finally { Directory.Delete(folder, true); }
    }
}
