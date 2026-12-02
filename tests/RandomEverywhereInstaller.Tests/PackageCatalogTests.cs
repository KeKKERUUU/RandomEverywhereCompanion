using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected exception of type {typeof(T).Name} was not thrown.");
    }

    private static void PackageCatalogSchemaAndParserTests()
    {
        // C02: Define a remotely maintainable versioned catalog
        var baseline = PackageCatalogService.BuildEmbeddedBaselineCatalog();
        True(baseline.SchemaVersion == 1, "Catalog schema version must be 1.");
        True(baseline.Packages.Count > 0, "Embedded catalog must have packages.");
        var it = baseline.Packages.FirstOrDefault(p => p.Id == "IT_VEHICLES");
        True(it is not null, "IT_VEHICLES must exist in catalog.");
        True(it!.CurrentVersion == "1.1", "IT_VEHICLES current version must be 1.1.");
        True(it.RetainedVersions.Count > 0, "Retained versions must be present.");

        // Roundtrip JSON serialization and validation
        var json = JsonSerializer.SerializeToUtf8Bytes(baseline);
        var parsed = PackageCatalogService.ValidateAndParseCatalog(json);
        Equal(baseline.Packages.Count, parsed.Packages.Count);
        Equal("1.1", parsed.Packages.First(p => p.Id == "IT_VEHICLES").CurrentVersion);
    }

    private static void PackageCatalogRejectsSizeExceededAndMalformed()
    {
        // C02 & C03: Size limit and malformed checks
        Throws<InvalidDataException>(() => PackageCatalogService.ValidateAndParseCatalog([]));
        Throws<InvalidDataException>(() => PackageCatalogService.ValidateAndParseCatalog(Encoding.UTF8.GetBytes("not json")));
        Throws<InvalidDataException>(() => PackageCatalogService.ValidateAndParseCatalog(Encoding.UTF8.GetBytes("{\"schemaVersion\": 99}")));

        // Invalid SHA256 length / non-hex
        var invalidShaJson = Encoding.UTF8.GetBytes(
            "{\"schemaVersion\": 1, \"catalogVersion\": \"1.0\", \"packages\": [{\"id\": \"TEST\", \"currentVersion\": \"1.0\", \"retainedVersions\": [{\"version\": \"1.0\", \"archiveSha256\": \"short\", \"archiveSize\": 10}]}]}");
        Throws<InvalidDataException>(() => PackageCatalogService.ValidateAndParseCatalog(invalidShaJson));
    }

    private static void PackageCatalogAuthenticityAndSecurityBoundary()
    {
        // C03: Transport boundary
        Throws<InvalidOperationException>(() => PackageCatalogService.ValidateEndpointSecurity(new Uri("http://raw.githubusercontent.com/catalog.json")));
        Throws<InvalidOperationException>(() => PackageCatalogService.ValidateEndpointSecurity(new Uri("https://evil.com/catalog.json")));
        Throws<InvalidOperationException>(() => PackageCatalogService.ValidateEndpointSecurity(new Uri("https://user:pass@raw.githubusercontent.com/catalog.json")));
        Throws<InvalidOperationException>(() => PackageCatalogService.ValidateEndpointSecurity(new Uri("https://raw.githubusercontent.com:8080/catalog.json")));

        // Valid endpoint passes
        PackageCatalogService.ValidateEndpointSecurity(new Uri("https://raw.githubusercontent.com/KeKKERUUU/RandomEverywhereCompanion/main/catalog/package-catalog.json"));
    }

    private static async Task PackageCatalogOfflineAndPreservationTestsAsync()
    {
        // C08: Remote failure or offline preserves verified catalog
        var root = Path.Combine(Path.GetTempPath(), "test-cat-serv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var handler = new MockCatalogHttpHandler(HttpStatusCode.ServiceUnavailable, []);
            using var service = new PackageCatalogService(root, handler);

            // Initial load gives embedded baseline
            var initial = service.CurrentCatalog;
            Equal(CatalogVerificationStatus.EmbeddedFallback, service.Status);
            True(initial.Packages.Count > 0, "Must have fallback packages.");

            // Refresh failing with 503 preserves catalog and reports CannotVerify/VerifiedCache
            var refreshed = await service.RefreshAsync(cancellationToken: CancellationToken.None);
            Equal(initial.Packages.Count, refreshed.Packages.Count);
            True(service.Status is CatalogVerificationStatus.CannotVerify or CatalogVerificationStatus.EmbeddedFallback,
                "Status must be safe non-blocking fallback.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task PackageCatalogStaleRejectionAndSuccessfulUpdateAsync()
    {
        // C03 & C08: Replay rejection and successful update
        var root = Path.Combine(Path.GetTempPath(), "test-cat-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var baseline = PackageCatalogService.BuildEmbeddedBaselineCatalog();
            var newerCatalog = baseline with
            {
                CatalogVersion = "2026.11.08",
                UpdatedAtUtc = DateTime.UtcNow.AddDays(1)
            };
            var newerBytes = JsonSerializer.SerializeToUtf8Bytes(newerCatalog);

            var handler = new MockCatalogHttpHandler(HttpStatusCode.OK, newerBytes);
            using var service = new PackageCatalogService(root, handler);

            var updated = await service.RefreshAsync(cancellationToken: CancellationToken.None);
            Equal(CatalogVerificationStatus.VerifiedRemote, service.Status);
            Equal("2026.11.08", updated.CatalogVersion);

            // Stale replay test: older timestamp is rejected
            var staleCatalog = baseline with
            {
                CatalogVersion = "2025.01.01",
                UpdatedAtUtc = DateTime.UtcNow.AddDays(-100)
            };
            handler.Payload = JsonSerializer.SerializeToUtf8Bytes(staleCatalog);
            var preserved = await service.RefreshAsync(cancellationToken: CancellationToken.None);
            // Must preserve the newer 2026.11.08 catalog
            Equal("2026.11.08", preserved.CatalogVersion);
            Equal(CatalogVerificationStatus.VerifiedCache, service.Status);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void PackageCatalogVariantResolutionAndInspectionTests()
    {
        // C04 & C06: 30WEST_SMOKE alt variant is current; IT_VEHICLES v1.1 is current in catalog
        var baseline = PackageCatalogService.BuildEmbeddedBaselineCatalog();
        var smoke = baseline.Packages.First(p => p.Id == "30WEST_SMOKE");
        var currentSmoke = smoke.RetainedVersions.First(v => v.IsCurrent);
        Equal("81dc758d7f0cf01cd06999b6fda47fc0669f0386d257a9c51252bda30d4d6854", currentSmoke.ArchiveSha256);
        Equal("1.4", currentSmoke.Version);

        var it = baseline.Packages.First(p => p.Id == "IT_VEHICLES");
        var currentIt = it.RetainedVersions.First(v => v.IsCurrent);
        Equal("88f131288bd1eb7f4ebd5ef2d821799b59d12407d9a9ffa2f3425b3ecd10ea6e", currentIt.ArchiveSha256);
        Equal("1.1", currentIt.Version);
        Equal(270, currentIt.Files.Count); // 156 of the IT package + 114 of the shared std-objects root that the v1.1 archive carries
        True(currentIt.Files.All(f => !string.IsNullOrEmpty(f.ArchivePath)), "All IT files must retain ArchivePath.");

        var temp = Path.Combine(Path.GetTempPath(), "test-cat-inspect-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(temp, "Data");
        Directory.CreateDirectory(data);
        try
        {
            var itVariants = PackageCatalogService.GetCatalogVariants(data, "IT_VEHICLES");
            True(itVariants.Any(v => v.IsCurrent && v.Version == "1.1"), "Catalog variants must provide IT v1.1.");
            Equal(270, itVariants.First(v => v.IsCurrent).Files.Count);

            if (Directory.Exists(@"D:\MSFS2024\Packages\Community\68ponygt-actionpack-vehicles-it-lp") &&
                Directory.Exists(@"D:\MSFS2024\Packages\Community\30west-smoke"))
            {
                var engine = new InstallerEngine();
                var results = engine.InspectCommunityPackages(@"D:\MSFS2024\Packages\Community", RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024);

                var smokeResult = results.Single(r => r.Definition.Id == "30WEST_SMOKE");
                Equal(RandomEverywhereInstaller.Core.Installer.PackageState.Installed, smokeResult.State);
                False(smokeResult.IsOutdated, "MSFS2024 smoke must not be outdated.");
                False(smokeResult.HasVerificationWarning, "MSFS2024 smoke must not have verification warning.");

                var itResult = results.Single(r => r.Definition.Id == "IT_VEHICLES");
                Equal(RandomEverywhereInstaller.Core.Installer.PackageState.Installed, itResult.State);
                False(itResult.IsOutdated, "IT vehicles must not be outdated.");
                False(itResult.HasVerificationWarning, "IT vehicles must not have verification warning.");
            }
        }
        finally { Directory.Delete(temp, true); }
    }

    private sealed class MockCatalogHttpHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; }
        public byte[] Payload { get; set; }

        public MockCatalogHttpHandler(HttpStatusCode code, byte[] payload)
        {
            StatusCode = code;
            Payload = payload;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(StatusCode)
            {
                Content = new ByteArrayContent(Payload)
            };
            return Task.FromResult(response);
        }
    }
}
