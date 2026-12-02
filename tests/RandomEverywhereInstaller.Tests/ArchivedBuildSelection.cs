using System.Net;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Opt-in acceptance for the archived 315 → 317 installation. Ordinary test suites stay offline.
    private static async Task DownloadArchivedSelection(string origin, string catalogPath, string cache)
    {
        const string asset = "RandomEverywhereCompanionSetup.exe";
        const string chosenId = "4e52a84b1d";
        var root = new Uri(origin.TrimEnd('/') + "/");
        var handler = new ArchivedCatalogHandler(new Uri(root, "test/catalog.json"),
            new Uri(root, $"test/builds/{chosenId}/{asset}"), File.ReadAllBytes(catalogPath));
        using var service = new R2TestReleaseUpdateService(origin, "22d7776ebc", handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var running = new Version(1, 2, 64);
        var latest = await service.CheckForUpdateAsync(running, asset, token);
        var rows = await service.ListCatalogAsync(asset, token);
        var chosen = rows.Single(row => row.BuildNumber == 317);
        if (latest?.BuildNumber != 318 || !rows.Contains(latest) || chosen.BuildId != chosenId)
            throw new InvalidDataException("The archived catalog must offer both the chosen build 317 and latest build 318.");
        await service.VerifySelectionAsync(chosen, running, true, token);
        var path = await service.DownloadAsync(chosen, cache, null, token);
        if (handler.SetupRequests != 1 || path != Path.Combine(cache, asset))
            throw new InvalidDataException("Expected just the specifically selected setup in the handoff directory.");
        Console.WriteLine($"Catalog offered 318. Downloaded and verified selected build 317/{chosen.BuildId}, {chosen.Size} bytes, SHA-256 {chosen.Sha256}.");
    }

    // Only the catalog is local. The update service rechecks remote manifests and verifies the real setup.
    private sealed class ArchivedCatalogHandler(Uri catalog, Uri allowedSetup, byte[] contents)
        : DelegatingHandler(new GuardedHttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        internal int SetupRequests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri == catalog)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(contents) });
            if (request.RequestUri!.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (request.RequestUri != allowedSetup) throw new InvalidDataException("Attempted to download an unselected executable.");
                SetupRequests++;
            }
            return base.SendAsync(request, token);
        }
    }
}
