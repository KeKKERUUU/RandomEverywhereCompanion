using RandomEverywhereInstaller.Infrastructure.Updates;
using System.Collections;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Infrastructure.WorldData;

public sealed record WorldEntry(string Kind, bool Removal, string Json, string Label);
public sealed record WorldSyncResult(int Revision, int Counter, bool FromCache, int Hangars, int Hospitals);
public sealed record WorldFileChange(string Path, byte[] Before, byte[] After);
public sealed record WorldDatabasePlan(string Community, IReadOnlyList<WorldFileChange> Changes, string StateJson, string PreviousState, bool Restore)
{
    public IReadOnlyDictionary<string, string> PhysicalPackages { get; init; } = new Dictionary<string, string>();
}

/// <summary>Owns scoped persistence and explicit synchronization for Andrew's world-data contract.</summary>
public sealed partial class WorldDataService
{
    public const string Repository = "https://raw.githubusercontent.com/davierosoft/HEMS-random-everywhere-mission/main/shared-data/";
    public const string IssueUrl = "https://github.com/davierosoft/HEMS-random-everywhere-mission/issues/new";
    public const string TableName = "table_R&E_shared_waypoints.json";
    public static readonly string[] DatabaseTypes = ["airport", "airport-nocode", "airport-mil", "apron", "H_hospital", "H_civil", "runway"];
    private const int MaxBytes = 32 * 1024 * 1024;
    private readonly string _root;
    private readonly Action _ensureClosed;
    private readonly HttpClient? _http;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private string LocalPath => Path.Combine(_root, "local.json");
    private string CachePath => Path.Combine(_root, "published.json");
    private string StatePath => Path.Combine(_root, "database-state.json");
    private string CounterPath => Path.Combine(_root, "counter.json");
    public WorldDataService(string storage, HttpClient? http = null, Action? ensureClosed = null)
    {
        _root = Path.GetFullPath(storage);
        _http = http;
        _ensureClosed = ensureClosed ?? EnsureSimulatorClosed;
    }

    public int ReadCounter()
    {
        var value = File.Exists(CounterPath) ? JsonSerializer.Deserialize<int>(Read(CounterPath)) : 0;
        return value >= 0 ? value : throw new InvalidDataException("Invalid world-data revision counter.");
    }
    public IReadOnlyList<WorldEntry> Entries()
    {
        if (!File.Exists(LocalPath)) return [];
        var entries = JsonSerializer.Deserialize<List<WorldEntry>>(Read(LocalPath)) ?? throw new InvalidDataException("Invalid local world-data list.");
        foreach (var entry in entries) Validate(entry);
        return entries;
    }

    public async Task SaveAsync(WorldEntry entry, WorldEntry? replacing = null)
    {
        Validate(entry);
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = Entries().ToList();
            if (replacing is not null && !entries.Remove(replacing)) throw new IOException("The selected entry changed. Reload the list.");
            if (entry.Kind is "hangar_wps" or "hospitals_wps")
            {
                var id = Js.Str(Js.Obj(Js.Parse(entry.Json)), "id");
                if (entries.Any(e => e.Kind == entry.Kind && string.Equals(Js.Str(Js.Obj(Js.Parse(e.Json)), "id"), id, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("This waypoint name already exists. Select it and edit it instead.");
            }
            if (entries.Any(e => e.Kind == entry.Kind && e.Removal == entry.Removal && e.Json == entry.Json)) throw new IOException("This entry already exists.");
            entries.Add(entry);
            SaveLocal(entries);
        }
        finally { Gate.Release(); }
    }

    public async Task RemoveAsync(WorldEntry entry)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var entries = Entries().ToList();
            if (!entries.Remove(entry)) throw new IOException("The selected entry changed. Reload the list.");
            SaveLocal(entries);
        }
        finally { Gate.Release(); }
    }

    private void SaveLocal(List<WorldEntry> entries)
    {
        if (File.Exists(LocalPath))
        {
            var previous = Read(LocalPath);
            Atomic(LocalPath + ".bak", previous);
            KeepBackupHistory(previous);
        }
        Atomic(LocalPath, JsonSerializer.SerializeToUtf8Bytes(entries));
    }

    /// <summary>
    /// local.json.bak only holds the state before the last save, so an entry removed and followed by another edit was gone for good (issue 88).
    /// Every save that replaces a non-empty list also keeps a dated copy of the previous list; the newest 30 are kept.
    /// </summary>
    private void KeepBackupHistory(byte[] previous)
    {
        if (previous.Length == 0 || Encoding.UTF8.GetString(previous).Trim() is "" or "[]") return;
        var folder = Path.Combine(_root, "history");
        // More than one save may complete within a clock tick on fast filesystems.
        // Preserve each snapshot instead of replacing the preceding history entry.
        Atomic(Path.Combine(folder, "local-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json"), previous);
        foreach (var old in new DirectoryInfo(folder).GetFiles("local-*.json").OrderByDescending(file => file.Name, StringComparer.Ordinal).Skip(30))
            try { old.Delete(); } catch (IOException) { }
    }

    private static void Validate(WorldEntry e)
    {
        if (e is null || string.IsNullOrEmpty(e.Json) || string.IsNullOrEmpty(e.Kind)) throw new InvalidDataException("Incomplete world-data entry.");
        if (e.Json.Length > 32_768) throw new InvalidDataException("Entry too large.");
        var value = Js.Parse(e.Json);
        // Preserve upstream's printable-ASCII contract; conversion is never silent.
        using var doc = JsonDocument.Parse(e.Json);
        CheckText(doc.RootElement);
        if (e.Kind is "hangar_wps" or "hospitals_wps")
        {
            if (e.Removal || Js.Obj(value) is not { } obj) throw new InvalidDataException("Invalid waypoint.");
            var error = SharedData.CheckWaypoint(obj, e.Kind == "hangar_wps");
            if (error is not null) throw new InvalidDataException(error);
        }
        else
        {
            if (!DatabaseTypes.Contains(e.Kind)) throw new InvalidDataException("Unknown database type.");
            SharedData.AddDelta(new SharedData.Delta(), e.Kind,
                new() { [e.Removal ? "remove" : "add"] = new List<object> { value } }, "local", new());
        }
    }

    private static void CheckText(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String && WorldDb.Check("Text", e.GetString()).FirstOrDefault() is { } bad)
            throw new InvalidDataException(bad.Describe());
        if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) CheckText(x);
        if (e.ValueKind == JsonValueKind.Object) foreach (var x in e.EnumerateObject()) CheckText(x.Value);
    }

    public string ShareText()
    {
        var entries = Entries();
        foreach (var e in entries) Validate(e);
        var wp = new Dictionary<string, object>();
        foreach (var kind in new[] { "hangar_wps", "hospitals_wps" }) wp[kind] = entries.Where(e => e.Kind == kind).Select(e => Js.Parse(e.Json)).ToList();
        var db = new Dictionary<string, object>();
        foreach (var kind in DatabaseTypes) db[kind] = LocalDelta(entries, kind);
        return "World data contribution\n\nlocal-waypoints.json\n```json\n" + Js.Pretty(wp) + "\n```\n\nlocal-db.json\n```json\n" + Js.Pretty(db) + "\n```";
    }

    private static Dictionary<string, object> LocalDelta(IEnumerable<WorldEntry> entries, string kind) => new()
    {
        ["add"] = entries.Where(e => e.Kind == kind && !e.Removal).Select(e => Js.Parse(e.Json)).ToList(),
        ["remove"] = entries.Where(e => e.Kind == kind && e.Removal).Select(e => Js.Parse(e.Json)).ToList()
    };

    // A single checked envelope prevents mixing files from different published revisions.
    private sealed record Published(string Manifest, Dictionary<string, string> Files);
    private static string Normalize(string s) => s.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string TextHash(string text) => Hash(Encoding.UTF8.GetBytes(Normalize(text)));
    private sealed record PublishedFile(string Sha256, long Bytes);

    private static void RequireObject(JsonElement element, string description)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid object in " + description + ".");
        RejectDuplicateFields(element);
    }

    private static void RejectDuplicateFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate shared-data field: " + property.Name);
                RejectDuplicateFields(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicateFields(item);
    }

    private static Dictionary<string, PublishedFile> ManifestFiles(JsonElement manifest, out int revision)
    {
        RequireObject(manifest, "shared-data manifest");
        if (!manifest.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaValue) || schemaValue != 1 ||
            !manifest.TryGetProperty("revision", out var rev) || rev.ValueKind != JsonValueKind.Number || !rev.TryGetInt32(out revision) || revision < 1 ||
            !manifest.TryGetProperty("files", out var files)) throw new InvalidDataException("Incomplete or unsupported shared-data manifest.");
        RequireObject(files, "manifest files");
        var result = new Dictionary<string, PublishedFile>(StringComparer.Ordinal);
        foreach (var file in files.EnumerateObject())
        {
            if (!(file.Name == "waypoints.json" || DatabaseTypes.Any(t => file.Name == "db/" + t + ".json")))
                throw new InvalidDataException("Unexpected shared-data file: " + file.Name);
            RequireObject(file.Value, "manifest file " + file.Name);
            if (!file.Value.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                hash.GetString() is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit) ||
                !file.Value.TryGetProperty("bytes", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes < 0 || bytes > MaxBytes)
                throw new InvalidDataException("Invalid digest or size for " + file.Name);
            result.Add(file.Name, new(digest, bytes));
        }
        if (!result.ContainsKey("waypoints.json")) throw new InvalidDataException("Shared-data manifest has no waypoint table.");
        return result;
    }

    private static void ValidatePublishedDelta(JsonElement delta, string kind)
    {
        RequireObject(delta, "database delta " + kind);
        foreach (var field in delta.EnumerateObject())
        {
            if (field.Name is not ("add" or "remove") || field.Value.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Database delta add/remove fields must be arrays.");
            foreach (var record in field.Value.EnumerateArray())
            {
                if (field.Name == "remove")
                {
                    RequireObject(record, "database removal");
                    if (record.TryGetProperty("name", out var name) && name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        throw new InvalidDataException("Database removal name must be text.");
                }
                Validate(new(kind, field.Name == "remove", record.GetRawText(), "published"));
            }
        }
    }

    private static int ValidatePublished(Published p)
    {
        if (string.IsNullOrEmpty(p.Manifest) || p.Files is null) throw new InvalidDataException("Incomplete shared-data cache.");
        using var manifest = JsonDocument.Parse(p.Manifest);
        var expected = ManifestFiles(manifest.RootElement, out var revision);
        var total = 0;
        foreach (var (name, identity) in expected)
        {
            if (!p.Files.TryGetValue(name, out var text) || text is null || !TextHash(text).Equals(identity.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Shared-data digest mismatch: " + name);
            if (Encoding.UTF8.GetByteCount(Normalize(text)) != identity.Bytes) throw new InvalidDataException("Shared-data size mismatch: " + name);
            using var parsed = JsonDocument.Parse(text);
            total = checked(total + Encoding.UTF8.GetByteCount(text));
            if (total > MaxBytes / 2) throw new InvalidDataException("Shared-data revision too large.");
            if (name == "waypoints.json")
            {
                RequireObject(parsed.RootElement, "waypoint table");
                foreach (var kind in new[] { "hangar_wps", "hospitals_wps" })
                {
                    if (!parsed.RootElement.TryGetProperty(kind, out var rows) || rows.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Missing or invalid waypoint array: " + kind);
                    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in rows.EnumerateArray())
                    {
                        Validate(new(kind, false, r.GetRawText(), ""));
                        if (!ids.Add(r.GetProperty("id").GetString()!)) throw new InvalidDataException("Duplicate published waypoint ID.");
                    }
                }
            }
            else
            {
                ValidatePublishedDelta(parsed.RootElement, Path.GetFileNameWithoutExtension(name));
            }
        }
        if (p.Files.Count != expected.Count) throw new InvalidDataException("Incomplete shared-data revision.");
        return revision;
    }

    private Published? Cached()
    {
        if (!File.Exists(CachePath)) return null;
        var p = JsonSerializer.Deserialize<Published>(Read(CachePath)) ?? throw new InvalidDataException("Invalid cache.");
        ValidatePublished(p);
        return p;
    }

    private async Task<Published> DownloadAsync(CancellationToken token)
    {
        using var owned = _http is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) } : null;
        var client = _http ?? owned!;
        async Task<string> Get(string name)
        {
            using var response = await client.GetAsync(Repository + name, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxBytes) throw new InvalidDataException("Shared-data download too large.");
            await using var stream = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
            using var bytes = new MemoryStream();
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (bytes.Length + count > MaxBytes) throw new InvalidDataException("Shared-data download too large.");
                bytes.Write(buffer, 0, count);
            }
            return Normalize(new UTF8Encoding(false, true).GetString(bytes.ToArray()));
        }
        var manifest = await Get("manifest.json").ConfigureAwait(false);
        using var doc = JsonDocument.Parse(manifest);
        var files = new Dictionary<string, string>();
        foreach (var name in ManifestFiles(doc.RootElement, out _).Keys)
        {
            files.Add(name, await Get(name).ConfigureAwait(false));
        }
        var result = new Published(manifest, files);
        ValidatePublished(result);
        return result;
    }

    public async Task<WorldSyncResult> SyncAsync(string work, bool download, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Guard(work);
            if (!Directory.Exists(work) || !Path.GetFileName(Path.TrimEndingDirectorySeparator(work)).Equals("work", StringComparison.OrdinalIgnoreCase)) throw new IOException("Select an existing H145 mission work folder.");
            Published? published = null;
            var fallback = false;
            if (download)
            {
                try { published = await DownloadAsync(token).ConfigureAwait(false); }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException) && !token.IsCancellationRequested)
                { published = Cached(); if (published is null) throw; fallback = true; }
                token.ThrowIfCancellationRequested();
                if (!fallback) Atomic(CachePath, JsonSerializer.SerializeToUtf8Bytes(published));
            }
            else published = Cached();
            var revision = published is null ? 0 : ValidatePublished(published);
            var remote = published is null ? new Dictionary<string, object>() : Js.Obj(Js.Parse(published.Files["waypoints.json"]));
            var entries = Entries();
            foreach (var e in entries) Validate(e);
            var table = new Dictionary<string, object> { ["version"] = revision };
            foreach (var kind in new[] { "hangar_wps", "hospitals_wps" })
            {
                var records = entries.Where(e => e.Kind == kind).Select(e => Js.Obj(Js.Parse(e.Json))).ToList();
                var ids = records.Select(r => Js.Str(r, "id")).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (remote.TryGetValue(kind, out var list) && list is IList items)
                foreach (var item in items)
                {
                    var r = Js.Obj(item);
                    var error = r is null ? "Invalid published waypoint." : SharedData.CheckWaypoint(r, kind == "hangar_wps");
                    if (error is not null) throw new InvalidDataException(error);
                    if (ids.Add(Js.Str(r!, "id"))) records.Add(r!);
                }
                table[kind] = records;
            }
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(work, TableName);
            var bytes = Encoding.UTF8.GetBytes(Js.Pretty(table) + "\n");
            var counter = ReadCounter();
            if (!File.Exists(path) || !Read(path).AsSpan().SequenceEqual(bytes))
            {
                // Persist a new counter before replacing the table: an interrupted write can be retried.
                counter = checked(counter + 1);
                if (File.Exists(path)) Atomic(Path.Combine(_root, "waypoint-table.bak"), Read(path));
                Atomic(CounterPath, JsonSerializer.SerializeToUtf8Bytes(counter));
                Atomic(path, bytes);
            }
            return new(revision, counter, fallback, ((IList)table["hangar_wps"]).Count, ((IList)table["hospitals_wps"]).Count);
        }
        finally { Gate.Release(); }
    }

    private sealed record DatabaseState(string Original, string OriginalHash, string PatchedHash);
    public WorldDatabasePlan Plan(string community, bool restore)
    {
        if (HasPendingRecovery(_root)) RecoverPending(community);
        return PlanCore(community, restore);
    }

    private WorldDatabasePlan PlanCore(string community, bool restore, IReadOnlyDictionary<string, string>? previewPackages = null)
    {
        _ensureClosed();
        _ = Paths.CommunityPackagePaths.Community(community);
        if (!Directory.Exists(community)) throw new DirectoryNotFoundException(community);
        if (_root.Equals(Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase) || _root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(community)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("World-data storage must be outside the Community folder.");
        var recoveryRoot = Path.Combine(_root, "recovery");
        Guard(recoveryRoot);
        if (HasPendingRecovery(_root)) throw new IOException("Database recovery is pending; no new mutation is allowed: " + recoveryRoot);
        var previous = File.Exists(StatePath) ? Encoding.UTF8.GetString(Read(StatePath)) : "{}";
        var state = JsonSerializer.Deserialize<Dictionary<string, DatabaseState>>(previous)!;
        var published = restore ? null : Cached();
        var local = restore ? [] : Entries();
        foreach (var e in local) Validate(e);
        var changes = new List<WorldFileChange>();
        var physicalPackages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Discover system folders only inside the two explicitly supported H145 packages.
        foreach (var (directory, binding) in DatabaseDirectories(community, previewPackages))
        foreach (var kind in DatabaseTypes)
        {
            var path = Path.GetFullPath(Path.Combine(directory, kind + ".json"));
            var parts = Path.GetRelativePath(community, path).Split(Path.DirectorySeparatorChar, 2);
            var physical = binding.File(parts[1]);
            if (!File.Exists(physical)) continue;
            physicalPackages[parts[0]] = binding.PhysicalPath;
            var current = Read(physical);
            var hash = Hash(current);
            state.TryGetValue(path, out var old);
            var baseline = old is not null && old.PatchedHash == hash ? Convert.FromBase64String(old.Original) : current;
            if (old is not null && old.PatchedHash == hash && Hash(baseline) != old.OriginalHash)
                throw new InvalidDataException("The original database backup is damaged: " + path);
            if (restore)
            {
                if (old is not null && old.PatchedHash != hash) throw new IOException("Database changed outside Companion; refusing to restore: " + path);
                if (old is not null) { changes.Add(new(path, current, baseline)); state.Remove(path); }
                continue;
            }
            var delta = new SharedData.Delta();
            if (published?.Files.TryGetValue("db/" + kind + ".json", out var patch) == true) SharedData.AddDelta(delta, kind, Js.Obj(Js.Parse(patch)), "published", new());
            SharedData.AddDelta(delta, kind, LocalDelta(local, kind), "local", new());
            if (delta.Empty)
            {
                if (old is not null && hash == old.PatchedHash) changes.Add(new(path, current, baseline));
                state.Remove(path);
                continue;
            }
            var result = SharedData.ApplyDelta(SharedData.ParseRecords(baseline), delta, out _, out _);
            var after = Encoding.UTF8.GetBytes(Js.Records(result));
            if (current.AsSpan().SequenceEqual(after)) continue;
            changes.Add(new(path, current, after));
            state[path] = new(Convert.ToBase64String(baseline), Hash(baseline), Hash(after));
        }
        var stateJson = JsonSerializer.Serialize(state);
        if (Encoding.UTF8.GetByteCount(stateJson) > MaxBytes) throw new IOException("Database backup state exceeds the supported size; nothing was changed.");
        return new(Path.GetFullPath(community), changes, stateJson, previous, restore) { PhysicalPackages = physicalPackages };
    }

    private static IEnumerable<(string Directory, Paths.PackageDirectory Package)> DatabaseDirectories(string community,
        IReadOnlyDictionary<string, string>? previewPackages)
    {
        foreach (var package in new[] { "hpg-airbus-h145", "hpg-airbus-h145-ap" })
        {
            if (!Directory.Exists(Path.Combine(community, package))) continue;
            var binding = Paths.CommunityPackagePaths.Package(community, package);
            if (previewPackages is not null && previewPackages.TryGetValue(package, out var previous))
                PackagePathException.RequireSameTarget(binding.LogicalPath, previous, binding.PhysicalPath);
            var ui = binding.File("html_ui");
            if (!Directory.Exists(ui)) continue;
            var count = 0;
            foreach (var system in Directory.EnumerateDirectories(ui).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (++count > 128) throw new InvalidDataException("Too many H145 system folders.");
                var relative = Path.Combine("html_ui", Path.GetFileName(system), "db");
                var db = binding.File(relative);
                if (Directory.Exists(db)) yield return (Path.Combine(community, package, relative), binding);
            }
        }
    }

    public async Task ApplyAsync(WorldDatabasePlan plan, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var lease = AcquireWorldOperation();
            RecoverCore(plan.Community);
            _ensureClosed();
            // Re-plan under the gate; UI previews are not write authority for changed data.
            var fresh = PlanCore(plan.Community, plan.Restore, plan.PhysicalPackages);
            if (fresh.PhysicalPackages.Count != plan.PhysicalPackages.Count || fresh.PhysicalPackages.Any(p => !plan.PhysicalPackages.TryGetValue(p.Key, out var value) || !p.Value.Equals(value, StringComparison.OrdinalIgnoreCase)) ||
                fresh.StateJson != plan.StateJson || fresh.PreviousState != plan.PreviousState || fresh.Changes.Count != plan.Changes.Count ||
                fresh.Changes.Zip(plan.Changes).Any(p => p.First.Path != p.Second.Path || !p.First.Before.AsSpan().SequenceEqual(p.Second.Before) || !p.First.After.AsSpan().SequenceEqual(p.Second.After)))
                throw new IOException("World data changed after preview. Review the operation again.");
            if (plan.Changes.Count == 0) return;
            var files = fresh.Changes.ToList();
            var layouts = files.Select(f => Directory.GetParent(Directory.GetParent(Directory.GetParent(Path.GetDirectoryName(f.Path)!)!.FullName)!.FullName)!.FullName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(p => Path.Combine(p, "layout.json")).ToArray();
            var transaction = NewWorldTransaction(fresh.Community, out var paths);
            void Available() { token.ThrowIfCancellationRequested(); _ensureClosed(); token.ThrowIfCancellationRequested(); }
            try
            {
                foreach (var pin in fresh.PhysicalPackages)
                    PackagePathException.RequireSameTarget(Path.Combine(fresh.Community, pin.Key), pin.Value, paths.Resolve(pin.Key, true));
                foreach (var file in files) transaction.Capture(WorldKey(fresh.Community, file.Path));
                foreach (var layout in layouts)
                {
                    transaction.Capture(WorldKey(fresh.Community, layout));
                    transaction.Capture(WorldKey(fresh.Community, Path.Combine(Path.GetDirectoryName(layout)!, "manifest.json")));
                }
                transaction.Capture("data/database-state.json");
                foreach (var f in files)
                {
                    Available();
                    if (!Read(paths.Resolve(WorldKey(fresh.Community, f.Path)[10..], false)).AsSpan().SequenceEqual(f.Before)) throw new IOException("Database changed during commit: " + f.Path);
                    transaction.WriteBytes(WorldKey(fresh.Community, f.Path), f.After, Available);
                }
                foreach (var layout in layouts)
                {
                    Available();
                    var physicalLayout = paths.Resolve(WorldKey(fresh.Community, layout)[10..], false);
                    var metadata = InstallerEngine.GenerateLayoutMetadata(physicalLayout);
                    transaction.WriteBytes(WorldKey(fresh.Community, layout), metadata.Layout, Available);
                    if (metadata.Manifest is not null)
                        transaction.WriteBytes(WorldKey(fresh.Community, Path.Combine(Path.GetDirectoryName(layout)!, "manifest.json")), metadata.Manifest, Available);
                    if (!InstallerEngine.TryValidateGeneratedLayout(physicalLayout, out var reason)) throw new IOException("World-data layout validation failed: " + reason);
                }
                Available(); transaction.WriteBytes("data/database-state.json", Encoding.UTF8.GetBytes(fresh.StateJson), Available);
                transaction.Commit(Available);
            }
            catch (Exception failure)
            {
                try { transaction.Restore(_ensureClosed); }
                catch (Exception recovery) { throw new AggregateException("Database recovery is pending; originals retained at " + transaction.DirectoryPath, failure, recovery); }
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    private static byte[] Read(string path)
    {
        Guard(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaxBytes) throw new InvalidDataException("World-data file exceeds the size limit.");
        using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
    }

    internal static void Guard(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked world-data paths are not allowed.");
        for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
        {
            // The LocalState/LocalCache folder of a Store (MSIX) app is itself a redirect: it is how MSFS keeps its work folder, not a link made to escape the folder.
            // Rejecting it made every write into a Store simulator's work folder fail.
            if (d.Name is "LocalState" or "LocalCache" && d.Parent?.Parent?.Name == "Packages") break;
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked world-data paths are not allowed.");
        }
    }

    private static void Atomic(string path, byte[] bytes)
    {
        Guard(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
            Guard(path); File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void EnsureSimulatorClosed()
    {
        if (Companion.SimulatorProcess.IsRunning()) throw new IOException("Close Microsoft Flight Simulator before modifying offline databases.");
    }
}
