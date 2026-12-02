using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>Durable, scoped recovery for WAV activation and its package metadata.</summary>
internal sealed class BasepackSoundTransaction
{
    internal const string RecoveryDirectory = "BasepackSoundRecovery";
    internal const string LegacySoundRelative = "SimObjects/Airplanes/hpg-airbus-h145-ems/Sound/";
    private const long MaxJournalBytes = 8 * 1024 * 1024;
    internal const long MaxMetadataBytes = 32 * 1024 * 1024;
    private sealed record Entry(string RelativePath, string? Backup, string? BeforeSha256, long BeforeSize,
        DateTime? OriginalWriteTimeUtc, string? AfterSha256 = null, long? AfterSize = null);
    private sealed record Journal(int SchemaVersion, string State, string Community, string Commit, List<Entry> Files, string? PackagePath = null, List<string>? Directories = null);
    private readonly string _operation;
    private Journal _journal;

    private BasepackSoundTransaction(string operation, Journal journal) { _operation = operation; _journal = journal; }
    internal string Operation => _operation;
    internal bool Committed => _journal.State == "Committed";

    internal static string RecoveryRoot(string dataRoot, string? community = null)
    {
        if (!Path.IsPathFullyQualified(dataRoot)) throw new IOException("An absolute application data directory is required.");
        var data = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (data.Length == 0 || data.Equals(Path.GetPathRoot(dataRoot)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) || File.Exists(data))
            throw new IOException("Recovery requires a dedicated application data directory.");
        CompanionStoragePaths.RejectLinks(data);
        if (community is not null && CompanionStoragePaths.IsWithin(data, Paths.CommunityPackagePaths.Community(community).PhysicalPath))
            throw new IOException("Sound recovery must be outside Community.");
        return CompanionStoragePaths.ManagedPath(data, RecoveryDirectory);
    }

    internal static FileStream Acquire(string dataRoot, string? community = null)
    {
        var root = RecoveryRoot(dataRoot, community);
        Directory.CreateDirectory(root);
        return new FileStream(CompanionStoragePaths.ManagedPath(root, "operation.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    internal static bool Pending(string dataRoot)
    {
        var root = RecoveryRoot(dataRoot);
        if (!Directory.Exists(root)) return false;
        using var operationLock = Acquire(dataRoot);
        return Operations(root).Any(transaction => transaction._journal.State is not ("Committed" or "Restored"));
    }

    internal static int Recover(string community, string dataRoot, Func<bool> simulatorRunning)
    {
        var expectedCommunity = Community(community);
        var physicalCommunity = Paths.CommunityPackagePaths.Community(expectedCommunity).PhysicalPath;
        var root = RecoveryRoot(dataRoot, expectedCommunity);
        if (!Directory.Exists(root)) return 0;
        var transactions = Operations(root).ToArray();
        if (transactions.Any(transaction => transaction._journal.State is not ("Committed" or "Restored") &&
            !transaction._journal.Community.Equals(expectedCommunity, StringComparison.OrdinalIgnoreCase) &&
            !transaction._journal.Community.Equals(physicalCommunity, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Pending sound recovery belongs to another Community folder. Select that folder before updating sounds.");
        var restored = 0;
        foreach (var transaction in transactions)
        {
            if (transaction._journal.State is "Committed" or "Restored") { transaction.Cleanup(); continue; }
            transaction.Restore(simulatorRunning);
            restored++;
        }
        return restored;
    }

    internal static BasepackSoundTransaction Create(string community, string dataRoot, string commit, bool fullPackage = false)
    {
        var root = RecoveryRoot(dataRoot, community);
        var id = Guid.NewGuid().ToString("N");
        var operation = CompanionStoragePaths.ManagedPath(root, id);
        var preparing = CompanionStoragePaths.ManagedPath(root, ".preparing-" + id);
        Directory.CreateDirectory(preparing);
        var package = Package(community);
        if (CompanionStoragePaths.IsWithin(dataRoot, package)) throw new IOException("Sound recovery must be outside the physical Basepack.");
        var transaction = new BasepackSoundTransaction(preparing, new Journal(fullPackage ? 2 : 1, "Preparing", Community(community), commit, [], package, fullPackage ? [] : null));
        transaction.Save();
        Directory.Move(preparing, operation);
        return new BasepackSoundTransaction(operation, transaction._journal);
    }

    internal void Prepare(IReadOnlyList<BasepackSoundFile> files, IReadOnlySet<string> missing, Func<bool> simulatorRunning, CancellationToken token)
    {
        var package = Package(_journal.Community);
        var paths = files.Select(BasepackSoundUpdateService.Destination).Concat(["layout.json", "manifest.json"])
            .Select(path => _journal.SchemaVersion == 2 ? BasepackSoundUpdateService.ResolveRelative(package, path) : path)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        for (var index = 0; index < paths.Length; index++)
        {
            CheckAvailable(simulatorRunning, token);
            var relative = paths[index];
            var target = Target(relative);
            var exists = Exists(target);
            var file = files.FirstOrDefault(item => BasepackSoundUpdateService.Destination(item).Equals(relative, StringComparison.OrdinalIgnoreCase));
            if (file is not null && exists == missing.Contains(file.Name))
                throw new IOException("The sound installation changed after planning: " + target);
            if (!exists) _journal.Files.Add(new(relative, null, null, 0, null));
            else
            {
                var limit = file is not null && !relative.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                    ? BasepackSoundUpdateService.MaximumFileBytes : MaxMetadataBytes;
                var info = new FileInfo(target);
                if (info.Length > limit) throw new IOException("Existing sound-update file exceeds the recovery size limit: " + target);
                var stamp = info.LastWriteTimeUtc;
                var before = Hash(target);
                var backup = index.ToString(CultureInfo.InvariantCulture) + ".original";
                _journal.Files.Add(new(relative, backup, before, info.Length, stamp));
                Save(); // Declare even an incomplete backup before creating it; Preparing never changes targets.
                CopyVerified(target, Local(backup), before, info.Length, stamp);
                if (Hash(target) != before || File.GetLastWriteTimeUtc(target) != stamp)
                    throw new IOException("Sound-update target changed during backup: " + target);
            }
            Save();
        }
        _journal = _journal with { State = "Prepared" };
        Save();
    }

    internal string DownloadPath(int index) => Local(index.ToString(CultureInfo.InvariantCulture) + ".download");
    internal string OriginalPath(string relative) => Local(Find(relative).Backup ?? throw new IOException("File did not exist before the sound update."));
    internal string OriginalHash(string relative) => Find(relative).BeforeSha256 ?? throw new IOException("File did not exist before the sound update.");
    internal bool OriginallyPresent(string relative) => Find(relative).BeforeSha256 is not null;

    internal void ValidateOriginals()
    {
        foreach (var entry in _journal.Files)
        {
            if (entry.Backup is null) continue;
            var backup = Local(entry.Backup);
            if (!Exists(backup) || new FileInfo(backup).Length != entry.BeforeSize || Hash(backup) != entry.BeforeSha256)
                throw new IOException("Sound recovery backup is missing or corrupt: " + backup);
        }
    }

    internal void Activate(string relative, string source, string expected, long length, Func<bool> simulatorRunning, CancellationToken token)
    {
        CheckAvailable(simulatorRunning, token);
        var index = _journal.Files.FindIndex(entry => entry.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new IOException("Unplanned sound-update destination.");
        var entry = _journal.Files[index];
        ValidateBefore(entry);
        _journal.Files[index] = entry = entry with { AfterSha256 = expected, AfterSize = length };
        _journal = _journal with { State = "Applying" };
        Save(); // Expected bytes and the temporary-file owner are durable before activation starts.
        var target = Target(entry.RelativePath);
        EnsureParents(entry.RelativePath);
        var temporary = Temporary(index);
        CopyVerified(source, temporary, expected, length, null);
        CheckAvailable(simulatorRunning, token);
        ValidateBefore(entry);
        CompanionStoragePaths.RejectLinks(target);
        File.Move(temporary, target, overwrite: entry.BeforeSha256 is not null);
        if (Hash(target) != expected) throw new IOException("Sound-update activation verification failed: " + target);
    }

    internal void ActivateMetadata(string relative, byte[] bytes, Func<bool> simulatorRunning, CancellationToken token)
    {
        if (bytes.LongLength > MaxMetadataBytes) throw new IOException("Generated metadata exceeds the recovery size limit.");
        var source = Local(relative + ".download");
        WriteBytes(source, bytes, false);
        Activate(relative, source, Convert.ToHexString(SHA256.HashData(bytes)), bytes.LongLength, simulatorRunning, token);
    }

    internal void Commit(Func<bool> simulatorRunning, CancellationToken token)
    {
        CheckAvailable(simulatorRunning, token);
        ValidateOriginals();
        foreach (var entry in _journal.Files)
        {
            var target = Target(entry.RelativePath);
            var expected = entry.AfterSha256 ?? entry.BeforeSha256;
            if (expected is null ? Exists(target) : !Exists(target) || Hash(target) != expected)
                throw new IOException("Sound-update target changed before commit: " + target);
        }
        _journal = _journal with { State = "Committed" };
        Save();
    }

    internal void Restore(Func<bool> simulatorRunning)
    {
        if (_journal.State is "Committed" or "Restored") { Cleanup(); return; }
        CheckAvailable(simulatorRunning, CancellationToken.None);
        if (_journal.State == "Preparing")
        {
            // Activation cannot start until every original and the Prepared journal are durable.
            _journal = _journal with { State = "Restored" };
            Save(); Cleanup(); return;
        }
        // Validate every backup and current destination before the first recovery write.
        ValidateOriginals();
        foreach (var entry in _journal.Files)
        {
            ValidateRecoverable(entry);
        }
        for (var index = _journal.Files.Count - 1; index >= 0; index--)
        {
            CheckAvailable(simulatorRunning, CancellationToken.None);
            var entry = _journal.Files[index];
            var target = Target(entry.RelativePath);
            ValidateRecoverable(entry);
            DeleteTemporary(index);
            if (entry.BeforeSha256 is null)
            {
                if (Exists(target)) File.Delete(target);
            }
            else if (!Exists(target) || Hash(target) != entry.BeforeSha256 || File.GetLastWriteTimeUtc(target) != entry.OriginalWriteTimeUtc)
            {
                var temporary = Temporary(index);
                CopyVerified(Local(entry.Backup!), temporary, entry.BeforeSha256, entry.BeforeSize, entry.OriginalWriteTimeUtc);
                CheckAvailable(simulatorRunning, CancellationToken.None);
                ValidateRecoverable(entry);
                File.Move(temporary, target, overwrite: true);
            }
        }
        if (_journal.Directories is not null)
            foreach (var relative in _journal.Directories.OrderByDescending(path => path.Count(c => c == '/')))
            {
                var directory = Target(relative);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
        _journal = _journal with { State = "Restored" };
        Save(); Cleanup();
    }

    internal void Cleanup()
    {
        if (_journal.State is not ("Committed" or "Restored")) return;
        for (var index = 0; index < _journal.Files.Count; index++)
        {
            DeleteTemporary(index);
            DeleteLocal(index.ToString(CultureInfo.InvariantCulture) + ".original");
            DeleteLocal(index.ToString(CultureInfo.InvariantCulture) + ".download");
        }
        DeleteLocal("layout.json.download"); DeleteLocal("manifest.json.download");
        DeleteLocal("layout.json.download.writing"); DeleteLocal("manifest.json.download.writing"); DeleteLocal("journal.json.writing");
        // Terminal journals remain as small recovery receipts. Unknown files are never removed.
    }

    private void DeleteLocal(string relative) { var path = Local(relative); if (Exists(path)) File.Delete(path); }
    private void DeleteTemporary(int index) { var path = Temporary(index); if (Exists(path)) File.Delete(path); }
    private string Temporary(int index)
    {
        var target = Target(_journal.Files[index].RelativePath);
        var path = Path.Combine(Path.GetDirectoryName(target)!, ".rae-sound-" + Path.GetFileName(_operation) + "-" + index.ToString(CultureInfo.InvariantCulture) + ".tmp");
        CompanionStoragePaths.RejectLinks(path);
        return path;
    }

    private Entry Find(string relative) => _journal.Files.Single(entry => entry.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
    private string Local(string relative) => CompanionStoragePaths.ManagedPath(_operation, relative);
    private string Target(string relative)
    {
        ValidateRelative(relative, _journal.SchemaVersion);
        var package = Package(_journal.Community);
        var expected = _journal.PackagePath ?? Path.Combine(_journal.Community, MissionSoundCheck.PackFolder);
        PackagePathException.RequireSameTarget(Path.Combine(_journal.Community, MissionSoundCheck.PackFolder), expected, package);
        return CompanionStoragePaths.ManagedPath(package, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private void EnsureParents(string relative)
    {
        if (_journal.SchemaVersion == 1)
        {
            if (!Directory.Exists(Path.GetDirectoryName(Target(relative)))) throw new IOException("Legacy sound destination directory is unavailable.");
            return;
        }
        var parts = relative.Split('/');
        for (var count = 1; count < parts.Length; count++)
        {
            var parent = string.Join('/', parts.Take(count)); var directory = Target(parent);
            if (Directory.Exists(directory)) continue;
            if (_journal.SchemaVersion != 2 || _journal.Directories is null) throw new IOException("Legacy sound destination directory is unavailable.");
            if (!_journal.Directories.Contains(parent, StringComparer.OrdinalIgnoreCase)) { _journal.Directories.Add(parent); Save(); }
            Directory.CreateDirectory(directory); CompanionStoragePaths.RejectLinks(directory);
        }
    }

    private void ValidateBefore(Entry entry)
    {
        var target = Target(entry.RelativePath);
        if (entry.BeforeSha256 is null ? Exists(target) : !Exists(target) || Hash(target) != entry.BeforeSha256 || File.GetLastWriteTimeUtc(target) != entry.OriginalWriteTimeUtc)
            throw new IOException("Sound-update target changed after backup: " + target);
    }

    private void ValidateRecoverable(Entry entry)
    {
        var target = Target(entry.RelativePath);
        var current = Exists(target) ? Hash(target) : null;
        if (current == entry.BeforeSha256 || entry.AfterSha256 is not null && current == entry.AfterSha256) return;
        throw new IOException("Sound recovery preserves a target changed externally: " + target);
    }

    private void Save()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_journal);
        if (bytes.LongLength > MaxJournalBytes) throw new IOException("Sound recovery journal exceeds its byte budget; existing evidence retained.");
        WriteBytes(Local("journal.json"), bytes, true);
    }

    private static IEnumerable<BasepackSoundTransaction> Operations(string root)
    {
        foreach (var operation in Directory.EnumerateDirectories(root))
        {
            CompanionStoragePaths.RejectLinks(operation);
            var name = Path.GetFileName(operation);
            // Creation publishes the complete initial journal with one directory rename.
            // A crash before that rename cannot have touched package files. Retain its
            // private preparation directory rather than interpreting or deleting unknown data.
            if (name.StartsWith(".preparing-", StringComparison.Ordinal) && Guid.TryParseExact(name[11..], "N", out _)) continue;
            if (!Guid.TryParseExact(name, "N", out _))
                throw new IOException("Unknown sound recovery operation: " + operation);
            var path = CompanionStoragePaths.ManagedPath(operation, "journal.json");
            if (new FileInfo(path).Length > MaxJournalBytes) throw new IOException("Sound recovery journal is too large.");
            Journal journal;
            try
            {
                journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path)) ?? throw new IOException("Empty sound recovery journal.");
                ValidateJournal(journal);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or NotSupportedException)
            { throw new IOException("Invalid sound recovery journal: " + path, error); }
            yield return new BasepackSoundTransaction(operation, journal);
        }
    }

    private static void ValidateJournal(Journal journal)
    {
        if (journal.SchemaVersion is not (1 or 2) || journal.State is not ("Preparing" or "Prepared" or "Applying" or "Committed" or "Restored") ||
            journal.Files is null || journal.Files.Count > BasepackSoundUpdateService.MaximumFiles + 2 || !BasepackSoundUpdateService.IsSha(journal.Commit, 40))
            throw new IOException("Unsupported sound recovery journal.");
        if (Community(journal.Community) != journal.Community) throw new IOException("Noncanonical sound recovery Community.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < journal.Files.Count; index++)
        {
            var entry = journal.Files[index];
            if (entry is null) throw new IOException("Invalid sound recovery entry.");
            ValidateRelative(entry.RelativePath, journal.SchemaVersion);
            if (!paths.Add(entry.RelativePath) || entry.BeforeSize < 0 || entry.BeforeSize > BasepackSoundUpdateService.MaximumFileBytes ||
                (entry.BeforeSha256 is null ? entry.Backup is not null || entry.OriginalWriteTimeUtc is not null || entry.BeforeSize != 0 :
                    !BasepackSoundUpdateService.IsSha(entry.BeforeSha256, 64) || entry.Backup != index.ToString(CultureInfo.InvariantCulture) + ".original" || entry.OriginalWriteTimeUtc is null) ||
                (entry.AfterSha256 is null ? entry.AfterSize is not null : !BasepackSoundUpdateService.IsSha(entry.AfterSha256, 64) || entry.AfterSize is null or < 0 || entry.AfterSize > BasepackSoundUpdateService.MaximumFileBytes))
                throw new IOException("Invalid sound recovery entry.");
        }
        if (journal.State is "Prepared" or "Applying" or "Committed" && (!paths.Contains("layout.json") || !paths.Contains("manifest.json")))
            throw new IOException("Sound recovery metadata originals are missing.");
        if (journal.Directories is not null)
        {
            if (journal.SchemaVersion != 2 || journal.Directories.Count > BasepackSoundUpdateService.MaximumFiles * 32 ||
                journal.Directories.Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Directories.Count)
                throw new IOException("Invalid sound recovery directory list.");
            foreach (var directory in journal.Directories)
            {
                BasepackSoundUpdateService.ValidatePackagePath(directory);
                if (paths.Contains(directory) || !journal.Files.Any(entry => entry.RelativePath.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Unowned sound recovery directory.");
            }
        }
    }

    private static void ValidateRelative(string relative, int schemaVersion)
    {
        if (relative is "layout.json" or "manifest.json") return;
        if (schemaVersion == 2) { BasepackSoundUpdateService.ValidatePackagePath(relative); return; }
        if (relative is null || !relative.StartsWith(LegacySoundRelative, StringComparison.Ordinal)) throw new IOException("Unapproved sound recovery target.");
        BasepackSoundUpdateService.ValidateName(relative[LegacySoundRelative.Length..]);
    }

    internal static string Community(string community)
    {
        if (string.IsNullOrWhiteSpace(community) || !Path.IsPathFullyQualified(community)) throw new IOException("An absolute Community folder is required.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(community));
        _ = Paths.CommunityPackagePaths.Community(full);
        if (full.Length == 0 || full.Equals(Path.GetPathRoot(community)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Community cannot be a disk root.");
        return full;
    }

    internal static string Package(string community)
        => Paths.CommunityPackagePaths.Package(Community(community), MissionSoundCheck.PackFolder).PhysicalPath;

    internal static void CheckAvailable(Func<bool> simulatorRunning, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (simulatorRunning()) throw new InstallerException("SIM-004", "Close Microsoft Flight Simulator before sound updates or recovery.");
    }

    internal static bool Exists(string path)
    {
        CompanionStoragePaths.RejectLinks(path);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) throw new IOException("Expected a file: " + path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string Hash(string path)
    {
        CompanionStoragePaths.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static void CopyVerified(string source, string destination, string expected, long length, DateTime? modified)
    {
        CompanionStoragePaths.RejectLinks(source); CompanionStoragePaths.RejectLinks(destination);
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (input.Length != length) throw new IOException("Sound recovery copy source size changed.");
            var buffer = new byte[81920]; long total = 0; int read;
            while ((read = input.Read(buffer)) > 0)
            {
                total += read;
                if (total > length) throw new IOException("Sound recovery copy exceeded its expected size.");
                output.Write(buffer, 0, read);
            }
            output.Flush(true);
            if (total != length) throw new IOException("Sound recovery copy was incomplete.");
        }
        if (Hash(destination) != expected) throw new IOException("Sound recovery copy hash mismatch.");
        if (modified is not null) File.SetLastWriteTimeUtc(destination, modified.Value);
    }

    private static void WriteBytes(string path, byte[] bytes, bool overwrite)
    {
        CompanionStoragePaths.RejectLinks(path);
        var temporary = path + ".writing";
        CompanionStoragePaths.RejectLinks(temporary);
        // Only the lock-owning writer uses this exact journal staging path.
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { output.Write(bytes); output.Flush(true); }
        File.Move(temporary, path, overwrite);
    }
}
