using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>One mapping file written next to a pack's <c>sound.xml</c>.</summary>
public sealed record GeneratedSoundMapping(string File, string Creator, int Sounds, int MissingSounds, bool Repaired = false);

/// <summary>What a run did: the files created and how many installed packs already had their own mapping.</summary>
public sealed record SoundMappingReport(IReadOnlyList<GeneratedSoundMapping> Created, int AlreadyMapped, int SoundFolders)
{
    public int TotalSounds => Created.Sum(item => item.Sounds);
}

/// <summary>
/// Builds the <c>SoundMappings.xml</c> that the application plays (one mission variable per recording) from the <c>sound.xml</c>
/// the simulator reads. The mission answers to <c>APP</c> variables while <c>sound.xml</c> carries the creator's token
/// (<c>CPLANDREW1</c>, <c>PAX1KEKKERUT3</c>), so the token is replaced by <c>APP</c>; the rule reproduces the Andrew pack's own file.
/// A pack is only mapped when its recordings are present. A valid mapping is never overwritten; an empty or malformed one is set aside
/// (<c>.invalid-&lt;time&gt;.bak</c> next to it) and written again (issue 104).
/// </summary>
public static class SoundMappingGenerator
{
    // The creators that ship recordings for the mission; the token is the one used inside the sound.xml variables.
    private static readonly string[] Creators = ["ANDREW", "KEKKERU", "KEKRADIO", "ITALIAN", "DUSTIN"];
    private static readonly string[] AudioExtensions = [".wav", ".mp3"];
    private const string Event = "custom_misc_sound_01";

    /// <param name="dryRun">Only report the mappings that would be written (the packs installed without a mapping).</param>
    /// <param name="only">Restricts the run to these creators (their <see cref="GeneratedSoundMapping.Creator"/> titles).</param>
    public static SoundMappingReport Generate(string community, bool dryRun = false, IReadOnlyCollection<string>? only = null)
    {
        var created = new List<GeneratedSoundMapping>();
        var alreadyMapped = 0;
        var folders = FindSoundFolders(community).ToArray();
        var audio = FindAudioFolders(community);
        var existingByFolder = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            // A sound.xml of some other aircraft package may be malformed (duplicate attributes); it must not hide the packs of the others.
            List<SoundEntry> sounds;
            try { sounds = ReadSounds(Path.Combine(folder, "sound.xml")); }
            catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException) { continue; }
            // The simulator merges the Sound folders of every package for the same aircraft: a voice pack ships its recordings in its own package.
            var candidates = audio.TryGetValue(Path.GetFileName(Path.GetDirectoryName(folder)!), out var found) ? found : [folder];
            foreach (var creator in Creators)
            {
                if (only is not null && !only.Contains(Title(creator), StringComparer.OrdinalIgnoreCase)) continue;
                var entries = sounds.Where(sound => sound.Variable.Contains(creator, StringComparison.Ordinal)).ToArray();
                if (entries.Length == 0) continue;
                var located = entries.Select(entry => (entry, files: entry.Files.Select(file => (file, folder: candidates.FirstOrDefault(candidate => Resolve(candidate, file) is not null))).Where(item => item.folder is not null).ToArray())).ToArray();
                var home = located.SelectMany(item => item.files).GroupBy(item => item.folder!, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count()).FirstOrDefault()?.Key;
                if (home is null) continue; // the recordings of this creator are not installed
                var mapped = located.Select(item => (item.entry, files: item.files.Where(file => file.folder!.Equals(home, StringComparison.OrdinalIgnoreCase)).Select(file => file.file).ToArray())).ToArray();
                var present = mapped.Where(item => item.files.Length > 0).ToArray();
                if (!existingByFolder.TryGetValue(home, out var existing)) existingByFolder[home] = existing = ReadExistingMappings(home);
                // Recordings that no mapping covers yet: a pack whose files are (almost) all mapped keeps its own mapping.
                var uncovered = present.Count(item => item.files.Any(file => !existing.Contains(file)));
                if (uncovered * 4 < present.Length) { alreadyMapped++; continue; }
                var shared = home.Equals(folder, StringComparison.OrdinalIgnoreCase);
                var name = shared && creator != "ANDREW" ? "SoundMappings." + Title(creator) + ".xml" : "SoundMappings.xml";
                var target = Path.Combine(home, name);
                var repairs = false;
                if (File.Exists(target))
                {
                    if (IsUsableMapping(target)) { alreadyMapped++; continue; }
                    repairs = true; // an empty or malformed file is not a mapping: the original is kept aside and the mapping is written again
                }
                var root = new XElement("SoundList", new XAttribute("category", Title(creator)));
                foreach (var (entry, files) in present)
                    root.Add(new XElement("Sound", new XAttribute("LocalVar", entry.Variable.Replace(creator, "APP", StringComparison.Ordinal)), new XAttribute("FileName", string.Join(",", files))));
                if (!dryRun)
                {
                    // Rechecked right before the write: the destination may have changed since discovery.
                    if (HasLinkBelowPackage(community, home)) continue;
                    if (repairs) File.Move(target, target + ".invalid-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak", true);
                    Save(root, target);
                }
                foreach (var (_, files) in present) existing.UnionWith(files);
                created.Add(new GeneratedSoundMapping(target, Title(creator), present.Length, mapped.Length - present.Length, repairs));
            }
        }
        return new SoundMappingReport(created, alreadyMapped, folders.Length);
    }

    // Every package's Sound folder of an aircraft (SimObjects/Airplanes/<aircraft>/Sound), keyed by the aircraft folder name.
    private static Dictionary<string, List<string>> FindAudioFolders(string community)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(community)) return result;
        foreach (var package in Directory.EnumerateDirectories(community))
        {
            var simObjects = Directory.EnumerateDirectories(package).FirstOrDefault(path => Path.GetFileName(path).Equals("SimObjects", StringComparison.OrdinalIgnoreCase));
            if (simObjects is not null && HasLinkBelowPackage(community, simObjects)) continue;
            var airplanes = simObjects is null ? null : Directory.EnumerateDirectories(simObjects).FirstOrDefault(path => Path.GetFileName(path).Equals("Airplanes", StringComparison.OrdinalIgnoreCase));
            if (airplanes is null || HasLinkBelowPackage(community, airplanes)) continue;
            foreach (var aircraft in Directory.EnumerateDirectories(airplanes))
            {
                if (HasLinkBelowPackage(community, aircraft)) continue;
                var sound = Directory.EnumerateDirectories(aircraft).FirstOrDefault(path => Path.GetFileName(path).Equals("Sound", StringComparison.OrdinalIgnoreCase));
                if (sound is null || HasLinkBelowPackage(community, sound)) continue;
                var key = Path.GetFileName(aircraft);
                if (!result.TryGetValue(key, out var list)) result[key] = list = [];
                list.Add(sound);
            }
        }
        return result;
    }

    private static string Title(string creator) => System.Text.RegularExpressions.Regex.IsMatch(creator, "^andrew+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant) ? "Basepack" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(creator.ToLowerInvariant());

    // The package folders of the Community folder hold their aircraft sounds at SimObjects/Airplanes/<aircraft>/Sound.
    private static IEnumerable<string> FindSoundFolders(string community)
    {
        if (!Directory.Exists(community)) yield break;
        foreach (var package in Directory.EnumerateDirectories(community))
        {
            var airplanes = Directory.EnumerateDirectories(package).FirstOrDefault(path => Path.GetFileName(path).Equals("SimObjects", StringComparison.OrdinalIgnoreCase));
            if (airplanes is not null && HasLinkBelowPackage(community, airplanes)) continue;
            airplanes = airplanes is null ? null : Directory.EnumerateDirectories(airplanes).FirstOrDefault(path => Path.GetFileName(path).Equals("Airplanes", StringComparison.OrdinalIgnoreCase));
            if (airplanes is null || HasLinkBelowPackage(community, airplanes)) continue;
            foreach (var aircraft in Directory.EnumerateDirectories(airplanes))
            {
                if (HasLinkBelowPackage(community, aircraft)) continue;
                var sound = Directory.EnumerateDirectories(aircraft).FirstOrDefault(path => Path.GetFileName(path).Equals("Sound", StringComparison.OrdinalIgnoreCase));
                if (sound is not null && !HasLinkBelowPackage(community, sound) && File.Exists(Path.Combine(sound, "sound.xml"))) yield return sound;
            }
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>The package folder itself may be a supported link (Addons Linker), but nothing below it may be: a link inside the package would send the write outside it.</summary>
    private static bool HasLinkBelowPackage(string community, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(community), Path.GetFullPath(path));
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return true;
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = Path.Combine(Path.GetFullPath(community), parts.Length > 0 ? parts[0] : string.Empty);
        for (var i = 1; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (Directory.Exists(current) || File.Exists(current) ? IsLink(current) : false) return true;
        }
        return false;
    }

    private sealed record SoundEntry(string Variable, string[] Files);

    private static List<SoundEntry> ReadSounds(string file)
    {
        var result = new List<SoundEntry>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(file, settings);
        foreach (var sound in XDocument.Load(reader).Descendants("Sound"))
        {
            if ((string?)sound.Attribute("WwiseEvent") != Event) continue;
            var variable = ((string?)sound.Attribute("LocalVar") ?? string.Empty).Trim();
            var files = ((string?)sound.Attribute("FileName") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (variable.Length > 0 && files.Length > 0) result.Add(new SoundEntry(variable, files));
        }
        return result;
    }

    // The recordings that some other SoundList in the folder already maps: a pack with a mapping is left alone.
    private static HashSet<string> ReadExistingMappings(string folder)
    {
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
        {
            if (Path.GetFileName(file).Equals("sound.xml", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
                using var reader = XmlReader.Create(file, settings);
                reader.MoveToContent();
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "SoundList") continue;
                foreach (var sound in XDocument.Load(reader).Descendants("Sound"))
                    // An entry without a LocalVar is ignored by the player, so it does not cover its recordings.
                    foreach (var name in ((string?)sound.Attribute("LocalVar") ?? string.Empty).Trim().Length == 0 ? Array.Empty<string>() :  ((string?)sound.Attribute("FileName") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) mapped.Add(name);
            }
            catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException) { }
        }
        return mapped;
    }

    /// <summary>A mapping the application can play: a SoundList that names at least one recording.</summary>
    private static bool IsUsableMapping(string file)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
            using var reader = XmlReader.Create(file, settings);
            var document = XDocument.Load(reader);
            return document.Root?.Name == "SoundList" && document.Root.Elements("Sound").Any(sound => ((string?)sound.Attribute("FileName") ?? string.Empty).Trim().Length > 0 && ((string?)sound.Attribute("LocalVar") ?? string.Empty).Trim().Length > 0);
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? Resolve(string folder, string name)
    {
        foreach (var extension in AudioExtensions)
        {
            var path = Path.Combine(folder, name + extension);
            if (File.Exists(path) && !IsLink(path)) return path;
        }
        return null;
    }

    private static void Save(XElement root, string target)
    {
        var temporary = target + ".tmp";
        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(temporary);
        File.Move(temporary, target);
    }
}
