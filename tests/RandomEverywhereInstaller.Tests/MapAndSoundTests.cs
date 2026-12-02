using System.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private const string MapFixture = "{\"layers\":[{\"name\":\"streets\",\"url\": \"https://{a-c}.tile.openstreetmap.org/{z}/{x}/{y}.png\",\"attributions\": \"&copy; OpenStreetMap contributors\"},{\"attributions\":\"x\",\"url\": \"https://{a-c}.tile.opentopomap.org/{z}/{x}/{y}.png\"},{\"name\":\"other\",\"url\":\"https://example.org/t.png\",\"attributions\":\"keep\"}]}";

    private static readonly string[] MapFixturePackages = ["hpg-airbus-h145", "hpg-airbus-h160", "other-package"];
    private static readonly string[] SimulatorNames = ["FlightSimulator", "FlightSimulator2024", "MicrosoftFlightSimulator"];
    private static void MapTilePatchReplacesOnlyTheTileSources()
    {
        var patched = MapTilePatchService.Patch(MapFixture);
        True(patched.Contains(MapTilePatchService.NewStreetUrl, StringComparison.Ordinal) && patched.Contains(MapTilePatchService.NewTopoUrl, StringComparison.Ordinal), "Both tile URLs are replaced");
        True(!patched.Contains("openstreetmap", StringComparison.Ordinal) && !patched.Contains("opentopomap", StringComparison.Ordinal), "No old tile server remains");
        True(patched.Contains("\"attributions\": \"&copy; Google Inc\"", StringComparison.Ordinal) && !patched.Contains("\"attributions\":\"x\"", StringComparison.Ordinal), "The attribution of each replaced source changes, before or after its url");
        True(patched.Contains("https://example.org/t.png", StringComparison.Ordinal) && patched.Contains("\"keep\"", StringComparison.Ordinal), "A layer that is not an OSM source is left alone");
        Equal(patched, MapTilePatchService.Patch(patched));

        var root = CreateTemporaryDirectory();
        var mapBackups = CreateTemporaryDirectory();
        try
        {
            foreach (var package in MapFixturePackages)
            {
                var folder = Path.Combine(root, package, "html_ui", "HPG-User", "MFD");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "DMAP.json"), MapFixture);
                File.WriteAllText(Path.Combine(folder, "unrelated.json"), MapFixture);
                File.WriteAllText(Path.Combine(root, package, "layout.json"), "{\"content\":[]}");
                File.WriteAllText(Path.Combine(root, package, "manifest.json"), "{\"total_package_size\":\"00000000000000000000\"}");
            }
            var found = MapTilePatchService.Find(root);
            True(found.Count == 2 && found.All(file => file.Package.StartsWith("hpg-airbus-h1", StringComparison.Ordinal)), "Only the H145 and H160 map files are found");
            if (SimulatorNames.Any(name => Process.GetProcessesByName(name).Length > 0)) return;
            var result = MapTilePatchService.Apply(root, mapBackups);
            Equal(2, result.Files);
            True(MapTilePatchService.Find(root).Count == 0, "After the fix no map file points at the old servers");
            True(File.ReadAllText(Path.Combine(root, "hpg-airbus-h160", "html_ui", "HPG-User", "MFD", "unrelated.json")) == MapFixture, "A file that is not a map screen is untouched");
            True(File.ReadAllText(Path.Combine(root, "hpg-airbus-h145", "layout.json")).Contains("DMAP.json", StringComparison.Ordinal), "layout.json is regenerated with the patched files");
            True(File.Exists(result.BackupDirectory!), "The originals are backed up first");
        }
        finally { Directory.Delete(root, true); Directory.Delete(mapBackups, true); }
    }

    private static void MissionSoundCheckCountsFilesAgainstTheMappings()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var sound = Path.Combine(root, MissionSoundCheck.PackFolder, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
            Directory.CreateDirectory(sound);
            True(!MissionSoundCheck.Inspect(root).Complete, "Missing mappings must not certify installed sounds.");
            File.WriteAllText(Path.Combine(sound, "SoundMappings.xml"), "<SoundList>");
            True(!MissionSoundCheck.Inspect(root).Complete, "Malformed mappings must not certify installed sounds.");
            File.WriteAllText(Path.Combine(sound, "SoundMappings.xml"), "<SoundList/>");
            True(!MissionSoundCheck.Inspect(root).Complete, "Empty mappings must not certify installed sounds.");
            File.WriteAllText(Path.Combine(sound, "SoundMappings.xml"), "<SoundList category=\"Andrew\"><Sound LocalVar=\"A\" FileName=\"one,two.wav\"/><Sound LocalVar=\"B\" FileName=\"three\"/><Sound LocalVar=\"C\" FileName=\"AND.cpl.all.good\"/></SoundList>");
            File.WriteAllText(Path.Combine(sound, "one.wav"), "x");
            var status = MissionSoundCheck.Inspect(root);
            True(status.Total == 4 && status.Missing.SequenceEqual(["AND.cpl.all.good.wav", "three.wav", "two.wav"]) && !status.Complete, "Missing mission sounds are counted against SoundMappings.xml");
            File.WriteAllText(Path.Combine(sound, "two.wav"), "x"); File.WriteAllText(Path.Combine(sound, "three.wav"), "x"); File.WriteAllText(Path.Combine(sound, "AND.cpl.all.good.wav"), "x");
            True(MissionSoundCheck.Inspect(root).Complete, "A complete Sound folder is complete");
            True(!MissionSoundCheck.Inspect(Path.Combine(root, "none")).Present, "No mission pack means nothing to report");
        }
        finally { Directory.Delete(root, true); }
    }
}
