using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Recovery;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record MapTileFile(string Package, string RelativePath, string FullPath);
public sealed record MapTileResult(int Files, int Packages, string? BackupDirectory);

/// <summary>Scoped transformation of recognized HPG tile-source objects; retains Andrew's endpoint choice.</summary>
public static partial class MapTilePatchService
{
    public const string OldStreetUrl = "https://{a-c}.tile.openstreetmap.org/{z}/{x}/{y}.png";
    public const string OldTopoUrl = "https://{a-c}.tile.opentopomap.org/{z}/{x}/{y}.png";
    public const string NewStreetUrl = "https://mt.google.com/vt/lyrs=m&x={x}&y={y}&z={z}&hl=en.jpeg";
    public const string NewTopoUrl = "https://mt.google.com/vt/lyrs=p&x={x}&y={y}&z={z}&hl=en.jpeg";
    public const string NewAttribution = "&copy; Google Inc";
    private static readonly string[] SimulatorProcesses = ["FlightSimulator", "FlightSimulator2024", "MicrosoftFlightSimulator"];
    private static readonly string[] PackageNames = ["hpg-airbus-h145", "hpg-airbus-h145-ap", "hpg-airbus-h160", "hpg-airbus-h160-ap"];
    private static readonly string[] FileNames = ["DMAP.json", "NAVD.json", "MissionApp.json", "MapsApp.json"];
    internal static bool IsBackupTarget(string relative)
    {
        var parts = relative.Split('/');
        return PackageNames.Contains(parts[0], StringComparer.OrdinalIgnoreCase) &&
            (parts.Length == 2 && parts[1] is "layout.json" or "manifest.json" ||
             parts.Length >= 3 && parts[1] == "html_ui" && FileNames.Contains(parts[^1], StringComparer.OrdinalIgnoreCase));
    }
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumPlanBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool SimulatorRunning() => SimulatorProcess.IsRunning();

    public static IReadOnlyList<MapTileFile> Find(string community)
    {
        if (!Directory.Exists(community)) return [];
        _ = Paths.CommunityPackagePaths.Community(community);
        var result = new List<MapTileFile>();
        foreach (var name in PackageNames)
        {
            var logical = Path.Combine(community, name);
            if (!Directory.Exists(logical)) continue;
            var binding = Paths.CommunityPackagePaths.Package(community, name);
            var package = binding.PhysicalPath;
            var ui = Path.Combine(package, "html_ui");
            if (!Directory.Exists(ui)) continue;
            var pending = new Queue<(string Path, int Depth)>(); pending.Enqueue((ui, 0));
            while (pending.TryDequeue(out var item))
            {
                if (item.Depth > 64) throw new IOException("Map directory nesting exceeds the supported scope.");
                _ = binding.File(Path.GetRelativePath(package, item.Path));
                foreach (var entry in new DirectoryInfo(item.Path).EnumerateFileSystemInfos())
                {
                    if (entry is DirectoryInfo)
                    {
                        _ = binding.File(Path.GetRelativePath(package, entry.FullName));
                        pending.Enqueue((entry.FullName, item.Depth + 1)); continue;
                    }
                    if (!FileNames.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    _ = binding.File(Path.GetRelativePath(package, entry.FullName));
                    var text = Decode(ReadMap(entry.FullName));
                    if (Patch(text) == text) continue;
                    result.Add(new(name, Path.GetRelativePath(package, entry.FullName), entry.FullName));
                    if (result.Count > 256) throw new IOException("Too many map files for one repair.");
                }
            }
        }
        return result;
    }

    private sealed record TextEdit(int Offset, int Length, byte[] Replacement);
    private sealed class ObjectFields
    { internal Dictionary<string, JsonField> Fields { get; } = new(StringComparer.Ordinal); }
    private sealed record JsonField(JsonTokenType Type, string? Value, int Start, int Length);

    /// <summary>Token offsets preserve all bytes except exact source URLs and their sibling attribution.</summary>
    public static string Patch(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaximumFileBytes) throw new InvalidDataException("Map JSON exceeds the supported size.");
        var stack = new Stack<ObjectFields?>();
        var edits = new List<TextEdit>();
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 128 });
        string? property = null;
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        if (stack.Count > 0 && stack.Peek() is { } outer && property is not null)
                            AddField(outer, property, new(reader.TokenType, null, 0, 0));
                        property = null;
                        stack.Push(reader.TokenType == JsonTokenType.StartObject ? new ObjectFields() : null);
                        break;
                    case JsonTokenType.EndObject:
                        var obj = stack.Pop()!;
                        if (obj.Fields.TryGetValue("url", out var url) && url.Type == JsonTokenType.String &&
                            url.Value is OldStreetUrl or OldTopoUrl)
                        {
                            if (!obj.Fields.TryGetValue("attributions", out var attribution) || attribution.Type != JsonTokenType.String)
                                throw new InvalidDataException("A recognized map source has no supported attribution field.");
                            edits.Add(new(url.Start, url.Length, Quote(url.Value == OldStreetUrl ? NewStreetUrl : NewTopoUrl)));
                            edits.Add(new(attribution.Start, attribution.Length, Quote(NewAttribution)));
                        }
                        property = null; break;
                    case JsonTokenType.EndArray: stack.Pop(); property = null; break;
                    case JsonTokenType.PropertyName: property = reader.GetString(); break;
                    default:
                        if (stack.Count > 0 && stack.Peek() is { } current && property is not null)
                            AddField(current, property, new(reader.TokenType, reader.TokenType == JsonTokenType.String ? reader.GetString() : null,
                                checked((int)reader.TokenStartIndex), checked((int)(reader.BytesConsumed - reader.TokenStartIndex))));
                        property = null; break;
                }
            }
            if (stack.Count != 0 || string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Incomplete map JSON.");
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid map JSON; no map files were changed.", error); }
        if (edits.Count == 0) return text;
        using var output = new MemoryStream();
        var previous = 0;
        foreach (var edit in edits.OrderBy(edit => edit.Offset))
        {
            output.Write(bytes, previous, edit.Offset - previous);
            output.Write(edit.Replacement); previous = edit.Offset + edit.Length;
        }
        output.Write(bytes, previous, bytes.Length - previous);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static void AddField(ObjectFields obj, string name, JsonField field)
    { if (!obj.Fields.TryAdd(name, field)) throw new InvalidDataException("Duplicate map JSON property: " + name); }
    private static byte[] Quote(string value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
    private static byte[] ReadMap(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaximumFileBytes) throw new IOException("Map file exceeds the supported size: " + path);
        using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
    }
    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes, HasBom(bytes) ? 3 : 0, bytes.Length - (HasBom(bytes) ? 3 : 0)); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Map JSON must be valid UTF-8; the original was preserved.", error); }
    }
    private static bool HasBom(byte[] bytes) => bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
}
