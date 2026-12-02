using System.Xml;
using System.Xml.Linq;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

internal sealed record SoundXmlDonor(string? Xml, IReadOnlyList<string> InstalledCreators, IReadOnlyList<string> Problems);

/// <summary>Uses the installed Andrew package as donor, never an arbitrary soundpack or remote download.</summary>
internal static class SoundXmlDonorDiscovery
{
    private const string AndrewPackage = "hpg-airbus-h145-z-andrew-mission-pack";
    private static readonly string[] Creators = ["ANDREW", "KEKKERU", "KEKRADIO", "ITALIAN", "DUSTIN"];
    private const string Redownload = "Re-download the Andrew mission/Basepack ZIP: a complete valid sound.xml donor is unavailable.";

    internal static SoundXmlDonor Inspect(string community, CancellationToken token)
    {
        var problems = new List<string>();
        var physicalCommunity = SoundXmlTargetDiscovery.ResolveCommunity(community);
        string donor;
        XElement section;
        try
        {
            var package = Paths.CommunityPackagePaths.Package(community, AndrewPackage).PhysicalPath;
            var file = Path.Combine(package, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound", "sound.xml");
            CompanionStoragePaths.RejectLinks(file);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 4 * 1024 * 1024) throw new IOException("Donor exceeds supported size.");
            using var text = new StreamReader(input, new System.Text.UTF8Encoding(false, true), true);
            donor = text.ReadToEnd();
            using var reader = XmlReader.Create(new StringReader(donor), new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
            var document = XDocument.Load(reader);
            if (document.Root?.Name != "SoundInfo") throw new InvalidDataException("Invalid donor root.");
            section = document.Root.Elements("SimVarSounds").Single();
            // Validate all creator entries, not just those selected later.
            var validation = SoundXmlEntryMerge.Merge("<SoundInfo><SimVarSounds/></SoundInfo>", donor, Creators);
            if (validation.MissingDonors.Count != 0) throw new InvalidDataException("Donor lacks creators: " + string.Join(", ", validation.MissingDonors));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or XmlException or InvalidOperationException or System.Text.DecoderFallbackException)
        { return new(null, [], [Redownload + " " + error.Message]); }

        var filesByCreator = Creators.ToDictionary(c => c, c => section.Elements("Sound")
            .Where(s => ((string?)s.Attribute("LocalVar"))?.Contains(c, StringComparison.Ordinal) == true && (string?)s.Attribute("WwiseEvent") == "custom_misc_sound_01")
            .SelectMany(s => ((string?)s.Attribute("FileName") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        // Shared alert clips cannot prove that a creator's voice pack is installed.
        var uniqueFiles = filesByCreator.ToDictionary(pair => pair.Key,
            pair => pair.Value.Where(name => filesByCreator.Count(other => other.Value.Contains(name)) == 1).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        var installed = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;
        foreach (var package in Directory.EnumerateDirectories(physicalCommunity))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var physical = Paths.CommunityPackagePaths.Package(community, Path.GetFileName(package)).PhysicalPath;
                var airplanes = Path.Combine(physical, "SimObjects", "Airplanes");
                CompanionStoragePaths.RejectLinks(airplanes);
                if (!Directory.Exists(airplanes)) continue;
                foreach (var aircraft in Directory.EnumerateDirectories(airplanes, "hpg-airbus-h145*"))
                {
                    var sound = Path.Combine(aircraft, "Sound");
                    CompanionStoragePaths.RejectLinks(sound);
                    if (!Directory.Exists(sound)) continue;
                    foreach (var audio in Directory.EnumerateFiles(sound))
                    {
                        token.ThrowIfCancellationRequested();
                        if (++scanned > 100000) throw new InvalidDataException("Sound inventory exceeds supported size.");
                        var extension = Path.GetExtension(audio);
                        if (!extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) continue;
                        CompanionStoragePaths.RejectLinks(audio);
                        if (new FileInfo(audio).Length == 0) continue;
                        var name = Path.GetFileNameWithoutExtension(audio);
                        foreach (var (creator, names) in uniqueFiles) if (names.Contains(name)) installed.Add(creator);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { problems.Add(package + ": " + error.Message); }
        }
        return new(donor, installed.Order(StringComparer.Ordinal).ToArray(), problems);
    }
}
