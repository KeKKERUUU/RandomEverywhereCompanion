using System.Security.Cryptography;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Infrastructure.Paths;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Durable, file-owned merge/replacement. Never recursively deletes a recovery destination.</summary>
internal sealed class InstallTransaction
{
    internal string Community { get; }
    private readonly DurableFileJournal journal;
    private readonly CommunityOperationPaths paths;
    private readonly Func<string, bool, string> resolve;
    private readonly InstallerLog log;
    private readonly SharedPackageProtection? sharedProtection;
    private readonly Action available;
    private readonly Action recoverable;
    private readonly string? dataRoot;
    private readonly HashSet<string> unverifiedSharedFiles = new(StringComparer.OrdinalIgnoreCase);
    // Every shared HEMS file the protection kept as it was: an add-on that ships it must not be judged against the copy it delivered.
    private readonly HashSet<string> preservedSharedFiles = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsPreservedShared(string fullPath) => preservedSharedFiles.Contains(paths.Key(fullPath));
    internal Action<string>? Checkpoint { set => journal.Checkpoint = value; }
    internal bool Terminal => journal.Terminal;
    internal string StagingDirectory => journal.DirectoryPath;
    internal Func<string, Stream> OpenOriginal { get; init; } = File.OpenRead;
    internal Func<string, bool>? AllowedFile { get; init; }
    // APPX is distinct from EFS: never overwrite an original we cannot back up.
    internal IReadOnlyList<string> InspectOriginals(string folder, IEnumerable<string> stagedPackages, CancellationToken cancellationToken = default)
    {
        var destination = Destination(folder);
        var blocked = new List<string>();
        if (!Directory.Exists(destination)) return blocked;
        // Read only files this operation may replace, not unrelated user-owned additions.
        var logicalRoot = Path.Combine(Community, folder);
        var targets = stagedPackages.SelectMany(stage => Files(stage).Select(file => Path.Combine(logicalRoot, Path.GetRelativePath(stage, file))))
            .Concat([Path.Combine(logicalRoot, "layout.json"), Path.Combine(logicalRoot, "manifest.json")])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[64 * 1024];
        foreach (var logicalFile in targets)
        {
            available();
            var file = ResolveFile(logicalFile);
            if (!File.Exists(file)) continue;
            try
            {
                using var input = OpenOriginal(file);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = input.Read(buffer, 0, buffer.Length);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    hash.AppendData(buffer, 0, read);
                }
                _ = hash.GetHashAndReset();
            }
            catch (IOException error) when (error.HResult == unchecked((int)0x80070199))
            {
                blocked.Add(Path.GetRelativePath(Community, logicalFile));
                log.Warning("INST-APPX", "Original not readable during preflight; package left untouched.",
                    new { file, operation = "OriginalPreflight/SHA256", hresult = $"0x{error.HResult:X8}", error.Message });
            }
        }
        return blocked;
    }
    public IReadOnlyList<string> Warnings => unverifiedSharedFiles.Count == 0 ? [] :
        [$"Preserved {unverifiedSharedFiles.Count} unverified shared-object overlaps. Existing files were kept; see INST-PRESERVE-SHARED in the log before assuming these files were updated."];

    public InstallTransaction(string community, string backupRoot, InstallerLog log,
        SharedPackageProtection? sharedProtection = null, Action? available = null, Action? recoverable = null, string? dataRoot = null)
    {
        Community = Path.GetFullPath(community).TrimEnd(Path.DirectorySeparatorChar);
        this.log = log; this.sharedProtection = sharedProtection;
        this.available = available ?? (() => { }); this.recoverable = recoverable ?? (() => { });
        this.dataRoot = dataRoot;
        paths = CommunityOperationPaths.Create(Community, backupRoot);
        resolve = Resolver(Community, dataRoot, paths);
        journal = DurableFileJournal.Create(backupRoot, "Packages", Community, resolve, dataRoot);
    }

    internal static void Recover(string community, string backupRoot, Action available, Action<string>? checkpoint = null, string? dataRoot = null)
    {
        var paths = CommunityOperationPaths.Open(community, backupRoot);
        var journal = DurableFileJournal.Open(backupRoot, "Packages", community, Resolver(community, dataRoot, paths), dataRoot);
        journal.Checkpoint = checkpoint; journal.Restore(available);
    }

    private static Func<string, bool, string> Resolver(string community, string? dataRoot, CommunityOperationPaths paths) => (key, directory) =>
    {
        if (key == "@state" || key.StartsWith("@state/", StringComparison.Ordinal))
        {
            if (dataRoot is null) throw new IOException("Recovery data root is missing.");
            var relative = key.Length == 6 ? "" : key[7..];
            var identity = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(community).ToUpperInvariant())));
            if (!(directory && relative is "" or "PackageIntegrity") &&
                !(relative == "PackageIntegrity/" + identity + ".json" || relative == "PackageIntegrity/" + identity + ".receipts.json"))
                throw new IOException("Unapproved package state recovery target.");
            return DurableFileJournal.Scoped(dataRoot, Path.Combine(dataRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        }
        if (string.IsNullOrWhiteSpace(key) || key.Contains('\\') || key.StartsWith('/') ||
            key.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            !directory && !key.Contains('/')) throw new IOException("Invalid package recovery target.");
        return paths.Resolve(key, directory);
    };

    private string Key(string path)
    {
        var key = paths.Key(path);
        if (AllowedFile is not null && !AllowedFile(key)) throw new IOException("File is outside the mission-only transaction scope: " + key);
        _ = resolve(key, false); return key;
    }
    internal void CaptureFile(string path) { var key = Key(path); journal.Capture(key, "Files/" + key); }
    internal string ResolveFile(string path) => resolve(Key(path), false);
    internal void PinPackages(IEnumerable<string> folders)
    {
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase)) _ = Destination(folder);
    }
    internal void WriteFile(string path, string source)
    { available(); var key = Key(path); journal.Capture(key, "Files/" + key); journal.WriteFile(key, source, available); }
    internal void WriteBytes(string path, byte[] bytes)
    { available(); var key = Key(path); journal.Capture(key, "Files/" + key); journal.WriteBytes(key, bytes, available); }
    internal void WriteDataBytes(string path, byte[] bytes)
    {
        if (dataRoot is null) throw new IOException("No transaction data root.");
        var key = "@state/" + Path.GetRelativePath(dataRoot, path).Replace('\\', '/');
        _ = resolve(key, false);
        journal.WriteBytes(key, bytes, available);
    }

    /// <summary>
    /// RULE (user, 2026-11-08): every 68ponyGT pack carries the root 68ponygt-actionpack-std-objects, but ONLY the HEMS Objects pack (H145_HEMS_OBJECTS) has the up to date files.
    /// The copy inside any other pack (vehicles IT, DE, US, NL, UK, FR, characters, ...) must NEVER write, replace or add a file of that root: <paramref name="sharedOwner"/> is false for them, and false is the DEFAULT: a caller that forgets the argument can never write the shared root.
    /// </summary>
    public void MergePackage(string stagedPackage, string folderName, bool sharedOwner = false)
    {
        var destination = Destination(folderName);
        var isShared = folderName.Equals(SharedPackageProtection.PackageName, StringComparison.OrdinalIgnoreCase);
        var protection = isShared ? sharedProtection ?? SharedPackageProtection.Default : null;
        foreach (var file in Files(stagedPackage))
        {
            available(); var relative = Path.GetRelativePath(stagedPackage, file);
            var logicalFile = Path.Combine(Community, folderName, relative);
            var key = Key(logicalFile);
            var target = Path.Combine(destination, relative);
            if (isShared && !sharedOwner)
            {
                // Not the HEMS Objects pack: its copy of the shared objects is never installed.
                preservedSharedFiles.Add(key);
                continue;
            }
            if (File.Exists(target) && Identical(file, target)) continue;
            if (protection is not null && !protection.ShouldCopy(relative, file, target, out var reason))
            {
                preservedSharedFiles.Add(key);
                if (reason == "preserve-canonical-installed-content") log.Info("INST-PRESERVE-SHARED", "Canonical shared package file preserved.", new { target, reason });
                else { unverifiedSharedFiles.Add(target); log.Warning("INST-PRESERVE-SHARED", "Shared package file preserved; no verified upgrade.", new { target, reason }); }
                continue;
            }
            WriteFile(logicalFile, file);
        }
        log.Info("INST-MERGE", "Package merged with durable recovery.", new { stagedPackage, destination });
    }

    public void ReplacePackage(string stagedPackage, string folderName)
    {
        if (folderName.Equals(SharedPackageProtection.PackageName, StringComparison.OrdinalIgnoreCase))
            throw new InstallerException("PKG-009", "Shared HEMS objects require a protected merge, not directory replacement.");
        var destination = Destination(folderName);
        if (!Directory.Exists(destination)) throw new InstallerException("ANDREW-003", "The package to replace is not installed: " + destination);
        var incoming = Files(stagedPackage).ToArray();
        var originals = Files(destination).Select(file => Path.GetRelativePath(destination, file)).ToArray();
        var logicalRoot = Path.Combine(Community, folderName);
        // Every old file is recorded before the first deletion. Recovery restores only these
        // originals; unexpected user files created meanwhile are never recursively removed.
        foreach (var relative in originals)
        {
            available();
            var key = Key(Path.Combine(logicalRoot, relative));
            journal.Capture(key, "Packages/" + key);
        }
        var names = incoming.Select(file => Path.GetRelativePath(stagedPackage, file)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in originals)
            if (!names.Contains(relative)) journal.DeleteFile(Key(Path.Combine(logicalRoot, relative)), available);
        foreach (var file in incoming) WriteFile(Path.Combine(logicalRoot, Path.GetRelativePath(stagedPackage, file)), file);
        log.Info("INST-REPLACE", "Package replaced with durable per-file originals.", new { destination });
    }

    public void Commit()
    {
        if (dataRoot is not null)
        {
            var touched = journal.FileKeys.Where(key => !key.StartsWith("@state/", StringComparison.Ordinal))
                .Select(key => (key, resolve(key, false))).ToArray();
            PackageIntegrityOverrides.Reconcile(dataRoot, Community, touched, WriteDataBytes);
        }
        journal.Commit(available); log.Success("INST-COMMIT", "Installation transaction committed.");
    }
    public void Rollback() { journal.Restore(recoverable); log.Success("INST-ROLLBACK", "Installation transaction rolled back."); }
    private string Destination(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || folder is "." or "..")
            throw new InstallerException("PKG-006", "Invalid package folder name: " + folder);
        return resolve(folder, true);
    }
    private static IEnumerable<string> Files(string root)
    {
        if (!Directory.Exists(root)) throw new IOException("Package directory is missing: " + root);
        var queue = new Queue<string>(); queue.Enqueue(root);
        while (queue.TryDequeue(out var directory))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new InstallerException("PATH-007", "Linked package directory: " + directory);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InstallerException("PATH-007", "Linked package entry: " + entry.FullName);
                if (entry is DirectoryInfo) queue.Enqueue(entry.FullName); else yield return entry.FullName;
            }
        }
    }
    private static bool Identical(string left, string right)
    {
        using var first = File.OpenRead(left); using var second = File.OpenRead(right);
        return first.Length == second.Length && SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }
}
