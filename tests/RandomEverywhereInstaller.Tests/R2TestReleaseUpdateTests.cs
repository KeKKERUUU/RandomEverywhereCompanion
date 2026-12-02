using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string R2Root = "https://updates.example.test/companion/";
    private const string R2OldBuild = "1111111111";
    private const string R2NewBuild = "2222222222";
    private const string R2Setup = "RandomEverywhereCompanionSetup.exe";
    private const string R2Portable = "RandomAndEverywhereCompanion.exe";

    private static void RunR2TestUpdateContracts()
    {
        Run("Optional build catalog rechecks exact selection, withdrawal and compatibility", R2CatalogSelection);
        Run("Release channels offer the followed level and allow only the alpha to stable step back", R2ReleaseChannels);
        Run("R2 test updater orders same-version builds and keeps notes with the installed build", R2SameVersionOrdering);
        Run("R2 test updater does not reinstall a build or downgrade a numeric version", R2InstalledAndNumericVersions);
        Run("R2 test updater carries the optional progressive build number of the manifest", R2BuildNumber);
        Run("R2 test updater explains missing configuration releases and installed history", R2MissingConfigurationAndHistory);
        Run("R2 test updater rejects inconsistent identities asset paths and metadata types", R2InvalidManifestContracts);
        Run("R2 test updater bounds metadata and UTF8 notes before accepting a release", R2ManifestBudgets);
        Run("R2 test updater refuses redirects and never falls back to GitHub", R2OriginContracts);
        Run("R2 test updater downloads the selected verified file and reports progress", R2VerifiedDownload);
        Run("R2 test updater preserves existing files after corrupt interrupted or oversized downloads", R2FailedDownloadsPreserveFiles);
        Run("R2 test updater validates the selected download again before network or file writes", R2DownloadInputContracts);
        Run("R2 test updater uses safe cache identities and clears stale release notes", R2NotesAndCacheIdentity);
    }

    private static void R2CatalogSelection()
    {
        const string middle = "3333333333";
        var installed = R2Manifest(R2OldBuild, 10);
        var payload = Encoding.UTF8.GetBytes("middle build, not latest");
        var chosen = R2Manifest(middle, 11, notes: "Earlier optional build", size: payload.Length,
            sha256: Convert.ToHexString(SHA256.HashData(payload)));
        var newest = R2Manifest(R2NewBuild, 12);
        JsonObject Catalog(params JsonObject[] rows) => new()
        {
            ["schemaVersion"] = 1,
            ["builds"] = new JsonArray(rows.Select(row => row.DeepClone()).ToArray())
        };
        var catalog = Catalog(newest, chosen);
        var immutable = chosen;
        using var service = R2Service(request => request.RequestUri!.AbsoluteUri == R2Root + "test/builds/" + middle + "/" + R2Setup
            ? R2Response(payload, true) : JsonResponse((request.RequestUri.Segments[^1] switch
        {
            "catalog.json" => catalog,
            "release.json" when request.RequestUri.AbsolutePath.Contains(middle) => immutable,
            "release.json" when request.RequestUri.AbsolutePath.Contains(R2OldBuild) => installed,
            _ => throw new InvalidOperationException("Unexpected request outside the explicit selection")
        }).ToJsonString()));
        var token = CancellationToken.None;
        var version = new Version(1, 2, 64);
        var rows = service.ListCatalogAsync(R2Setup, token).GetAwaiter().GetResult();
        Equal(2, rows.Count);
        var selected = rows[1];
        Equal(middle, selected.BuildId);
        Equal("Earlier optional build", selected.Notes);
        void Verify() => service.VerifySelectionAsync(selected, version, true, token).GetAwaiter().GetResult();
        Verify();
        var folder = CreateTemporaryDirectory();
        try
        {
            var file = service.DownloadAsync(selected, folder, null, token).GetAwaiter().GetResult();
            True(File.ReadAllBytes(file).SequenceEqual(payload), "The selected historical asset was not downloaded");
        }
        finally { Directory.Delete(folder, true); }
        R2Expect("UPDATE-COMPATIBILITY", () => service.VerifySelectionAsync(selected, new Version(2, 0, 0), true, token).GetAwaiter().GetResult());
        R2Expect("UPDATE-COMPATIBILITY", () => service.VerifySelectionAsync(selected, version, false, token).GetAwaiter().GetResult());
        immutable = newest;
        R2Expect("UPDATE-MANIFEST", Verify);
        immutable = chosen;
        catalog = Catalog(newest);
        R2Expect("UPDATE-CATALOG", Verify);
        catalog = Catalog(chosen, chosen);
        R2Expect("UPDATE-MANIFEST", Verify);
        catalog = Catalog(Enumerable.Repeat(chosen, 17).ToArray());
        R2Expect("UPDATE-MANIFEST", Verify);
    }

    private static void R2ReleaseChannels()
    {
        const string stableId = "3333333333", candidateId = "4444444444", alphaId = "5555555555";
        var now = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var records = new Dictionary<string, JsonObject?>
        {
            ["stable"] = R2Manifest(stableId, 10), ["candidate"] = R2Manifest(candidateId, 20), ["alpha"] = R2Manifest(alphaId, 30)
        };
        long? installedStableBuildNumber = null;
        long minimumSequence = 0;
        var installedSequence = 15L;
        var installedId = R2OldBuild;
        var followed = "stable";
        R2TestReleaseUpdateService Service() => new(R2Root, installedId, new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var name = request.RequestUri.Segments[^1].Replace(".json", string.Empty);
            var record = path.Contains("/channels/") ? records[name]
                : records.Values.FirstOrDefault(item => item is not null && path.Contains((string)item["buildId"]!))
                    ?? (path.Contains(R2OldBuild) ? R2Manifest(R2OldBuild, installedSequence) : null);
            var response = record is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : JsonResponse(record.ToJsonString());
            response.RequestMessage = request;
            return response;
        })) { FollowedRing = () => followed, Clock = () => now, InstalledStableBuildNumber = installedStableBuildNumber, MinimumPreviewSequence = minimumSequence };
        var version = new Version(1, 2, 64);
        var token = CancellationToken.None;
        string? Offered()
        {
            using var service = Service();
            return service.CheckForUpdateAsync(version, R2Setup, token).GetAwaiter().GetResult()?.BuildId;
        }
        IReadOnlyList<ReleaseRingBuild> Rows()
        {
            using var service = Service();
            return service.ListRingsAsync(R2Setup, version, token).GetAwaiter().GetResult();
        }

        // The installed build (sequence 15) is an alpha: stable is a step back, offered by hand only.
        True(Offered() is null, "A stable follower was offered an older or a test build.");
        followed = "candidate"; Equal(candidateId, Offered());
        followed = "alpha"; Equal(alphaId, Offered());
        var rows = Rows();
        True(rows.All(row => row.State == ReleaseRingState.Available), "An alpha installation lost a permitted level.");
        using (var service = Service()) service.VerifyRingSelectionAsync(rows[0].Update!, version, token).GetAwaiter().GetResult();

        True(!rows[0].IsNewer && rows[1].IsNewer && rows[2].IsNewer, "Channel indicators included a rollback or missed a newer build.");

        // A public stable build has no R2 publication sequence. Order same-version previews by build number.
        installedId = "7777777777";
        installedStableBuildNumber = 100;
        records["candidate"]!["buildNumber"] = 101;
        records["alpha"]!["buildNumber"] = 102;
        followed = "candidate"; Equal(candidateId, Offered());
        followed = "alpha"; Equal(alphaId, Offered());
        True(Rows().Select(row => row.IsNewer).SequenceEqual([false, true, true]), "Incorrect indicators on a stable installation.");
        installedStableBuildNumber = 102;
        True(Offered() is null && Rows().All(row => !row.IsNewer), "Stable edition offered an equal or older build.");
        installedStableBuildNumber = null;

        // A pre-1.0 preview has a higher version string but predates the public release.
        installedStableBuildNumber = 511;
        minimumSequence = 21;
        followed = "candidate";
        var firstPublic = new Version(1, 0, 0);
        using (var service = Service())
        {
            True(service.CheckForUpdateAsync(firstPublic, R2Setup, token).GetAwaiter().GetResult() is null, "Old previews resurfaced after public version reset.");
            var levels = service.ListRingsAsync(R2Setup, firstPublic, token).GetAwaiter().GetResult();
            True(!levels[1].IsNewer && levels[2].IsNewer, "Public dropdown did not distinguish historical and newer previews.");
            followed = "alpha";
            Equal(alphaId, service.CheckForUpdateAsync(firstPublic, R2Setup, token).GetAwaiter().GetResult()?.BuildId);
        }
        installedStableBuildNumber = null;
        minimumSequence = 0;

        // Installed candidate: the older stable stays closed.
        installedId = candidateId;
        rows = Rows();
        Equal(ReleaseRingState.Older, rows[0].State); Equal(ReleaseRingState.Installed, rows[1].State);
        using (var service = Service())
            R2Expect("UPDATE-COMPATIBILITY", () => service.VerifyRingSelectionAsync(rows[0].Update!, version, token).GetAwaiter().GetResult());

        // A published level on the installed record counts even after the channel moved on.
        installedId = R2OldBuild; records["candidate"] = null;
        Equal(ReleaseRingState.Available, Rows()[0].State);

        // After four weeks without a newer alpha it becomes the candidate and the alpha level is empty.
        now = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
        rows = Rows();
        Equal(alphaId, rows[1].Update!.BuildId); Equal(ReleaseRingState.Empty, rows[2].State);
        followed = "candidate"; Equal(alphaId, Offered());
        followed = "stable"; True(Offered() is null, "An aged alpha reached the stable level.");

        // Without level records the single latest record is read as before.
        records["stable"] = records["alpha"] = null;
        using var legacy = new R2TestReleaseUpdateService(R2Root, R2OldBuild, new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var latest = path.EndsWith("latest.json", StringComparison.Ordinal);
            var response = path.Contains("/channels/") ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse(R2Manifest(latest ? R2NewBuild : R2OldBuild, latest ? 40 : 15).ToJsonString());
            response.RequestMessage = request;
            return response;
        })) { FollowedRing = () => "stable" };
        Equal(R2NewBuild, legacy.CheckForUpdateAsync(version, R2Setup, token).GetAwaiter().GetResult()?.BuildId);
    }

    private static void R2BuildNumber()
    {
        foreach (var number in new long?[] { 311, null })
        {
            using var service = R2Service(request =>
            {
                var manifest = request.RequestUri!.AbsolutePath.EndsWith("latest.json", StringComparison.Ordinal) ? R2Manifest(R2NewBuild, 11) : R2Manifest(R2OldBuild, 10);
                if (number is not null && request.RequestUri.AbsolutePath.EndsWith("latest.json", StringComparison.Ordinal)) manifest["buildNumber"] = number;
                return JsonResponse(manifest.ToJsonString());
            });
            var update = service.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult();
            True(update is not null, "The newer test build was not offered.");
            Equal(number ?? 0L, update!.BuildNumber);
        }
    }

    private static void R2SameVersionOrdering()
    {
        foreach (var candidateSequence in new long[] { 9, 10, 11 })
        {
            var requested = new List<string>();
            using var service = R2Service(request =>
            {
                requested.Add(request.RequestUri!.AbsolutePath);
                return JsonResponse((request.RequestUri.AbsolutePath.EndsWith("latest.json", StringComparison.Ordinal)
                    ? R2Manifest(R2NewBuild, candidateSequence, notes: "New build notes")
                    : R2Manifest(R2OldBuild, 10, notes: "Installed build notes")).ToJsonString());
            });
            var update = service.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult();
            Equal(2, requested.Count);
            Equal("/companion/test/builds/" + R2OldBuild + "/release.json", requested[1]);
            if (candidateSequence > 10)
            {
                True(update is not null, "A later test build with the same numeric version was missed.");
                Equal(R2NewBuild, update!.BuildId); Equal(11L, update.Sequence); Equal("test", update.Channel);
                Equal("1.2.64+" + R2NewBuild, update.DisplayVersion);
                Equal("New build notes", service.LastReleaseNotes!.Notes);
                Equal(update.BuildId, service.LastReleaseNotes.BuildId);
            }
            else
            {
                True(update is null, "An older or equal publication number was offered as an update.");
                Equal("Installed build notes", service.LastReleaseNotes!.Notes);
                Equal(R2OldBuild, service.LastReleaseNotes.BuildId);
            }
        }
    }

    private static void R2InstalledAndNumericVersions()
    {
        var calls = 0;
        using (var installed = R2Service(_ =>
        {
            calls++;
            return JsonResponse(R2Manifest(R2OldBuild, 20, notes: "Installed").ToJsonString());
        }))
        {
            True(installed.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult() is null,
                "The same build was offered again.");
            Equal(1, calls); Equal(R2OldBuild, installed.LastReleaseNotes!.BuildId);
        }

        calls = 0;
        using (var newer = R2Service(_ =>
        {
            calls++;
            return JsonResponse(R2Manifest(R2NewBuild, 1, version: "1.2.65").ToJsonString());
        }, installedBuildId: string.Empty))
        {
            var update = newer.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult();
            Equal(new Version(1, 2, 65), update!.Version); Equal(1, calls);
        }

        using var older = R2Service(request => JsonResponse((request.RequestUri!.AbsolutePath.EndsWith("latest.json", StringComparison.Ordinal)
            ? R2Manifest(R2NewBuild, 50, version: "1.2.63")
            : R2Manifest(R2OldBuild, 10, notes: "Installed, newer version")).ToJsonString()));
        True(older.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult() is null,
            "A high publication number permitted a numeric downgrade.");
        Equal("Installed, newer version", older.LastReleaseNotes!.Notes);
    }

    private static void R2MissingConfigurationAndHistory()
    {
        foreach (var endpoint in new string?[] { null, "", "http://updates.example.test/", "https://updates.example.test:8443/",
            "https://person:password@updates.example.test/", "https://updates.example.test/?token=x", "https://updates.example.test/#x",
            "https://updates.example.test/%2e%2e/", "not an address" })
        {
            var calls = 0;
            using var service = R2Service(_ => { calls++; throw new InvalidOperationException("An invalid endpoint reached the network."); }, baseUrl: endpoint);
            R2Expect("UPDATE-CONFIG", () => service.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
            Equal(0, calls);
        }
        using (var missing = R2Service(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
            R2Expect("UPDATE-TEST-NO-RELEASE", () => missing.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult());

        foreach (var kind in new[] { "missing", "wrong-build", "wrong-version", "empty-build" })
        {
            using var service = R2Service(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("latest.json", StringComparison.Ordinal))
                    return JsonResponse(R2Manifest(R2NewBuild, 20).ToJsonString());
                return kind == "missing" ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : JsonResponse(R2Manifest(kind == "wrong-build" ? R2NewBuild : R2OldBuild, 10,
                        version: kind == "wrong-version" ? "1.2.63" : "1.2.64").ToJsonString());
            }, installedBuildId: kind == "empty-build" ? string.Empty : R2OldBuild);
            R2Expect("UPDATE-TEST-BUILD-UNKNOWN", () => service.CheckForUpdateAsync(new Version(1, 2, 64), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
            True(service.LastReleaseNotes is null, "An unknown installed build retained unrelated notes.");
        }
    }

    private static void R2InvalidManifestContracts()
    {
        Action<JsonObject>[] changes =
        [
            root => root["schemaVersion"] = "1",
            root => root["schemaVersion"] = 2,
            root => root["application"] = "AnotherApp",
            root => root["channel"] = "stable",
            root => root["version"] = "1.2.64-test.1",
            root => root["version"] = "01.2.64",
            root => root["buildId"] = "ABCDEF1234",
            root => root["sourceCommit"] = new string('a', 40),
            root => root["releaseTag"] = "v1.2.64",
            root => root["sequence"] = 0,
            root => root["sequence"] = "20",
            root => root["buildNumber"] = 0,
            root => root["buildNumber"] = "307",
            root => root["buildNumber"] = 10_000_000,
            root => root["publishedAtUtc"] = "2026-11-10T12:00:00+01:00",
            root => root["notes"] = new JsonObject(),
            root => R2Asset(root)["name"] = "OtherSetup.exe",
            root => R2Asset(root)["path"] = "test/builds/" + R2OldBuild + "/" + R2Setup,
            root => R2Asset(root)["path"] = "../" + R2Setup,
            root => R2Asset(root)["path"] = "https://github.com/private/" + R2Setup,
            root => R2Asset(root)["size"] = 0,
            root => R2Asset(root)["size"] = (long)int.MaxValue + 1,
            root => R2Asset(root)["size"] = "42",
            root => R2Asset(root)["sha256"] = "invalid",
            root => root["assets"] = new JsonArray(),
            root => root["assets"]!.AsArray().Add(R2Asset(root).DeepClone())
        ];
        foreach (var change in changes)
        {
            var manifest = R2Manifest(R2NewBuild, 20);
            change(manifest);
            using var service = R2Service(_ => JsonResponse(manifest.ToJsonString()));
            R2Expect("UPDATE-MANIFEST", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
        }
        var duplicate = R2Manifest(R2NewBuild, 20).ToJsonString().Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1", StringComparison.Ordinal);
        using (var service = R2Service(_ => JsonResponse(duplicate)))
            R2Expect("UPDATE-MANIFEST", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
        using (var service = R2Service(_ => JsonResponse(R2Manifest(R2NewBuild, 20).ToJsonString())))
            R2Expect("UPDATE-ASSET", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Portable, CancellationToken.None).GetAwaiter().GetResult());
    }

    private static void R2ManifestBudgets()
    {
        var tooManyNotes = R2Manifest(R2NewBuild, 20, notes: new string('\u00e9', R2TestReleaseUpdateService.MaximumNotesBytes / 2 + 1));
        using (var service = R2Service(_ => JsonResponse(tooManyNotes.ToJsonString())))
            R2Expect("UPDATE-MANIFEST", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
        foreach (var knownLength in new[] { true, false })
        {
            var body = Encoding.UTF8.GetBytes(new string(' ', R2TestReleaseUpdateService.MaximumManifestBytes + 1));
            using var service = R2Service(_ => R2Response(body, knownLength));
            R2Expect("UPDATE-MANIFEST", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
        }
        var largest = R2Manifest(R2NewBuild, long.MaxValue, size: int.MaxValue,
            notes: new string('n', R2TestReleaseUpdateService.MaximumNotesBytes));
        using var boundary = R2Service(_ => JsonResponse(largest.ToJsonString()));
        var update = boundary.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult();
        Equal(long.MaxValue, update!.Sequence); Equal((long)int.MaxValue, update.Size);
    }

    private static void R2OriginContracts()
    {
        foreach (var redirect in new[] { true, false })
        {
            var calls = 0;
            using var service = R2Service(request =>
            {
                calls++;
                var response = redirect ? new HttpResponseMessage(HttpStatusCode.Redirect)
                    : JsonResponse(R2Manifest(R2NewBuild, 20).ToJsonString());
                if (redirect) response.Headers.Location = new Uri("https://github.com/private/release");
                else response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://another.example.test/latest.json");
                return response;
            });
            R2Expect("UPDATE-CHECK", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
            Equal(1, calls);
        }
        var root = CreateTemporaryDirectory();
        try
        {
            using var service = R2Service(_ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                { Headers = { Location = new Uri(R2Root + "elsewhere.exe") } });
            R2Expect("UPDATE-DOWNLOAD", () => service.DownloadAsync(R2DownloadInfo([1, 2, 3]), root, null, CancellationToken.None).GetAwaiter().GetResult());
            False(File.Exists(Path.Combine(root, R2Setup)), "A redirect published an executable.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void R2VerifiedDownload()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var payload = Encoding.UTF8.GetBytes("verified test installer payload");
            var progress = new R2DownloadProgress();
            using var service = R2Service(request =>
            {
                Equal(R2Root + "test/builds/" + R2NewBuild + "/" + R2Setup, request.RequestUri!.AbsoluteUri);
                True(request.Headers.CacheControl?.NoCache == true, "An update request allowed a cached channel answer without validation.");
                return R2Response(payload, true);
            });
            var file = service.DownloadAsync(R2DownloadInfo(payload), root, progress, CancellationToken.None).GetAwaiter().GetResult();
            True(File.ReadAllBytes(file).SequenceEqual(payload), "The verified bytes were not published.");
            False(File.Exists(file + ".partial"), "A completed download left a partial behind.");
            True(progress.Values.Any(item => item.Phase == DownloadPhase.Verifying && item.BytesReceived == payload.Length), "Verification progress was not reported.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void R2FailedDownloadsPreserveFiles()
    {
        var expected = Encoding.UTF8.GetBytes("expected test bytes");
        foreach (var fault in new[] { "hash", "short", "long", "header", "cancel", "encoding", "unavailable" })
        {
            var root = CreateTemporaryDirectory();
            try
            {
                var final = Path.Combine(root, R2Setup);
                File.WriteAllText(final, "previous verified file");
                var bytes = fault switch
                {
                    "short" => expected[..^1],
                    "long" => expected.Concat(new byte[] { 1 }).ToArray(),
                    "hash" => Enumerable.Repeat((byte)'x', expected.Length).ToArray(),
                    _ => expected
                };
                using var cancellation = new CancellationTokenSource();
                using var service = R2Service(_ =>
                {
                    if (fault == "unavailable") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    var response = R2Response(bytes, fault == "header");
                    if (fault == "header") response.Content.Headers.ContentLength = expected.Length + 1;
                    if (fault == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
                    return response;
                });
                if (fault == "cancel")
                {
                    try
                    {
                        service.DownloadAsync(R2DownloadInfo(expected), root, new R2DownloadProgress(cancellation), cancellation.Token).GetAwaiter().GetResult();
                        throw new InvalidOperationException("A cancelled update was accepted.");
                    }
                    catch (OperationCanceledException) { }
                }
                else
                {
                    var code = fault == "hash" ? "UPDATE-HASH" : fault is "encoding" or "unavailable" ? "UPDATE-DOWNLOAD" : "UPDATE-SIZE";
                    var error = R2Expect(code, () => service.DownloadAsync(R2DownloadInfo(expected), root, null, CancellationToken.None).GetAwaiter().GetResult());
                    if (fault == "unavailable") True(error.Message.Contains("HTTP 503"), "Missing download response status.");
                }
                Equal("previous verified file", File.ReadAllText(final));
                False(File.Exists(final + ".partial"), "A rejected download left staged bytes: " + fault);
            }
            finally { Directory.Delete(root, true); }
        }

        foreach (var cancelByCaller in new[] { false, true })
        {
            var root = CreateTemporaryDirectory();
            try
            {
                var final = Path.Combine(root, R2Setup);
                File.WriteAllText(final, "previous verified file");
                // The caller deadline bounds a regression; the service must time out first.
                using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var source = new R2StallingStream(expected, cancelByCaller ? caller.Cancel : null);
                using var service = R2Service(_ =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
                    response.Content.Headers.ContentLength = expected.Length;
                    return response;
                }, downloadTimeout: cancelByCaller ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(250));
                if (cancelByCaller)
                {
                    try
                    {
                        service.DownloadAsync(R2DownloadInfo(expected), root, null, caller.Token).GetAwaiter().GetResult();
                        throw new InvalidOperationException("A caller-cancelled stalled download was accepted.");
                    }
                    catch (OperationCanceledException) { True(caller.IsCancellationRequested, "Caller cancellation was lost."); }
                }
                else
                {
                    R2Expect("UPDATE-DOWNLOAD", () => service.DownloadAsync(R2DownloadInfo(expected), root, null, caller.Token).GetAwaiter().GetResult());
                    False(caller.IsCancellationRequested, "The stalled body relied on caller cancellation instead of its own deadline.");
                }
                True(source.WaitStarted, "The fixture did not stall after streaming response bytes.");
                Equal("previous verified file", File.ReadAllText(final));
                False(File.Exists(final + ".partial"), "A stalled download left partial bytes.");
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void R2DownloadInputContracts()
    {
        var valid = R2DownloadInfo([1, 2, 3]);
        ApplicationUpdateInfo[] invalid =
        [
            valid with { Channel = "stable" },
            valid with { Sequence = 0 },
            valid with { BuildId = "../invalid" },
            valid with { ReleaseTag = "v1.2.64" },
            valid with { DownloadUri = new Uri("https://another.example.test/" + R2Setup) },
            valid with { DownloadUri = new Uri(valid.DownloadUri.AbsoluteUri + "#fragment") },
            valid with { DownloadUri = new Uri(valid.DownloadUri.AbsoluteUri + "?token=value") },
            valid with { Sha256 = "bad" },
            valid with { Size = 0 },
            valid with { Size = (long)int.MaxValue + 1 }
        ];
        foreach (var update in invalid)
        {
            var root = CreateTemporaryDirectory();
            try
            {
                var calls = 0;
                using var service = R2Service(_ => { calls++; throw new InvalidOperationException("Invalid update reached the network."); });
                var destination = Path.Combine(root, "must-not-be-created");
                R2Expect("UPDATE-MANIFEST", () => service.DownloadAsync(update, destination, null, CancellationToken.None).GetAwaiter().GetResult());
                Equal(0, calls); False(Directory.Exists(destination), "Invalid input created a download directory.");
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void R2NotesAndCacheIdentity()
    {
        var identity = R2DownloadInfo([1, 2, 3]);
        Equal("1.2.64-test." + R2NewBuild, identity.CacheIdentity);
        Equal("1.2.64", (identity with { BuildId = "../../../../outside", ReleaseTag = "../../outside" }).CacheIdentity);
        Equal("1.2.64-stable." + R2NewBuild, (identity with { Channel = "../../outside" }).CacheIdentity);
        var fail = false;
        using var service = R2Service(_ => fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : JsonResponse(R2Manifest(R2NewBuild, 20, notes: "Matching notes").ToJsonString()));
        _ = service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult();
        Equal(R2NewBuild, service.LastReleaseNotes!.BuildId);
        fail = true;
        R2Expect("UPDATE-CHECK", () => service.CheckForUpdateAsync(new Version(1, 2, 63), R2Setup, CancellationToken.None).GetAwaiter().GetResult());
        True(service.LastReleaseNotes is null, "Failed checking retained stale notes.");
    }

    private static R2TestReleaseUpdateService R2Service(Func<HttpRequestMessage, HttpResponseMessage> responder,
        string? installedBuildId = R2OldBuild, string? baseUrl = R2Root, TimeSpan? downloadTimeout = null) =>
        new(baseUrl, installedBuildId, new StubHttpMessageHandler(request =>
        {
            var response = responder(request);
            response.RequestMessage ??= request;
            return response;
        }), downloadTimeout);

    private static JsonObject R2Manifest(string buildId, long sequence, string version = "1.2.64", string notes = "Test release notes",
        long size = 42, string? sha256 = null) => new()
    {
        ["schemaVersion"] = 1,
        ["application"] = "RandomAndEverywhereCompanion",
        ["channel"] = "test",
        ["version"] = version,
        ["buildId"] = buildId,
        ["sourceCommit"] = buildId + new string('a', 30),
        ["releaseTag"] = "v" + version + "-test." + buildId,
        ["sequence"] = sequence,
        ["publishedAtUtc"] = "2026-11-10T12:00:00Z",
        ["notes"] = notes,
        ["assets"] = new JsonArray(new JsonObject
        {
            ["name"] = R2Setup, ["path"] = "test/builds/" + buildId + "/" + R2Setup,
            ["size"] = size, ["sha256"] = sha256 ?? new string('a', 64)
        })
    };

    private static JsonObject R2Asset(JsonObject manifest) => manifest["assets"]!.AsArray()[0]!.AsObject();
    private static ApplicationUpdateInfo R2DownloadInfo(byte[] payload) =>
        new(new Version(1, 2, 64), "v1.2.64-test." + R2NewBuild, R2Setup,
            new Uri(R2Root + "test/builds/" + R2NewBuild + "/" + R2Setup), payload.Length,
            Convert.ToHexString(SHA256.HashData(payload)))
        { BuildId = R2NewBuild, Channel = "test", Sequence = 20 };

    private static HttpResponseMessage R2Response(byte[] payload, bool knownLength) => new(HttpStatusCode.OK)
    {
        Content = knownLength ? new ByteArrayContent(payload) : new StreamContent(new R2NonSeekableStream(payload))
    };

    private static ApplicationUpdateException R2Expect(string code, Action action)
    {
        try { action(); }
        catch (ApplicationUpdateException error) { Equal(code, error.Code); return error; }
        throw new InvalidOperationException("Expected test update failure: " + code);
    }

    private sealed class R2DownloadProgress(CancellationTokenSource? cancellation = null) : IProgress<ApplicationUpdateProgress>
    {
        public List<ApplicationUpdateProgress> Values { get; } = [];
        public void Report(ApplicationUpdateProgress value)
        {
            Values.Add(value);
            if (value.BytesReceived > 0) cancellation?.Cancel();
        }
    }

    private sealed class R2NonSeekableStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class R2StallingStream(byte[] bytes, Action? waiting) : MemoryStream(bytes, writable: false)
    {
        public bool WaitStarted { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer[..1], cancellationToken);
            WaitStarted = true;
            waiting?.Invoke();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("A stalled stream completed without cancellation.");
        }
    }
}
