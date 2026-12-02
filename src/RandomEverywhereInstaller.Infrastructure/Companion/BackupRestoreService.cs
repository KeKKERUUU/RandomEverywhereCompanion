using System.IO.Compression;
using RandomEverywhereInstaller.Core.Installer;
using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>The backups the application can put back: the files a cleanup took out of the work folder, and the map files (with their layout) before the map fix.</summary>
public enum BackupKind { Unknown, Work, Maps }

public static class BackupRestoreService
{
    /// <summary>The kind is read from the name the application gave the ZIP; anything else is only a file to open by hand.</summary>
    public static BackupKind Classify(string zipPath)
    {
        var name = Path.GetFileName(zipPath);
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return BackupKind.Unknown;
        if (name.StartsWith("work-", StringComparison.OrdinalIgnoreCase)) return BackupKind.Work;
        if (name.StartsWith("maps-", StringComparison.OrdinalIgnoreCase)) return BackupKind.Maps;
        return BackupKind.Unknown;
    }

    /// <summary>Puts the files of the backup back under the folder they were taken from (the work folder, or the Community folder for maps). Returns how many files were restored.</summary>
    public static int Restore(string zipPath, string targetRoot, BackupKind kind, string? recoveryRoot = null) =>
        RestoreCore(zipPath, targetRoot, kind, recoveryRoot, MapTilePatchService.SimulatorRunning);

    internal static int RestoreCore(string zipPath, string targetRoot, BackupKind kind, string? recoveryRoot,
        Func<bool> simulatorRunning, Action<int>? beforeActivation = null)
    {
        if (kind == BackupKind.Unknown) throw new InvalidDataException("This kind of backup cannot be restored.");
        EnsureSimulatorClosed(simulatorRunning);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        using var zip = ZipFile.OpenRead(zipPath);
        var plan = new List<(ZipArchiveEntry Entry, string Destination)>();
        var bindings = new Dictionary<string, Paths.PackageDirectory>(StringComparer.OrdinalIgnoreCase);
        var destinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Length == 0 && entry.Name.Length == 0) continue;
            var relative = PackageFileInventory.Normalize(entry.FullName);
            string destination;
            if (kind == BackupKind.Maps)
            {
                if (!MapTilePatchService.IsBackupTarget(relative)) throw new IOException("Unapproved map backup target: " + relative);
                var parts = relative.Split('/', 2);
                if (parts.Length != 2) throw new IOException("A map backup must name a package and file.");
                if (!Directory.Exists(Path.Combine(root, parts[0]))) continue;
                var binding = Paths.CommunityPackagePaths.Package(root, parts[0]);
                bindings[parts[0]] = binding;
                destination = binding.File(parts[1].Replace('/', Path.DirectorySeparatorChar));
            }
            else destination = PackageFileInventory.SafeFile(root, relative);
            if (!destinations.TryAdd(destination, relative)) throw new InvalidDataException("The backup contains duplicate destinations: " + relative);
            // A map backup names the package first: it is put back only into a package that is still installed.
            if (kind == BackupKind.Maps && !Directory.Exists(Path.Combine(root, relative.Split('/')[0]))) continue;
            if (kind != BackupKind.Maps && HasLink(destination, root)) throw new IOException("The restore path traverses a reparse point: " + destination);
            plan.Add((entry, destination));
        }
        if (plan.Count == 0) return 0;
        var recovery = Path.GetFullPath(recoveryRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(zipPath))!, "RestoreRecovery"));
        if (bindings.Values.Any(binding => recovery.Equals(binding.PhysicalPath, StringComparison.OrdinalIgnoreCase) ||
            recovery.StartsWith(binding.PhysicalPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Restore recovery must be outside physical packages.");
        if (recovery.Equals(root, StringComparison.OrdinalIgnoreCase) || recovery.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Restore recovery must be outside the target folder.");
        var operation = PackageFileInventory.SafeFile(recovery, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(operation);
        var paths = kind == BackupKind.Maps ? Paths.CommunityOperationPaths.Create(root, operation) : null;
        foreach (var (name, binding) in bindings)
        {
            binding.Verify();
            PackagePathException.RequireSameTarget(binding.LogicalPath, binding.PhysicalPath, paths!.Resolve(name, true));
        }
        void RequireDestination(string destination)
        {
            if (paths is null) RequireSafePath(destination, root);
            else
            {
                var key = destinations[destination];
                PackagePathException.RequireSameTarget(Path.Combine(root, key), destination, paths.Resolve(key, false));
            }
        }
        void DeleteTemporary(string temporary, string destination)
        {
            RequireDestination(destination);
            RequireSafePath(temporary, Path.GetDirectoryName(destination)!);
            TryDelete(temporary);
        }
        var journal = Path.Combine(operation, "restore.json");
        var staged = new List<RestoreFile>();
        try
        {
            foreach (var (entry, destination) in plan)
            {
                RequireDestination(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".rae-restore";
                var file = new RestoreFile(destination, temporary, Path.Combine(operation, staged.Count + ".original"));
                staged.Add(file);
                using (var input = entry.Open())
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { input.CopyTo(output); output.Flush(true); if (output.Length != entry.Length) throw new IOException("Incomplete restore staging: " + entry.FullName); }
                file.ReplacementHash = Hash(temporary);
                if (File.Exists(destination))
                {
                    file.OriginalTime = File.GetLastWriteTimeUtc(destination);
                    using var original = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                    file.OriginalHash = Convert.ToHexString(SHA256.HashData(original));
                    original.Position = 0;
                    using (var snapshot = new FileStream(file.Backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { original.CopyTo(snapshot); snapshot.Flush(true); }
                    if (Hash(file.Backup) != file.OriginalHash) throw new IOException("Restore backup verification failed: " + destination);
                }
            }
            SaveJournal(journal, root, "prepared", staged);
            for (var i = 0; i < staged.Count; i++)
            {
                var file = staged[i];
                beforeActivation?.Invoke(i);
                EnsureSimulatorClosed(simulatorRunning);
                RequireDestination(file.Destination);
                if (file.OriginalHash is null ? File.Exists(file.Destination) : !File.Exists(file.Destination) || Hash(file.Destination) != file.OriginalHash)
                    throw new IOException("The restore target changed after backup: " + file.Destination);
                File.Move(file.Temporary, file.Destination, overwrite: file.OriginalHash is not null);
                file.Applied = true;
                SaveJournal(journal, root, "applying", staged);
            }
            SaveJournal(journal, root, "completed", staged);
        }
        catch (Exception failure)
        {
            var errors = new List<string>();
            foreach (var file in staged.Where(file => file.Applied).Reverse())
            {
                try
                {
                    RequireDestination(file.Destination);
                    if (File.Exists(file.Destination) && Hash(file.Destination) != file.ReplacementHash)
                        throw new IOException("Restored file changed externally; preserved: " + file.Destination);
                    if (file.OriginalHash is null) File.Delete(file.Destination);
                    else
                    {
                        if (Hash(file.Backup) != file.OriginalHash) throw new IOException("Restore snapshot changed: " + file.Backup);
                        var rollback = file.Destination + "." + Guid.NewGuid().ToString("N") + ".rae-restore";
                        try
                        {
                            RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(file.Backup, rollback, overwrite: false);
                            File.Move(rollback, file.Destination, overwrite: true);
                            File.SetLastWriteTimeUtc(file.Destination, file.OriginalTime);
                        }
                        finally { DeleteTemporary(rollback, file.Destination); }
                    }
                    file.Applied = false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { errors.Add(file.Destination + ": " + error.Message); }
            }
            try { SaveJournal(journal, root, errors.Count == 0 ? "rolled-back" : "recovery-required", staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors.Add("Journal: " + error.Message); }
            if (errors.Count > 0)
                throw new IOException("Restore failed and recovery is incomplete. Keep the originals and journal at " + operation + ". " + string.Join("; ", errors), failure);
            throw;
        }
        finally
        {
            foreach (var file in staged)
            {
                try { DeleteTemporary(file.Temporary, file.Destination); }
                catch (IOException error) { System.Diagnostics.Trace.TraceWarning("Restore temporary retained: {0}", error.Message); }
            }
        }
        return plan.Count;
    }

    private sealed class RestoreFile(string destination, string temporary, string backup)
    {
        public string Destination { get; } = destination;
        public string Temporary { get; } = temporary;
        public string Backup { get; } = backup;
        public string? OriginalHash { get; set; }
        public DateTime OriginalTime { get; set; }
        public string ReplacementHash { get; set; } = string.Empty;
        public bool Applied { get; set; }
    }

    private static string Hash(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void SaveJournal(string path, string root, string state, List<RestoreFile> files)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(output, new { TargetRoot = root, State = state, Files = files }); output.Flush(true); }
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string path)
    { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static void EnsureSimulatorClosed(Func<bool> simulatorRunning)
    { if (simulatorRunning()) throw new InstallerException("SIM-004", "Microsoft Flight Simulator is running. Close it before continuing."); }

    private static void RequireSafePath(string destination, string root)
    { if (HasLink(destination, root)) throw new IOException("The restore path traverses a reparse point: " + destination); }

    private static bool HasLink(string path, string root)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null && directory.FullName.Length >= root.Length; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
