using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Recovery;

namespace RandomEverywhereInstaller.Infrastructure.WorldData;

public sealed partial class WorldDataService
{
    internal Action<string>? TransactionCheckpoint { get; init; }
    private string RecoveryRoot => Path.Combine(_root, "recovery");

    public static bool HasPendingRecovery(string storage)
    {
        var root = Path.Combine(storage, "recovery"); Guard(root);
        if (!Directory.Exists(root)) return false;
        if (Directory.EnumerateFiles(root, "*.json").Any()) return true;
        return Directory.EnumerateDirectories(root).Where(path => Path.GetFileName(path) != "legacy-completed")
            .Any(path => !Guid.TryParseExact(Path.GetFileName(path), "N", out _) || DurableFileJournal.IsPending(path));
    }

    private FileStream AcquireWorldOperation()
    {
        Guard(_root); Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "world-operation.lock"); Guard(path);
        return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public int RecoverPending(string community)
    {
        Gate.Wait();
        try { using var lease = AcquireWorldOperation(); return RecoverCore(community); }
        finally { Gate.Release(); }
    }

    private int RecoverCore(string community)
    {
        _ = Paths.CommunityPackagePaths.Community(community); Guard(RecoveryRoot); _ensureClosed();
        if (!Directory.Exists(RecoveryRoot)) return 0;
        var count = 0;
        foreach (var directory in Directory.EnumerateDirectories(RecoveryRoot).Order(StringComparer.Ordinal).ToArray())
        {
            Guard(directory);
            if (Path.GetFileName(directory) == "legacy-completed") continue;
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) throw new IOException("Unknown world recovery directory: " + directory);
            if (!DurableFileJournal.IsPending(directory)) continue;
            var paths = Paths.CommunityOperationPaths.Open(community, directory);
            var transaction = DurableFileJournal.Open(directory, "WorldData", Path.GetFullPath(community), WorldResolver(community, paths), _root);
            if (transaction.Terminal) continue;
            transaction.Checkpoint = TransactionCheckpoint; transaction.Restore(_ensureClosed); count++;
        }
        foreach (var legacy in Directory.EnumerateFiles(RecoveryRoot, "*.json").ToArray())
        { RecoverLegacy(community, legacy); count++; }
        return count;
    }

    private DurableFileJournal NewWorldTransaction(string community, out Paths.CommunityOperationPaths paths)
    {
        var path = Path.Combine(RecoveryRoot, Guid.NewGuid().ToString("N")); Guard(path);
        paths = Paths.CommunityOperationPaths.Create(community, path);
        var journal = DurableFileJournal.Create(path, "WorldData", Path.GetFullPath(community), WorldResolver(community, paths), _root);
        journal.Checkpoint = TransactionCheckpoint; return journal;
    }

    private Func<string, bool, string> WorldResolver(string community, Paths.CommunityOperationPaths? paths = null) => (key, directory) =>
    {
        var parts = key.Split('/');
        if (parts[0] == "data" && (directory && parts.Length == 1 || !directory && key == "data/database-state.json"))
            return DurableFileJournal.Scoped(_root, parts.Length == 1 ? _root : StatePath);
        if (parts[0] != "community") throw new IOException("Unknown world-data recovery scope.");
        var relative = string.Join('/', parts.Skip(1));
        if (parts.Length == 1 && directory) return Path.GetFullPath(community);
        if (parts.Length < 2 || parts[1] is not ("hpg-airbus-h145" or "hpg-airbus-h145-ap")) throw new IOException("Unapproved world-data package.");
        var allowed = directory || parts.Length == 3 && parts[2] is "layout.json" or "manifest.json" ||
            parts.Length == 6 && parts[2] == "html_ui" && parts[4] == "db" && DatabaseTypes.Contains(Path.GetFileNameWithoutExtension(parts[5])) && Path.GetExtension(parts[5]) == ".json";
        if (!allowed) throw new IOException("Unapproved world-data recovery file.");
        return paths is null ? DurableFileJournal.Scoped(community, Path.Combine(community, relative.Replace('/', Path.DirectorySeparatorChar))) : paths.Resolve(relative, directory);
    };

    private static string WorldKey(string community, string path)
        => "community/" + Path.GetRelativePath(Path.GetFullPath(community), Path.GetFullPath(path)).Replace('\\', '/');

    private sealed record LegacyWorldSnapshot(List<WorldFileChange> Changes, Dictionary<string, byte[]?> Layouts, string PreviousState);
    private void RecoverLegacy(string community, string path)
    {
        // Old snapshots did not record metadata write identities. Recover provable states only;
        // changed/ambiguous metadata remains a visible conflict, never guessed or overwritten.
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) throw new IOException("Unknown legacy recovery file.");
        LegacyWorldSnapshot snapshot;
        try { snapshot = JsonSerializer.Deserialize<LegacyWorldSnapshot>(Read(path)) ?? throw new IOException("Empty legacy snapshot."); }
        catch (JsonException ex) { throw new IOException("Corrupt legacy snapshot retained.", ex); }
        if (snapshot.Changes is null || snapshot.Layouts is null || snapshot.PreviousState is null || snapshot.Changes.Count > 2048) throw new IOException("Invalid legacy snapshot.");
        var resolver = WorldResolver(community); var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in snapshot.Changes)
        {
            var key = WorldKey(community, file.Path); var target = resolver(key, false);
            if (!keys.Add(key) || file.Before is null || file.After is null || file.Before.Length > MaxBytes || file.After.Length > MaxBytes) throw new IOException("Invalid legacy database snapshot.");
            var current = Read(target);
            if (!current.AsSpan().SequenceEqual(file.Before) && !current.AsSpan().SequenceEqual(file.After)) throw new IOException("Legacy database changed externally; recovery retained: " + target);
        }
        foreach (var (file, before) in snapshot.Layouts)
        {
            var key = WorldKey(community, file); var target = resolver(key, false);
            if (!keys.Add(key) || Path.GetFileName(target) is not ("layout.json" or "manifest.json") ||
                (before is null ? File.Exists(target) : !File.Exists(target) || !Read(target).AsSpan().SequenceEqual(before)))
                throw new IOException("Legacy metadata lacks a verifiable write identity or has changed; evidence retained: " + target);
        }
        if (File.Exists(StatePath) && Encoding.UTF8.GetString(Read(StatePath)) != snapshot.PreviousState) throw new IOException("Legacy database state changed; evidence retained.");
        using var previousState = JsonDocument.Parse(snapshot.PreviousState);
        var transaction = NewWorldTransaction(community, out _);
        try
        {
            foreach (var file in snapshot.Changes) transaction.WriteBytes(WorldKey(community, file.Path), file.Before, _ensureClosed);
            transaction.Commit(_ensureClosed);
        }
        catch { transaction.Restore(_ensureClosed); throw; }
        _ensureClosed(); var archive = Path.Combine(RecoveryRoot, "legacy-completed"); Guard(archive); Directory.CreateDirectory(archive);
        File.Move(path, Path.Combine(archive, Path.GetFileName(path)), overwrite: false);
    }
}
