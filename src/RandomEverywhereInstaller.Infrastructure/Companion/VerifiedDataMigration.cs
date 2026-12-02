using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record DataMigrationResult(int Copied, int Reused, long Bytes, string JournalPath);

/// <summary>Copy and verify before the caller switches roots. Never removes source data.</summary>
public static class VerifiedDataMigration
{
    private sealed record Item(string Relative, long Size, string Hash);
    private sealed record Journal(string Source, string Destination, string State, IReadOnlyList<Item> Files);
    private static readonly string[] BootstrapFiles = ["settings.json", "settings.json.location.json"];

    public static DataMigrationResult Copy(string source, string destination, CancellationToken token, Action<int>? afterCopy = null, bool allowMissingSource = false)
        => CopyCore(source, destination, false, afterCopy, allowMissingSource, token);

    public static DataMigrationResult CopyAudio(string source, string destination, CancellationToken token, bool allowMissingSource = false)
        => CopyCore(source, destination, true, null, allowMissingSource, token);

    private static string AudioSource(string source)
    {
        try { return CompanionStoragePaths.ValidateRoot(source); }
        catch (IOException)
        {
            var logical = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
            if (!Path.GetFileName(logical).Equals("Audio", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(Path.GetDirectoryName(logical)), ".RandomEverywhereCompanion", StringComparison.OrdinalIgnoreCase)) throw;
            // Narrow, read-only compatibility path. Never relax destination or worker guards.
            var physical = SoundXmlTargetDiscovery.ResolveCommunity(logical);
            CompanionStoragePaths.RejectLinks(physical);
            foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
                if (CompanionStoragePaths.IsWithin(physical, Environment.GetFolderPath(folder))) throw;
            return physical;
        }
    }

    private static DataMigrationResult CopyCore(string source, string destination, bool audio, Action<int>? afterCopy, bool allowMissingSource, CancellationToken token)
    {
        source = audio ? AudioSource(source) : CompanionStoragePaths.ValidateRoot(source);
        destination = CompanionStoragePaths.ValidateRoot(destination);
        if (CompanionStoragePaths.IsWithin(source, destination) || CompanionStoragePaths.IsWithin(destination, source))
            throw new IOException("Migration source and destination must not overlap.");
        var items = new List<Item>();
        var folders = new Stack<string>();
        var sourceExists = true;
        try
        {
            if ((File.GetAttributes(source) & FileAttributes.Directory) == 0) throw new IOException("Migration source is not a directory.");
        }
        catch (Exception error) when (allowMissingSource && error is (FileNotFoundException or DirectoryNotFoundException))
        {
            if (!new DriveInfo(Path.GetPathRoot(source)!).IsReady) throw new IOException("Migration source drive is unavailable.", error);
            sourceExists = false;
        }
        if (sourceExists) folders.Push(source);
        long required = 0;
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Pop();
            CompanionStoragePaths.RejectLinks(folder);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                CompanionStoragePaths.RejectLinks(entry.FullName);
                var relative = Path.GetRelativePath(source, entry.FullName);
                if (relative.Equals(".Migration", StringComparison.OrdinalIgnoreCase) || !audio && BootstrapFiles.Contains(relative, StringComparer.OrdinalIgnoreCase)) continue;
                if (entry is DirectoryInfo) { folders.Push(entry.FullName); continue; }
                if (items.Count >= 100000) throw new IOException("Migration file inventory exceeds its limit.");
                using var input = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                var item = new Item(relative, input.Length, Convert.ToHexString(SHA256.HashData(input)));
                var target = CompanionStoragePaths.ManagedPath(destination, relative);
                if (Directory.Exists(target)) throw new IOException("Migration destination is a directory instead of a file: " + target);
                if (File.Exists(target))
                {
                    if (!Matches(target, item)) throw new IOException("Migration conflict; no files were overwritten: " + target);
                }
                else required = checked(required + item.Size);
                items.Add(item);
            }
        }
        var drive = new DriveInfo(Path.GetPathRoot(destination)!);
        if (!drive.IsReady || drive.AvailableFreeSpace < checked(required + 16 * 1024 * 1024))
            throw new IOException("Insufficient free space for verified data migration.");
        token.ThrowIfCancellationRequested();
        var journalFolder = CompanionStoragePaths.ManagedPath(destination, ".Migration");
        Directory.CreateDirectory(journalFolder);
        var journalPath = CompanionStoragePaths.ManagedPath(journalFolder,
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.ToUpperInvariant()))) + ".json");
        if (File.Exists(journalPath))
        {
            var previous = JsonSerializer.Deserialize<Journal>(File.ReadAllText(journalPath));
            if (previous is null || previous.Source != source || previous.Destination != destination ||
                previous.State is not ("Copying" or "Verified"))
                throw new IOException("Unrecognized migration journal; existing file was preserved.");
        }
        WriteJournal(journalPath, new(source, destination, "Copying", items));
        var copied = 0; var reused = 0;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var original = CompanionStoragePaths.ManagedPath(source, item.Relative);
            var target = CompanionStoragePaths.ManagedPath(destination, item.Relative);
            if (!Matches(original, item)) throw new IOException("Migration source changed: " + original);
            if (File.Exists(target))
            {
                if (!Matches(target, item)) throw new IOException("Migration destination changed: " + target);
                reused++; continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + ".migration-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var input = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[128 * 1024];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    { token.ThrowIfCancellationRequested(); output.Write(buffer.AsSpan(0, read)); }
                    output.Flush(true);
                }
                if (!Matches(temporary, item)) throw new IOException("Migration copy verification failed: " + original);
                CompanionStoragePaths.RejectLinks(target);
                File.Move(temporary, target, overwrite: false);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            copied++;
            afterCopy?.Invoke(copied);
        }
        // Revalidate the whole snapshot before authorizing the caller to switch.
        var expectedFiles = items.Select(item => item.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sourceExists || Directory.Exists(source)) folders.Push(source);
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Pop();
            CompanionStoragePaths.RejectLinks(folder);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                CompanionStoragePaths.RejectLinks(entry.FullName);
                var relative = Path.GetRelativePath(source, entry.FullName);
                if (relative.Equals(".Migration", StringComparison.OrdinalIgnoreCase) || !audio && BootstrapFiles.Contains(relative, StringComparer.OrdinalIgnoreCase)) continue;
                if (entry is DirectoryInfo) { folders.Push(entry.FullName); continue; }
                if (!expectedFiles.Remove(relative)) throw new IOException("Migration source inventory changed: " + relative);
            }
        }
        if (expectedFiles.Count != 0) throw new IOException("Migration source files disappeared before completion.");
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (!Matches(CompanionStoragePaths.ManagedPath(source, item.Relative), item) ||
                !Matches(CompanionStoragePaths.ManagedPath(destination, item.Relative), item))
                throw new IOException("Migration verification changed before completion: " + item.Relative);
        }
        WriteJournal(journalPath, new(source, destination, "Verified", items));
        return new(copied, reused, items.Sum(i => i.Size), journalPath);
    }

    private static bool Matches(string file, Item item)
    {
        CompanionStoragePaths.RejectLinks(file);
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return input.Length == item.Size && Convert.ToHexString(SHA256.HashData(input)) == item.Hash;
    }

    private static void WriteJournal(string path, Journal journal)
    {
        CompanionStoragePaths.RejectLinks(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, journal); stream.Flush(true); }
            CompanionStoragePaths.RejectLinks(path);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
