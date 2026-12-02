using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

internal sealed record SoundXmlPatchPlan(IReadOnlyList<SoundXmlPatchFile> Files, IReadOnlyList<string> MissingDonors, int AddedEntries);

/// <summary>Read-only planning; donor provenance and creator installation must be verified by the caller.</summary>
internal static class SoundXmlPatchPlanner
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static SoundXmlPatchPlan Build(IReadOnlyList<SoundXmlTarget> targets, string donor,
        IReadOnlyCollection<string> creators, DateTime modifiedUtc, CancellationToken token)
    {
        var patches = new List<SoundXmlPatchFile>();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var layouts = new Dictionary<string, (byte[] Original, JsonObject Json, string LogicalPath)>(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        if (modifiedUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("Patch time must be UTC.", nameof(modifiedUtc));
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (!target.StillAuthorizes(target.SoundFile) || !target.StillAuthorizes(target.LayoutFile))
                throw new IOException("Sound package location changed since discovery.");
            var original = ReadBounded(target.SoundFile);
            var (text, encoding, preamble) = Decode(original);
            if (SoundXmlEntryMerge.IsEmptyPlaceholder(text)) continue;
            var merge = SoundXmlEntryMerge.Merge(text, donor, creators);
            missing.UnionWith(merge.MissingDonors);
            if (merge.Added == 0) continue;
            var content = preamble.Concat(encoding.GetBytes(merge.Xml)).ToArray();
            var logicalRoot = Path.Combine(target.Community, target.PackageName);
            var relative = Path.GetRelativePath(target.PhysicalPackage, target.SoundFile).Replace('\\', '/');
            patches.Add(new(target.SoundFile, SoundXmlPatchTransaction.Hash(original), content, modifiedUtc, Path.Combine(logicalRoot, relative)));
            added += merge.Added;
            if (!layouts.TryGetValue(target.LayoutFile, out var layout))
            {
                var bytes = ReadBounded(target.LayoutFile);
                var json = JsonNode.Parse(Decode(bytes).Text) as JsonObject ?? throw new InvalidDataException("Invalid package layout.");
                layout = (bytes, json, Path.Combine(logicalRoot, "layout.json"));
                layouts.Add(target.LayoutFile, layout);
            }
            var entries = layout.Json["content"] as JsonArray ?? throw new InvalidDataException("Package layout has no content array.");
            var matches = entries.OfType<JsonObject>().Where(e =>
                string.Equals(e["path"]?.GetValue<string>()?.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new InvalidDataException("Duplicate sound entry in package layout: " + relative);
            var entry = matches.SingleOrDefault();
            if (entry is null) { entry = new JsonObject { ["path"] = relative }; entries.Add(entry); }
            entry["size"] = content.LongLength;
            entry["date"] = modifiedUtc.ToFileTimeUtc();
        }
        if (missing.Count > 0) return new([], missing.Order(StringComparer.Ordinal).ToArray(), 0);
        foreach (var (file, layout) in layouts)
            patches.Add(new(file, SoundXmlPatchTransaction.Hash(layout.Original), JsonSerializer.SerializeToUtf8Bytes(layout.Json, JsonOptions), LogicalPath: layout.LogicalPath));
        return new(patches, [], added);
    }

    private static byte[] ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 8 * 1024 * 1024) throw new IOException("Sound/layout file exceeds supported size: " + path);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static (string Text, Encoding Encoding, byte[] Preamble) Decode(byte[] bytes)
    {
        Encoding encoding = new UTF8Encoding(false, true);
        var skip = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) skip = 3;
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = new UnicodeEncoding(false, false, true); skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = new UnicodeEncoding(true, false, true); skip = 2; }
        return (encoding.GetString(bytes, skip, bytes.Length - skip), encoding, bytes[..skip]);
    }
}
