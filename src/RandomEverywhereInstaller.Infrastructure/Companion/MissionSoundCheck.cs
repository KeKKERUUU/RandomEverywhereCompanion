using System.Xml.Linq;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>What the mission pack (Basepack) should hold in its Sound folder against what is there: the wav files SoundMappings.xml names.</summary>
public sealed record MissionSoundStatus(int Total, IReadOnlyList<string> Missing, string? SoundFolder, bool MappingValid = true)
{
    public bool Present => SoundFolder is not null;
    public bool Complete => Present && MappingValid && Total > 0 && Missing.Count == 0;
}

public static class MissionSoundCheck
{
    public const string PackFolder = "hpg-airbus-h145-z-andrew-mission-pack";

    public static MissionSoundStatus Inspect(string community)
    {
        if (!Directory.Exists(community)) return new(0, [], null);
        var pack = Path.Combine(community, PackFolder);
        if (!Directory.Exists(pack)) return new(0, [], null);
        pack = Paths.CommunityPackagePaths.Package(community, PackFolder).PhysicalPath;
        var sound = Path.Combine(pack, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
        RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(sound);
        var mappings = FindMapping(pack, sound);
        if (mappings is null) return new(0, [], sound, false);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
            using var input = new FileStream(mappings, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 4 * 1024 * 1024) return new(0, [], sound, false);
            using var reader = System.Xml.XmlReader.Create(input, settings);
            var document = XDocument.Load(reader);
            if (document.Root?.Name != "SoundList") return new(0, [], sound, false);
            foreach (var element in document.Root.Elements("Sound"))
                foreach (var part in ((string?)element.Attribute("FileName") ?? "").Split(','))
                {
                    var name = part.Trim();
                    if (name.Length == 0 || name.Contains("..", StringComparison.Ordinal) ||
                        name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.'))
                        return new(0, [], sound, false);
                    names.Add(name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? name : name + ".wav");
                }
        }
        catch (System.Xml.XmlException) { return new(0, [], sound, false); }
        var missing = new List<string>();
        foreach (var name in names.Order(StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(sound, name);
            RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(path);
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length == 0) missing.Add(name);
            }
            catch (FileNotFoundException) { missing.Add(name); }
            catch (DirectoryNotFoundException) { missing.Add(name); }
        }
        return new(names.Count, missing, sound, names.Count > 0);
    }

    private static string? FindMapping(string pack, string sound)
    {
        foreach (var candidate in new[] { Path.Combine(sound, "SoundMappings.xml"), Path.Combine(pack, "SoundMappings.xml") })
        {
            RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(candidate);
            if (File.Exists(candidate)) return candidate;
        }
        var pending = new Queue<(string Path, int Depth)>(); pending.Enqueue((pack, 0));
        string? found = null; var visited = 0;
        while (pending.TryDequeue(out var item))
        {
            if (item.Depth > 64 || ++visited > 10000) throw new IOException("Basepack mapping search exceeds the supported scope.");
            RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(item.Path);
            foreach (var entry in new DirectoryInfo(item.Path).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo) pending.Enqueue((entry.FullName, item.Depth + 1));
                else if (entry.Name.Equals("SoundMappings.xml", StringComparison.OrdinalIgnoreCase))
                {
                    RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(entry.FullName);
                    if (found is not null) throw new IOException("Several Basepack mappings were found; reinstall the original package.");
                    found = entry.FullName;
                }
            }
        }
        return found;
    }
}
