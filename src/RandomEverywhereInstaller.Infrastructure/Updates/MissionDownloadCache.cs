namespace RandomEverywhereInstaller.Infrastructure.Updates;

using RandomEverywhereInstaller.Storage;

/// <summary>One owned download under explicit app storage, independent of the simulator's drive.</summary>
public sealed class MissionDownloadCache : IDisposable
{
    public string FilePath { get; }
    public string PackageArchivePath => Path.Combine(_directory, "HPG-H145-Andrew-Mission-Pack.zip");
    private bool _ownsPackageArchive;
    public void RegisterPackageArchive()
    {
        CompanionStoragePaths.RejectLinks(PackageArchivePath);
        if (!File.Exists(PackageArchivePath)) throw new IOException("The generated Basepack archive is missing.");
        _ownsPackageArchive = true;
    }
    private readonly string _directory;
    private MissionDownloadCache(string directory) { _directory = directory; FilePath = Path.Combine(directory, "everywhere_all.json"); }

    public static MissionDownloadCache Create(string community, long bytes, string? dataRoot = null)
    {
        if (bytes <= 0 || bytes > MissionUpdateService.MaximumMissionBytes) throw new IOException("Invalid mission download size.");
        var selected = new DirectoryInfo(Path.GetFullPath(community));
        if (!selected.Exists || selected.Parent is null) throw new IOException("Select an existing Community directory.");
        var storage = CompanionStoragePaths.ValidateRoot(dataRoot ?? CompanionStoragePaths.DefaultDataRoot, community);
        var root = CompanionStoragePaths.ManagedPath(storage, "MissionDownloads");
        if (new DriveInfo(Path.GetPathRoot(storage)!).AvailableFreeSpace < bytes + 16L * 1024 * 1024)
            throw new IOException("Insufficient free space before the mission download.");
        var directory = CompanionStoragePaths.ManagedPath(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        CompanionStoragePaths.RejectLinks(directory);
        return new MissionDownloadCache(directory);
    }

    public void Dispose()
    {
        // Never recurse: unexpected files remain untouched, including during recovery.
        try
        {
            CompanionStoragePaths.RejectLinks(FilePath);
            File.Delete(FilePath);
            if (_ownsPackageArchive)
            {
                CompanionStoragePaths.RejectLinks(PackageArchivePath);
                File.Delete(PackageArchivePath);
            }
            Directory.Delete(_directory, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Core.Updates.ApplicationUpdateException)
        { System.Diagnostics.Trace.TraceWarning("Mission cache retained for recovery: {0}", error.Message); }
    }
}
