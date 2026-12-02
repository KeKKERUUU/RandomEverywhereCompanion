namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>
/// Remote or cached authoritative package catalog schema.
/// Retains versions, archive SHA-256 identities, and file fingerprints.
/// </summary>
internal sealed record PackageVersionCatalog
{
    public int SchemaVersion { get; init; } = 1;
    public string CatalogVersion { get; init; } = string.Empty;
    public DateTime UpdatedAtUtc { get; init; }
    public string Publisher { get; init; } = string.Empty;
    public List<PackageCatalogRecord> Packages { get; init; } = [];
}

internal sealed record PackageCatalogRecord
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string CurrentVersion { get; init; } = string.Empty;
    public DateTime PublicationDate { get; init; }
    public string OfficialPage { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public List<string> Simulators { get; init; } = [];
    public bool Required { get; init; }
    public int InstallOrder { get; init; }
    public string ArchivePattern { get; init; } = string.Empty;
    public List<string> SharedRoots { get; init; } = [];
    public List<PackageRetainedVersion> RetainedVersions { get; init; } = [];
}

internal sealed record PackageRetainedVersion
{
    public string Version { get; init; } = string.Empty;
    public DateTime ReleaseDate { get; init; }
    public bool IsCurrent { get; init; }
    public string ArchiveSha256 { get; init; } = string.Empty;
    public long ArchiveSize { get; init; }
    public string ArchiveName { get; init; } = string.Empty;
    public string TreeFingerprint { get; init; } = string.Empty;
    public List<ExpectedPackageFile> Files { get; init; } = [];
}

internal enum CatalogVerificationStatus
{
    NotChecked,
    VerifiedRemote,
    VerifiedCache,
    EmbeddedFallback,
    CannotVerify
}
