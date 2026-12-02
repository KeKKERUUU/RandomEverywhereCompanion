using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RandomEverywhereInstaller.Infrastructure.Recovery;

/// <summary>Write-ahead, streamed originals and conflict-preserving recovery. The host supplies a scoped target resolver.</summary>
internal sealed class DurableFileJournal
{
    internal const long MaximumLogBytes = 128L * 1024 * 1024;
    private sealed record Header(int Schema, string Kind, string Owner, string Id, string State, string? DataOwner = null, bool RequiresPackagePaths = false);
    private sealed record Identity(string Hash, long Size);
    private sealed record Record(string Op, string Key, string? Backup = null, Identity? Identity = null, DateTime? Stamp = null);
    private sealed class Entry(string key, string? backup, Identity? before, DateTime? stamp)
    {
        internal string Key { get; } = key;
        internal string? Backup { get; } = backup;
        internal Identity? Before { get; } = before;
        internal DateTime? Stamp { get; } = stamp;
        internal List<Identity?> Versions { get; } = [before];
    }
    private readonly string _root;
    private readonly Func<string, bool, string> _resolve;
    private Header _header;
    private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _directories = [];
    internal Action<string>? Checkpoint { get; set; }
    internal bool Terminal => _header.State is "Committed" or "Restored";
    internal string State => _header.State;
    internal string DirectoryPath => _root;
    internal IEnumerable<string> FileKeys => _files.Keys;
    internal string? OriginalPath(string key)
    {
        if (!_files.TryGetValue(key, out var entry)) throw new IOException("Recovery original was not captured.");
        if (entry.Backup is null) return null;
        var path = Local(entry.Backup);
        if (Inspect(path) != entry.Before) throw new IOException("Recovery original is missing or corrupt: " + path);
        return path;
    }
    private string LogPath => Local("operations.jsonl");
    private string HeaderPath => Local("transaction.json");

    internal static bool IsPending(string directory)
    {
        var path = Scoped(directory, Path.Combine(directory, "transaction.json"));
        if (!File.Exists(path)) return true;
        try
        {
            if (new FileInfo(path).Length > 65536) throw new IOException("Recovery header is too large.");
            var header = JsonSerializer.Deserialize<Header>(File.ReadAllBytes(path));
            if (header is null || header.Schema != 1 || header.State is not ("Active" or "Committed" or "Restored")) throw new IOException("Unsupported recovery header.");
            return header.State == "Active";
        }
        catch (JsonException ex) { throw new IOException("Corrupt recovery header; evidence retained.", ex); }
    }

    private DurableFileJournal(string root, Header header, Func<string, bool, string> resolve)
    { _root = Path.GetFullPath(root); _header = header; _resolve = resolve; }

    internal static DurableFileJournal Create(string root, string kind, string owner, Func<string, bool, string> resolve, string? dataOwner = null)
    {
        var result = new DurableFileJournal(root, new(1, kind, Path.GetFullPath(owner), Guid.NewGuid().ToString("N"), "Active", dataOwner is null ? null : Path.GetFullPath(dataOwner),
            File.Exists(Scoped(root, Path.Combine(root, "package-paths.json")))), resolve);
        Directory.CreateDirectory(root);
        using (var log = new FileStream(result.LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) log.Flush(true);
        result.SaveHeader();
        return result;
    }

    internal static DurableFileJournal Open(string root, string kind, string owner, Func<string, bool, string> resolve, string? dataOwner = null,
        Action<string>? onOwnerMismatch = null)
    {
        Scoped(root, root);
        var headerPath = Scoped(root, Path.Combine(root, "transaction.json"));
        if (new FileInfo(headerPath).Length > 65536) throw new IOException("Recovery header is too large.");
        Header header;
        try { header = JsonSerializer.Deserialize<Header>(File.ReadAllBytes(headerPath)) ?? throw new IOException("Missing recovery header."); }
        catch (JsonException ex) { throw new IOException("Corrupt recovery header; evidence was retained.", ex); }
        if (header.RequiresPackagePaths && !File.Exists(Scoped(root, Path.Combine(root, "package-paths.json"))))
            throw new IOException("Package identity journal is missing; recovery evidence retained.");
        if (header.Schema != 1 || header.Kind != kind || string.IsNullOrEmpty(header.Owner) || !Path.IsPathFullyQualified(header.Owner) ||
            !string.Equals(header.DataOwner, dataOwner is null ? null : Path.GetFullPath(dataOwner), StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(header.Id, "N", out _) || header.State is not ("Active" or "Committed" or "Restored"))
            throw new IOException("Recovery belongs to another scope or has an unsupported schema/state.");
        if (!string.Equals(header.Owner, Path.GetFullPath(owner), StringComparison.OrdinalIgnoreCase))
        {
            onOwnerMismatch?.Invoke(header.Owner);
            throw new IOException("Recovery belongs to another scope or has an unsupported schema/state.");
        }
        var result = new DurableFileJournal(root, header, resolve);
        if (!File.Exists(result.LogPath) || new FileInfo(result.LogPath).Length > MaximumLogBytes) throw new IOException("Missing or oversized recovery log.");
        using var input = new FileStream(result.LogPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 0) { input.Position = input.Length - 1; if (input.ReadByte() != '\n') throw new IOException("Incomplete recovery record; evidence was retained."); input.Position = 0; }
        using var reader = new StreamReader(input, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            Record record;
            try { record = JsonSerializer.Deserialize<Record>(line) ?? throw new IOException("Empty recovery record."); }
            catch (JsonException ex) { throw new IOException("Corrupt recovery record; evidence was retained.", ex); }
            result.Accept(record);
        }
        return result;
    }

    internal void Capture(string key, string? backupName = null)
    {
        Active(); var target = Target(key);
        if (_files.TryGetValue(key, out var existing)) { ValidateCurrent(existing); return; }
        var before = Inspect(target); DateTime? stamp = before is null ? null : File.GetLastWriteTimeUtc(target);
        var backup = before is null ? null : backupName ?? "originals/" + _files.Count.ToString("x8", CultureInfo.InvariantCulture) + ".bin";
        if (backup is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Local(backup))!);
            CopyVerified(target, Local(backup), before!, stamp);
            if (Inspect(target) != before || File.GetLastWriteTimeUtc(target) != stamp) throw new IOException("Target changed while its recovery original was copied: " + target);
        }
        Append(new("Prepare", key, backup, before, stamp));
        Checkpoint?.Invoke("prepared:" + key);
    }

    internal void WriteFile(string key, string source, Action available)
    {
        available(); Capture(key); var entry = _files[key]; var expected = Inspect(source) ?? throw new FileNotFoundException("Staged recovery input is missing.", source);
        ValidateCurrent(entry); Append(new("Intent", key, Identity: expected)); Checkpoint?.Invoke("intent:" + key);
        var target = Target(key); EnsureParents(key);
        var temporary = Temporary(key);
        if (File.Exists(temporary)) throw new IOException("A retained transaction temporary must be recovered first: " + temporary);
        CopyVerified(source, temporary, expected, null);
        available(); ValidateOwned(entry); Checkpoint?.Invoke("before-write:" + key);
        // Recheck after injectable/host callbacks as well as before them.
        available(); ValidateOwned(entry); File.Move(temporary, target, overwrite: entry.Versions[^2] is not null);
        if (Inspect(target) != expected) throw new IOException("Transaction activation verification failed: " + target);
        Checkpoint?.Invoke("written:" + key);
    }

    internal void WriteBytes(string key, byte[] bytes, Action available)
    {
        var source = Local("input-" + Guid.NewGuid().ToString("N") + ".bin");
        WriteDurable(source, bytes, overwrite: false);
        try { WriteFile(key, source, available); }
        finally { if (File.Exists(source)) File.Delete(source); }
    }

    internal void DeleteFile(string key, Action available)
    {
        available(); Capture(key); var entry = _files[key]; ValidateCurrent(entry);
        Append(new("Intent", key)); Checkpoint?.Invoke("intent:" + key);
        available(); ValidateOwned(entry); File.Delete(Target(key)); Checkpoint?.Invoke("written:" + key);
    }

    internal void Commit(Action available)
    {
        Active(); available(); ValidateOriginals();
        foreach (var entry in _files.Values) ValidateCurrent(entry);
        Checkpoint?.Invoke("before-commit"); available();
        foreach (var entry in _files.Values) ValidateCurrent(entry);
        _header = _header with { State = "Committed" }; SaveHeader(); Checkpoint?.Invoke("committed");
    }

    internal void Restore(Action available)
    {
        if (Terminal) return;
        available(); ValidateOriginals(); foreach (var entry in _files.Values) ValidateOwned(entry);
        foreach (var entry in _files.Values.Reverse())
        {
            available(); ValidateOwned(entry); Checkpoint?.Invoke("before-restore:" + entry.Key);
            available(); ValidateOwned(entry); var target = Target(entry.Key);
            var temporary = Temporary(entry.Key); if (File.Exists(temporary)) File.Delete(temporary);
            if (entry.Before is null) { if (File.Exists(target)) File.Delete(target); }
            else if (Inspect(target) != entry.Before || File.GetLastWriteTimeUtc(target) != entry.Stamp)
            {
                EnsureParents(entry.Key, record: false);
                CopyVerified(Local(entry.Backup!), temporary, entry.Before, entry.Stamp);
                available(); ValidateOwned(entry); File.Move(temporary, target, overwrite: true);
            }
            Checkpoint?.Invoke("restored:" + entry.Key);
        }
        foreach (var key in _directories.AsEnumerable().Reverse())
        {
            available(); var directory = Target(key, directory: true);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) break;
                available();
                try { Directory.Delete(directory, recursive: false); break; }
                catch (IOException error) when (attempt < 2 && (error.HResult & 0xffff) == 145)
                { Thread.Sleep(20); } // Windows may still be releasing a deleted child's handle.
            }
        }
        available(); _header = _header with { State = "Restored" }; SaveHeader(); Checkpoint?.Invoke("restored");
        // Keep header, write-ahead log and originals as recovery evidence/user backup. Cleanup is a separate terminal-only operation.
    }

    private void EnsureParents(string key, bool record = true)
    {
        var missing = new Stack<string>(); var parent = key;
        while (parent.LastIndexOf('/') is var slash && slash >= 0)
        {
            parent = parent[..slash]; var directory = Target(parent, directory: true);
            if (Directory.Exists(directory)) break;
            missing.Push(parent);
        }
        foreach (var directory in missing)
        {
            if (record && !_directories.Contains(directory, StringComparer.OrdinalIgnoreCase)) Append(new("Directory", directory));
            Directory.CreateDirectory(Target(directory, directory: true));
        }
    }

    private void ValidateOriginals()
    {
        foreach (var entry in _files.Values)
            if (entry.Backup is not null && Inspect(Local(entry.Backup)) != entry.Before)
                throw new IOException("Recovery original is missing or corrupt: " + Local(entry.Backup));
    }
    private void ValidateCurrent(Entry entry)
    { if (Inspect(Target(entry.Key)) != entry.Versions[^1]) throw new IOException("Target changed after transaction planning: " + Target(entry.Key)); }
    private void ValidateOwned(Entry entry)
    { if (!entry.Versions.Contains(Inspect(Target(entry.Key)))) throw new IOException("Recovery preserves a file changed outside this transaction: " + Target(entry.Key)); }

    private void Append(Record record)
    {
        Active(); var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        using (var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            if (bytes.Length > 1024 * 1024 || stream.Length + bytes.Length + 1 > MaximumLogBytes) throw new IOException("Recovery log exceeds its bounded size.");
            stream.Write(bytes); stream.WriteByte((byte)'\n'); stream.Flush(true);
        }
        Accept(record);
    }
    private void Accept(Record record)
    {
        _ = Target(record.Key, record.Op == "Directory");
        if (record.Identity is { } identity && (identity.Size < 0 || identity.Hash is not { Length: 64 } || !identity.Hash.All(Uri.IsHexDigit))) throw new IOException("Invalid recovery file identity.");
        switch (record.Op)
        {
            case "Prepare":
                if (_files.ContainsKey(record.Key) || _files.Count >= 1_000_000 ||
                    (record.Identity is null ? record.Backup is not null || record.Stamp is not null :
                     record.Backup != "originals/" + _files.Count.ToString("x8", CultureInfo.InvariantCulture) + ".bin" &&
                     record.Backup != "Files/" + record.Key && record.Backup != "Packages/" + record.Key || record.Stamp is null))
                    throw new IOException("Invalid recovery original record.");
                _files.Add(record.Key, new(record.Key, record.Backup, record.Identity, record.Stamp)); break;
            case "Intent":
                if (!_files.TryGetValue(record.Key, out var entry) || record.Backup is not null || record.Stamp is not null) throw new IOException("Recovery intent has no original.");
                entry.Versions.Add(record.Identity); break;
            case "Directory":
                if (_directories.Contains(record.Key, StringComparer.OrdinalIgnoreCase) || record.Identity is not null || record.Backup is not null || record.Stamp is not null) throw new IOException("Invalid recovery directory record.");
                _directories.Add(record.Key); break;
            default: throw new IOException("Unsupported recovery record.");
        }
    }
    private void Active() { if (Terminal) throw new InvalidOperationException("This transaction is already terminal."); }
    private string Target(string key, bool directory = false)
    {
        if (string.IsNullOrEmpty(key) || key.Contains('\\') || key.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) throw new IOException("Invalid recovery target key.");
        return _resolve(key, directory);
    }
    private string Temporary(string key) => Scoped(Path.GetDirectoryName(Target(key))!, Target(key) + ".rae-txn-" + _header.Id + ".tmp");
    private string Local(string relative) => Scoped(_root, Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)));
    private void SaveHeader() => WriteDurable(HeaderPath, JsonSerializer.SerializeToUtf8Bytes(_header), overwrite: true);

    internal static string Scoped(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar); var full = Path.GetFullPath(candidate);
        if (!full.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("Recovery path escaped its root.");
        var current = fullRoot;
        foreach (var part in Path.GetRelativePath(fullRoot, full).Split(Path.DirectorySeparatorChar))
        {
            if (part != ".") current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked recovery path: " + current);
        }
        return full;
    }
    private static Identity? Inspect(string path)
    {
        Scoped(Path.GetDirectoryName(path)!, path);
        try { using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return new(Convert.ToHexString(SHA256.HashData(input)), input.Length); }
        catch (FileNotFoundException) { return null; } catch (DirectoryNotFoundException) { return null; }
    }
    private static void CopyVerified(string source, string destination, Identity expected, DateTime? stamp)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (new Identity(Convert.ToHexString(SHA256.HashData(input)), input.Length) != expected) throw new IOException("Recovery copy source changed.");
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Recovery copy destination already exists: " + destination);
        try { RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(source, destination, overwrite: false); }
        catch (IOException) when ((File.GetAttributes(source) & FileAttributes.Encrypted) != 0)
        {
            // Same-user readable EFS content may be copied to a volume without EFS.
            // The exclusively owned temporary was absent before File.Copy; never
            // overwrite an existing recovery original or touch the encrypted source.
            if (File.Exists(destination)) File.Delete(destination);
            input.Position = 0;
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { input.CopyTo(output); output.Flush(true); }
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        }
        using (var output = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) output.Flush(true);
        if (Inspect(destination) != expected) throw new IOException("Recovery copy is incomplete or corrupt.");
        if (stamp is not null) File.SetLastWriteTimeUtc(destination, stamp.Value);
    }
    private static void WriteDurable(string path, byte[] bytes, bool overwrite)
    {
        var temporary = Scoped(Path.GetDirectoryName(path)!, path + ".writing");
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
        File.Move(temporary, path, overwrite);
    }
}
