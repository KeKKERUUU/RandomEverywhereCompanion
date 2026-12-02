using System.Xml;
using System.Xml.Linq;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

internal sealed record SoundXmlMergeResult(string Xml, int Added, IReadOnlyList<string> MissingDonors);

/// <summary>Pure add-only merge. Donor provenance and installed creator discovery belong to the caller.</summary>
internal static class SoundXmlEntryMerge
{
    private static readonly string[] Creators = ["ANDREW", "KEKKERU", "KEKRADIO", "ITALIAN", "DUSTIN"];
    private static XmlReader Reader(string xml) => XmlReader.Create(new StringReader(xml), new XmlReaderSettings
    { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });

    private static XElement Section(string xml)
    {
        using var reader = Reader(xml);
        var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (doc.Root?.Name != "SoundInfo") throw new InvalidDataException("Unsupported sound XML root.");
        var sections = doc.Root.Elements("SimVarSounds").ToArray();
        if (sections.Length != 1) throw new InvalidDataException("Sound XML must have one SimVarSounds section.");
        return sections[0];
    }

    /// <summary>True for the empty placeholder <c>&lt;SoundInfo/&gt;</c> that spawned objects (cars, people, tents) carry: it has no sounds to receive entries and is left alone.</summary>
    internal static bool IsEmptyPlaceholder(string xml)
    {
        using var reader = Reader(xml);
        var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        return doc.Root?.Name == "SoundInfo" && !doc.Root.Elements("SimVarSounds").Any();
    }

    internal static SoundXmlMergeResult Merge(string target, string donor, IReadOnlyCollection<string> installedCreators)
    {
        if (installedCreators.Any(c => !Creators.Contains(c, StringComparer.Ordinal)))
            throw new InvalidDataException("Unknown voice creator.");
        var targetSection = Section(target);
        var source = Section(donor);
        var existing = targetSection.Elements("Sound").Select(s => (string?)s.Attribute("LocalVar"))
            .Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = new List<XElement>();
        var missing = new List<string>();
        foreach (var creator in installedCreators.Distinct(StringComparer.Ordinal))
        {
            var entries = source.Elements("Sound").Where(s =>
                ((string?)s.Attribute("LocalVar"))?.Contains(creator, StringComparison.Ordinal) == true &&
                (string?)s.Attribute("WwiseEvent") == "custom_misc_sound_01").ToArray();
            if (entries.Length == 0) { missing.Add(creator); continue; }
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var key = (string)entry.Attribute("LocalVar")!;
                var filename = (string?)entry.Attribute("FileName");
                if (!keys.Add(key) || string.IsNullOrWhiteSpace(filename) ||
                    filename.IndexOfAny(['/', '\\', ':']) >= 0 || filename.Contains("..", StringComparison.Ordinal))
                    throw new InvalidDataException("Ambiguous or invalid donor entry: " + key);
                if (!existing.Contains(key)) additions.Add(entry);
            }
        }
        // Do not produce a partial patch when any installed creator lacks a donor.
        if (missing.Count > 0 || additions.Count == 0) return new(target, 0, missing);
        var insertion = string.Join(target.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n",
            additions.Select(e => e.ToString(SaveOptions.DisableFormatting)));
        using var scan = Reader(target);
        while (scan.Read())
        {
            if (scan.Depth != 1 || scan.Name != "SimVarSounds") continue;
            if (scan.NodeType != XmlNodeType.EndElement && !(scan.NodeType == XmlNodeType.Element && scan.IsEmptyElement)) continue;
            var info = (IXmlLineInfo)scan;
            var offset = 0;
            for (var line = 1; line < info.LineNumber; line++)
            {
                while (offset < target.Length && target[offset] is not ('\r' or '\n')) offset++;
                if (offset < target.Length && target[offset++] == '\r' && offset < target.Length && target[offset] == '\n') offset++;
            }
            offset += info.LinePosition - 1;
            var start = target.LastIndexOf('<', offset);
            string result;
            if (scan.IsEmptyElement)
            {
                // Find the actual terminator, not a '>' inside an attribute value.
                var quote = '\0';
                var end = start;
                for (; end < target.Length; end++)
                {
                    var ch = target[end];
                    if (quote != '\0') { if (ch == quote) quote = '\0'; }
                    else if (ch is '\'' or '"') quote = ch;
                    else if (ch == '>') break;
                }
                result = target[..(end - 1)] + ">" + insertion + "</SimVarSounds>" + target[(end + 1)..];
            }
            else result = target.Insert(start, insertion);
            _ = Section(result);
            return new(result, additions.Count, []);
        }
        throw new InvalidDataException("Cannot locate the sound XML insertion point.");
    }
}
