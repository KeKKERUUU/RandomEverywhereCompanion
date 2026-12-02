using System.Text.Json.Nodes;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void ReleaseBodiesFollowTheirTarget()
    {
        var calls = 0;
        const string appNotes = "App target 9.7.3\r\n<plain text>\n## Italiano\nNote pubblicate";
        using var app = new GitHubReleaseUpdateService(new StubHttpMessageHandler(request =>
        {
            if (calls == 5) { calls++; throw new HttpRequestException("fixture recheck failure"); }
            Equal("api.github.com", request.RequestUri!.Host);
            var body = JsonNode.Parse(CreateReleaseJson("v9.7." + (3 + calls), "RandomAndEverywhereCompanion.exe", 42, new string('A', 64)))!.AsObject();
            if (calls == 0) body["body"] = appNotes;
            else if (calls == 1) body["body"] = null;
            else if (calls == 3) body["body"] = "Different target 9.7.6";
            else if (calls == 4) body["body"] = "Already installed 9.7.7";
            calls++;
            return JsonResponse(body.ToJsonString());
        }));
        var first = app.CheckForUpdateAsync(new Version(1, 0, 0), "RandomAndEverywhereCompanion.exe", CancellationToken.None).GetAwaiter().GetResult()!;
        Equal(new Version(9, 7, 3), first.Version); Equal("v9.7.3", first.TagName); Equal(appNotes, first.Notes);
        for (var index = 1; index <= 2; index++)
        {
            var next = app.CheckForUpdateAsync(new Version(1, 0, 0), "RandomAndEverywhereCompanion.exe", CancellationToken.None).GetAwaiter().GetResult()!;
            Equal(new Version(9, 7, 3 + index), next.Version); Equal(string.Empty, next.Notes);
        }
        var last = app.CheckForUpdateAsync(new Version(1, 0, 0), "RandomAndEverywhereCompanion.exe", CancellationToken.None).GetAwaiter().GetResult()!;
        Equal("Different target 9.7.6", last.Notes); Equal(appNotes, first.Notes); Equal(4, calls);
        var installed = app.CheckForUpdateAsync(new Version(9, 7, 7), "RandomAndEverywhereCompanion.exe", CancellationToken.None).GetAwaiter().GetResult();
        True(installed is null, "Current release was offered as a reinstall");
        True(app.LastReleaseNotes is not null, "Current-version notes were discarded with the no-update result");
        Equal(new Version(9, 7, 7), app.LastReleaseNotes!.Version); Equal("v9.7.7", app.LastReleaseNotes.TagName); Equal("Already installed 9.7.7", app.LastReleaseNotes.Notes);
        try { app.CheckForUpdateAsync(new Version(9, 7, 7), "RandomAndEverywhereCompanion.exe", CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Expected fixture failure"); }
        catch (HttpRequestException) { }
        True(app.LastReleaseNotes is null, "Failed metadata recheck retained previous release notes");

        var missionCalls = 0;
        using var mission = new MissionUpdateService(new StubHttpMessageHandler(request =>
        {
            Equal("api.github.com", request.RequestUri!.Host);
            var tag = missionCalls++ == 0 ? "v0.997-169.99" : "v0.997-169.100";
            return JsonResponse(new JsonObject
            {
                ["tag_name"] = tag, ["body"] = "Notes for " + tag,
                ["assets"] = new JsonArray(new JsonObject
                {
                    ["name"] = "everywhere_all.json", ["size"] = 4096,
                    ["browser_download_url"] = "https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/" + tag + "/everywhere_all.json"
                })
            }.ToJsonString());
        }));
        var earlier = mission.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        var later = mission.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        Equal("Notes for " + earlier.Tag, earlier.Notes); Equal("Notes for " + later.Tag, later.Notes);
        True(earlier.Tag != later.Tag && earlier.Version != later.Version, "Fixture did not change mission target");
        Equal(2, missionCalls);
    }
}
