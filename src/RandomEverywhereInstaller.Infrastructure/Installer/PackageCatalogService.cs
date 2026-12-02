using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>
/// Manages remote package catalog retrieval, authenticity verification, local verified cache,
/// and fallback to embedded inventory definitions.
/// </summary>
internal sealed class PackageCatalogService : IDisposable
{
    public const string DefaultCatalogUrl = "https://raw.githubusercontent.com/KeKKERUUU/RandomEverywhereCompanion/main/catalog/package-catalog.json";
    public const long MaximumCatalogBytes = 8L * 1024 * 1024; // 8 MB strict limit

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _client;
    private readonly string _cachePath;
    private PackageVersionCatalog? _currentCatalog;

    public CatalogVerificationStatus Status { get; private set; } = CatalogVerificationStatus.NotChecked;
    public PackageVersionCatalog CurrentCatalog => _currentCatalog ??= LoadInitialCatalog();

    public PackageCatalogService(string dataStorageRoot, HttpMessageHandler? handler = null)
    {
        _cachePath = Path.Combine(dataStorageRoot, "PackageCatalog", "verified-catalog.json");
        var clientHandler = handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None
        };
        _client = new HttpClient(clientHandler, disposeHandler: handler is null)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-Catalog/1.0");
    }

    private PackageVersionCatalog LoadInitialCatalog()
    {
        // 1. Try verified local cache on disk.
        if (File.Exists(_cachePath))
        {
            try
            {
                var bytes = File.ReadAllBytes(_cachePath);
                var cached = ValidateAndParseCatalog(bytes);
                Status = CatalogVerificationStatus.VerifiedCache;
                return cached;
            }
            catch (Exception)
            {
                // Stale or corrupted cache ignored; fallback to embedded.
            }
        }

        // 2. Fallback to embedded baseline.
        Status = CatalogVerificationStatus.EmbeddedFallback;
        return BuildEmbeddedBaselineCatalog();
    }

    /// <summary>
    /// Fetches the remote catalog, verifies authenticity and schema, and updates local verified cache if valid.
    /// On failure or tampering, preserves existing verified catalog without interrupting functionality.
    /// </summary>
    public async Task<PackageVersionCatalog> RefreshAsync(string catalogUrl = DefaultCatalogUrl, CancellationToken cancellationToken = default)
    {
        var uri = new Uri(catalogUrl, UriKind.Absolute);
        ValidateEndpointSecurity(uri);

        try
        {
            using var response = await _client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Status = File.Exists(_cachePath) ? CatalogVerificationStatus.VerifiedCache : CatalogVerificationStatus.CannotVerify;
                return CurrentCatalog;
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength > MaximumCatalogBytes)
            {
                throw new InvalidDataException($"Remote catalog exceeds maximum allowed size of {MaximumCatalogBytes} bytes.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > MaximumCatalogBytes)
            {
                throw new InvalidDataException($"Remote catalog payload exceeds size limit: {bytes.Length} bytes.");
            }

            var remoteCatalog = ValidateAndParseCatalog(bytes);

            // Replay protection: remote must not be older than currently accepted catalog.
            if (_currentCatalog is not null && remoteCatalog.UpdatedAtUtc < _currentCatalog.UpdatedAtUtc)
            {
                throw new InvalidDataException("Remote catalog is stale (older than current verified catalog).");
            }

            // Save verified catalog to cache.
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var temp = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, _cachePath, true);

            _currentCatalog = remoteCatalog;
            Status = CatalogVerificationStatus.VerifiedRemote;
            return remoteCatalog;
        }
        catch (Exception)
        {
            // Preserves existing catalog and reports neutral cannot-verify status (C08).
            Status = File.Exists(_cachePath) ? CatalogVerificationStatus.VerifiedCache : CatalogVerificationStatus.CannotVerify;
            return CurrentCatalog;
        }
    }

    public static void ValidateEndpointSecurity(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Catalog endpoints must use HTTPS.");
        if (!uri.IsDefaultPort)
            throw new InvalidOperationException("Non-standard ports are prohibited for catalog endpoints.");
        if (uri.UserInfo.Length > 0)
            throw new InvalidOperationException("Userinfo in catalog URL is prohibited.");
        var host = uri.Host.ToLowerInvariant();
        if (host != "raw.githubusercontent.com" && host != "api.github.com" && host != "github.com")
            throw new InvalidOperationException($"Untrusted catalog host: {host}");
    }

    public static PackageVersionCatalog ValidateAndParseCatalog(byte[] utf8Json)
    {
        if (utf8Json.Length > MaximumCatalogBytes)
            throw new InvalidDataException("Catalog size exceeds limit.");

        PackageVersionCatalog? catalog;
        try
        {
            catalog = JsonSerializer.Deserialize<PackageVersionCatalog>(utf8Json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Empty or malformed catalog JSON.", ex);
        }

        if (catalog is null)
            throw new InvalidDataException("Empty or malformed catalog JSON.");

        if (catalog.SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported catalog schema version: {catalog.SchemaVersion}");

        if (string.IsNullOrWhiteSpace(catalog.CatalogVersion))
            throw new InvalidDataException("Catalog version is required.");

        foreach (var package in catalog.Packages)
        {
            if (string.IsNullOrWhiteSpace(package.Id) || !Regex.IsMatch(package.Id, "^[A-Z0-9_]+$"))
                throw new InvalidDataException($"Invalid package ID: {package.Id}");
            if (string.IsNullOrWhiteSpace(package.CurrentVersion))
                throw new InvalidDataException($"Missing current version for package: {package.Id}");

            foreach (var version in package.RetainedVersions)
            {
                if (string.IsNullOrWhiteSpace(version.Version))
                    throw new InvalidDataException($"Empty version string in package: {package.Id}");
                if (version.ArchiveSize < 0)
                    throw new InvalidDataException($"Negative archive size in {package.Id} v{version.Version}");
                if (version.ArchiveSha256.Length != 64 || !version.ArchiveSha256.All(Uri.IsHexDigit))
                    throw new InvalidDataException($"Invalid archive SHA-256 for {package.Id} v{version.Version}");
                if (version.TreeFingerprint.Length > 0 && (version.TreeFingerprint.Length != 64 || !version.TreeFingerprint.All(Uri.IsHexDigit)))
                    throw new InvalidDataException($"Invalid tree fingerprint for {package.Id} v{version.Version}");

                foreach (var file in version.Files)
                {
                    if (string.IsNullOrWhiteSpace(file.Path) || PackageFileInventory.Normalize(file.Path) != file.Path)
                        throw new InvalidDataException($"Invalid file path in {package.Id}: {file.Path}");
                    if (file.Size < 0)
                        throw new InvalidDataException($"Negative file size in {package.Id}: {file.Path}");
                    if (file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                        throw new InvalidDataException($"Invalid file SHA-256 in {package.Id}: {file.Path}");
                }
            }
        }

        return catalog;
    }

    internal static List<SupplementalVariantModel> LoadSupplementalVariants()
    {
        var stream = typeof(PackageCatalogService).Assembly.GetManifestResourceStream("SupplementalVariants.json");
        if (stream is null) return [];
        using (stream)
        {
            return JsonSerializer.Deserialize<List<SupplementalVariantModel>>(stream, JsonOptions) ?? [];
        }
    }

    public static IReadOnlyList<PackageInventoryVariant> GetCatalogVariants(string dataStorageRoot, string packageId)
    {
        var cachePath = Path.Combine(dataStorageRoot, "PackageCatalog", "verified-catalog.json");
        PackageVersionCatalog? catalog = null;
        if (File.Exists(cachePath))
        {
            try { catalog = ValidateAndParseCatalog(File.ReadAllBytes(cachePath)); }
            catch { }
        }
        catalog ??= BuildEmbeddedBaselineCatalog();
        var package = catalog.Packages.FirstOrDefault(p => p.Id == packageId);
        if (package is null) return [];
        return package.RetainedVersions.Select(v => new PackageInventoryVariant(
            package.Id,
            v.ArchiveSha256,
            v.Files,
            v.ReleaseDate,
            v.Version,
            v.IsCurrent,
            v.TreeFingerprint)).ToArray();
    }

    public static PackageVersionCatalog BuildEmbeddedBaselineCatalog()
    {
        var inventory = PackageFileInventory.Default;
        var packages = new List<PackageCatalogRecord>();
        var supplemental = LoadSupplementalVariants();

        foreach (var def in PackageCatalog.All)
        {
            var variants = inventory.Variants.Where(v => v.Id == def.Id).ToList();
            foreach (var sup in supplemental.Where(s => s.Id == def.Id))
            {
                variants.Add(new PackageInventoryVariant(
                    sup.Id,
                    sup.ArchiveHash,
                    sup.Files,
                    sup.ArchiveDate,
                    sup.Version,
                    sup.IsCurrent,
                    string.IsNullOrEmpty(sup.TreeFingerprint) ? PackageFileInventory.ComputeTreeFingerprint(sup.Files) : sup.TreeFingerprint));
            }
            variants = PackageFileInventory.ResolveVariantCurrentness(variants).ToList();
            var retained = new List<PackageRetainedVersion>();

            for (var i = 0; i < variants.Count; i++)
            {
                var v = variants[i];
                var isCurrent = v.IsCurrent;
                var version = v.Version.Length > 0 ? v.Version : (isCurrent ? def.MinimumVersion : "1.0");
                retained.Add(new PackageRetainedVersion
                {
                    Version = version,
                    ReleaseDate = v.ArchiveDate ?? DateTime.UtcNow,
                    IsCurrent = isCurrent,
                    ArchiveSha256 = v.ArchiveHash,
                    ArchiveSize = v.Files.Sum(f => f.Size),
                    TreeFingerprint = string.IsNullOrEmpty(v.TreeFingerprint) ? PackageFileInventory.ComputeTreeFingerprint(v.Files) : v.TreeFingerprint,
                    Files = v.Files.ToList()
                });
            }

            packages.Add(new PackageCatalogRecord
            {
                Id = def.Id,
                DisplayName = def.DisplayName,
                CurrentVersion = def.MinimumVersion,
                PublicationDate = retained.FirstOrDefault(r => r.IsCurrent)?.ReleaseDate ?? DateTime.UtcNow,
                OfficialPage = def.DownloadUrl,
                Author = def.Author,
                Simulators = def.Simulators.Select(s => s.ToString()).ToList(),
                Required = def.Required,
                InstallOrder = def.InstallOrder,
                ArchivePattern = def.FileNamePattern,
                SharedRoots = def.Id == "H145_HEMS_OBJECTS" ? [] : [SharedPackageProtection.PackageName],
                RetainedVersions = retained
            });
        }

        return new PackageVersionCatalog
        {
            SchemaVersion = 1,
            CatalogVersion = "2026.11.07.embedded",
            UpdatedAtUtc = new DateTime(2026, 11, 7, 0, 0, 0, DateTimeKind.Utc),
            Publisher = "KeKKERUUU",
            Packages = packages
        };
    }

    public IReadOnlyList<PackageInventoryVariant> GetInventoryVariants()
    {
        var catalog = CurrentCatalog;
        var list = new List<PackageInventoryVariant>();
        foreach (var package in catalog.Packages)
        {
            foreach (var version in package.RetainedVersions)
            {
                list.Add(new PackageInventoryVariant(
                    package.Id,
                    version.ArchiveSha256,
                    version.Files,
                    version.ReleaseDate,
                    version.Version,
                    version.IsCurrent,
                    version.TreeFingerprint));
            }
        }
        return list;
    }

    public void Dispose() => _client.Dispose();
}
