using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public static partial class MapTilePatchService
{
    private static string RecoveryRoot(string backupRoot) => CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(backupRoot), "Recovery");
    public static bool HasPendingRecovery(string backupRoot)
    {
        var root = RecoveryRoot(backupRoot);
        return Directory.Exists(root) && Directory.EnumerateDirectories(root)
            .Any(folder => !Guid.TryParseExact(Path.GetFileName(folder), "N", out _) || DurableFileJournal.IsPending(folder));
    }
    private static void Available(Func<bool> running, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (running()) throw new InstallerException("SIM-004", "Microsoft Flight Simulator is running. Map recovery is deferred until it closes.");
        token.ThrowIfCancellationRequested();
    }
    private static Func<string, bool, string> Resolver(string community, Paths.CommunityOperationPaths? paths = null) => (key, directory) =>
    {
        var parts = key.Split('/');
        if (!PackageNames.Contains(parts[0], StringComparer.OrdinalIgnoreCase) ||
            !directory && !(parts.Length == 2 && parts[1] is "layout.json" or "manifest.json" ||
                parts.Length >= 3 && parts[1] == "html_ui" && FileNames.Contains(parts[^1], StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Unapproved map recovery target: " + key);
        return paths is null ? DurableFileJournal.Scoped(community, Path.Combine(community, key.Replace('/', Path.DirectorySeparatorChar))) : paths.Resolve(key, directory);
    };
    private static FileStream Acquire(string community, string backupRoot)
    {
        backupRoot = CompanionStoragePaths.ValidateRoot(backupRoot);
        var relative = Path.GetRelativePath(Paths.CommunityPackagePaths.Community(community).PhysicalPath, backupRoot);
        if (relative == "." || !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            throw new IOException("Map backups must be outside Community.");
        Directory.CreateDirectory(backupRoot);
        return new FileStream(CompanionStoragePaths.ManagedPath(backupRoot, "map-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static int RecoverPending(string community, string backupRoot, Func<bool>? simulatorRunning = null)
    {
        _ = Paths.CommunityPackagePaths.Community(community);
        community = Path.TrimEndingDirectorySeparator(Path.GetFullPath(community));
        using var lease = Acquire(community, backupRoot);
        return RecoverCore(community, backupRoot, simulatorRunning ?? SimulatorRunning);
    }
    private static int RecoverCore(string community, string backupRoot, Func<bool> running)
    {
        var root = RecoveryRoot(backupRoot); var count = 0;
        if (!Directory.Exists(root)) return 0;
        foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) throw new IOException("Unrecognized map recovery evidence: " + folder);
            if (!DurableFileJournal.IsPending(folder)) continue;
            Available(running, CancellationToken.None);
            var paths = Paths.CommunityOperationPaths.Open(community, folder, legacyPhysical: true);
            var journal = DurableFileJournal.Open(folder, "Maps", paths.JournalOwner, Resolver(community, paths), backupRoot);
            journal.Restore(() => Available(running, CancellationToken.None)); count++;
        }
        return count;
    }
    public static MapTileResult Apply(string community, string backupRoot, CancellationToken cancellationToken = default)
        => ApplyCore(community, backupRoot, SimulatorRunning, null, cancellationToken);

    internal static MapTileResult ApplyCore(string community, string backupRoot, Func<bool> running,
        Action<string>? checkpoint, CancellationToken token)
    {
        _ = Paths.CommunityPackagePaths.Community(community);
        community = Path.TrimEndingDirectorySeparator(Path.GetFullPath(community));
        backupRoot = CompanionStoragePaths.ValidateRoot(backupRoot);
        Available(running, token);
        using var lease = Acquire(community, backupRoot);
        RecoverCore(community, backupRoot, running);
        var files = Find(community);
        if (files.Count == 0) return new(0, 0, null);
        var planned = new List<(string Key, byte[] Before, byte[] After)>(); long bytes = 0;
        foreach (var file in files)
        {
            Available(running, token);
            var before = ReadMap(file.FullPath); bytes += before.Length;
            if (bytes > MaximumPlanBytes) throw new IOException("Map repair exceeds its planning budget.");
            var after = new UTF8Encoding(HasBom(before)).GetPreamble().Concat(Encoding.UTF8.GetBytes(Patch(Decode(before)))).ToArray();
            planned.Add((file.Package + "/" + file.RelativePath.Replace('\\', '/'), before, after));
        }
        var packages = files.Select(file => file.Package).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var operation = Path.Combine(RecoveryRoot(backupRoot), Guid.NewGuid().ToString("N"));
        var paths = Paths.CommunityOperationPaths.Create(community, operation);
        var resolve = Resolver(community, paths);
        var journal = DurableFileJournal.Create(operation, "Maps", community, resolve, backupRoot);
        journal.Checkpoint = checkpoint;
        string? backup = null;
        try
        {
            foreach (var file in files)
                PackagePathException.RequireSameTarget(Path.Combine(community, file.Package, file.RelativePath), file.FullPath,
                    resolve(file.Package + "/" + file.RelativePath.Replace('\\', '/'), false));
            foreach (var file in planned)
            {
                journal.Capture(file.Key);
                if (!ReadMap(resolve(file.Key, false)).AsSpan().SequenceEqual(file.Before)) throw new IOException("Map changed after review: " + file.Key);
            }
            foreach (var package in packages)
                foreach (var name in new[] { "layout.json", "manifest.json" }) journal.Capture(package + "/" + name);
            backup = CreateMapBackup(backupRoot, journal);
            foreach (var file in planned) journal.WriteBytes(file.Key, file.After, () => Available(running, token));
            foreach (var package in packages)
            {
                Available(running, token);
                var layout = resolve(package + "/layout.json", false);
                var generated = InstallerEngine.GenerateLayoutMetadata(layout);
                journal.WriteBytes(package + "/layout.json", generated.Layout, () => Available(running, token));
                if (generated.Manifest is not null) journal.WriteBytes(package + "/manifest.json", generated.Manifest, () => Available(running, token));
                if (!InstallerEngine.TryValidateGeneratedLayout(layout, out var reason)) throw new IOException("Map layout verification failed: " + reason);
            }
            journal.Commit(() => Available(running, token));
        }
        catch (Exception failure)
        {
            try { journal.Restore(() => Available(running, CancellationToken.None)); }
            catch (Exception recovery)
            { throw new IOException("Map recovery is pending; originals and journal retained at " + journal.DirectoryPath, new AggregateException(failure, recovery)); }
            throw;
        }
        return new(files.Count, packages.Length, backup);
    }
    private static string CreateMapBackup(string backupRoot, DurableFileJournal journal)
    {
        var destination = Path.Combine(backupRoot, "maps-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".zip");
        var partial = destination + ".partial";
        var originals = journal.FileKeys.Select(key => (Key: key, Path: journal.OriginalPath(key))).Where(file => file.Path is not null).ToArray();
        using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            foreach (var file in originals) zip.CreateEntryFromFile(file.Path!, file.Key);
        using (var verify = ZipFile.OpenRead(partial))
        {
            if (verify.Entries.Count != originals.Length) throw new IOException("Incomplete map backup.");
            foreach (var original in originals)
            {
                using var saved = verify.GetEntry(original.Key)!.Open();
                using var before = File.OpenRead(journal.OriginalPath(original.Key)!);
                if (!SHA256.HashData(saved).AsSpan().SequenceEqual(SHA256.HashData(before))) throw new IOException("Map backup checksum mismatch.");
            }
        }
        File.Move(partial, destination, overwrite: false);
        return destination;
    }
}
