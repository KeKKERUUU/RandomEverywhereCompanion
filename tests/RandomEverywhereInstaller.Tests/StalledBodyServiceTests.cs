using System.Net;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Infrastructure.WorldData;

namespace RandomEverywhereInstaller.Tests;

// Issues 132-134: every service in scope ends on the service deadline when the server sends the headers and then stops, with no caller deadline.
internal static partial class Program
{
    private static HttpClient StalledClient() => new(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StallingContent([1]) }));

    private static void StalledBody(string name, Func<Task> action)
    {
        var previous = ResponseBody.DefaultInactivity;
        ResponseBody.DefaultInactivity = TimeSpan.FromMilliseconds(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            try { action().GetAwaiter().GetResult(); }
            catch (Exception error) when (HasTimeout(error)) { }
        }
        finally { ResponseBody.DefaultInactivity = previous; }
        True(clock.Elapsed < TimeSpan.FromSeconds(3), name + ": a stalled body ended on the service deadline (took " + clock.ElapsedMilliseconds + " ms)");
    }

    // The stall surfaces as a TimeoutException somewhere in the chain (possibly wrapped by the service); anything else is a different failure.
    private static bool HasTimeout(Exception? error) { for (; error is not null; error = error.InnerException) if (error is TimeoutException) return true; return false; }

    private static void EveryServiceEndsOnAStalledBody()
    {
        // 133: update index (an unavailable index is the documented fallback, not an error), train, pack and mission metadata.
        UpdateIndexService.ResetSharedForTests();
        using (var index = new UpdateIndexService(StalledClient(), new Uri("https://raw.test/ui-texts.json")))
            StalledBody("133 UpdateIndexService", async () => True(await index.GetAsync(CancellationToken.None) is null, "133: the stalled index is unavailable"));
        using (var train = new TrainScriptService(StalledClient(), "https://x/c", "https://x/d", "https://x/r/"))
            StalledBody("133 TrainScriptService.DownloadAsync", () => train.DownloadAsync(new TrainScriptInfo(new string('a', 40), new string('b', 40), 10), Path.Combine(Path.GetTempPath(), "train-" + Guid.NewGuid().ToString("N") + ".json"), null, CancellationToken.None));
        using (var pack = new PackUpdateService(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StallingContent([1]) })))
            StalledBody("133 PackUpdateService.CheckAsync", async () => { await pack.CheckAsync("DE", CancellationToken.None); });
        using (var mission = new MissionUpdateService(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StallingContent([1]) }), TimeSpan.FromMilliseconds(300), null, TimeSpan.Zero))
            StalledBody("133 MissionUpdateService.CheckAsync", async () => { await mission.CheckAsync(CancellationToken.None); });
        // 132: the stable release check.
        using (var release = new GitHubReleaseUpdateService(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StallingContent([1]) })))
            StalledBody("132 GitHubReleaseUpdateService.CheckForUpdateAsync", async () => { await release.CheckForUpdateAsync(new Version(1, 0), "setup.exe", CancellationToken.None); });
        // 134: language file, Basepack download cache, shared world data.
        var root = Path.Combine(Path.GetTempPath(), "re-stall-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var texts = new MissionTextService(Path.Combine(root, "texts"));
            using (var languages = new MissionTextLanguageUpdateService(texts, StalledClient()))
                StalledBody("134 MissionTextLanguageUpdateService.InstallAsync", () => languages.InstallAsync(new MissionLanguageUpdate("IT", "uitexts/IT.json", 10, new string('a', 64), 1, null, 0), CancellationToken.None));
            using (var cache = new BasepackDownloadCache(Path.Combine(root, "data"), "https://raw.test/", new string('c', 40)))
            {
                var file = new BasepackSoundFile("a.wav", 1000, new string((char)100, 40)) { SourcePath = "basepack/a.wav" };
                using var client = StalledClient();
                StalledBody("134 BasepackDownloadCache.OpenVerifiedAsync", async () => { await using var stream = await cache.OpenVerifiedAsync(client, "https://raw.test/a.wav", file, _ => { }, CancellationToken.None); });
            }
            var work = Directory.CreateDirectory(Path.Combine(root, "world", "work")).FullName;
            var world = new WorldDataService(Path.Combine(root, "world-data"), StalledClient());
            StalledBody("134 WorldDataService.SyncAsync", async () => { await world.SyncAsync(work, true, CancellationToken.None); });
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
