using System.Text;
using System.Text.Json.Nodes;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundXmlPlanAndApply()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(community, "voices")).FullName;
            var layout = Path.Combine(package, "layout.json");
            File.WriteAllText(layout, "{\"content\":[{\"path\":\"unrelated.wav\",\"size\":12,\"date\":123}],\"custom\":true}");
            var paths = new List<string>();
            // Only the EMS aircraft receives entries; the other variants (civilian, military...) are left alone.
            foreach (var variant in new[] { "hpg-airbus-h145-civ", "hpg-airbus-h145-ems" })
            {
                var folder = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", variant, "Sound")).FullName;
                var file = Path.Combine(folder, "sound.xml");
                File.WriteAllText(file, "<SoundInfo><SimVarSounds><!--keep--></SimVarSounds></SoundInfo>", variant.EndsWith("ems", StringComparison.Ordinal) ? Encoding.Unicode : new UTF8Encoding(true));
                if (variant.EndsWith("ems", StringComparison.Ordinal)) paths.Add(file);
            }
            // Spawned objects (cars, people, tents) carry an empty placeholder under a matching folder name: it is skipped, not an error.
            var stubFolder = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", "hpg-airbus-h145-gpu", "Sound")).FullName;
            var stub = Path.Combine(stubFolder, "sound.xml");
            File.WriteAllText(stub, "<?xml version=\"1.0\" encoding=\"utf-8\" ?><SoundInfo Version=\"0.1\"></SoundInfo>");
            var stubBytes = File.ReadAllBytes(stub);
            var originals = paths.ToDictionary(p => p, File.ReadAllBytes);
            var originalLayout = File.ReadAllBytes(layout);
            var targets = SoundXmlTargetDiscovery.Discover(community, CancellationToken.None).Files;
            const string donor = "<SoundInfo><SimVarSounds><Sound WwiseEvent='custom_misc_sound_01' LocalVar='CPLANDREW1' FileName='AND.hello'/></SimVarSounds></SoundInfo>";
            var time = new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc);
            var pending = SoundXmlPatchPlanner.Build(targets, donor, ["ANDREW", "DUSTIN"], time, CancellationToken.None);
            Equal(0, pending.Files.Count);
            Equal("DUSTIN", pending.MissingDonors.Single());
            var plan = SoundXmlPatchPlanner.Build(targets, donor, ["ANDREW"], time, CancellationToken.None);
            Equal(2, plan.Files.Count);
            Equal(1, plan.AddedEntries);
            True(paths.All(p => File.ReadAllBytes(p).SequenceEqual(originals[p])) && File.ReadAllBytes(layout).SequenceEqual(originalLayout), "Read-only planning modified files.");
            SoundXmlPatchTransaction.Apply(Path.Combine(root, "Data"), plan.Files,
                file => targets.Any(t => t.StillAuthorizes(file)), () => false, CancellationToken.None);
            var updated = JsonNode.Parse(File.ReadAllText(layout))!;
            True(updated["custom"]!.GetValue<bool>(), "Unrelated layout metadata was lost.");
            Equal(12, updated["content"]![0]!["size"]!.GetValue<int>());
            foreach (var file in paths)
            {
                var relative = Path.GetRelativePath(package, file).Replace('\\', '/');
                var entry = updated["content"]!.AsArray().Single(e => e!["path"]!.GetValue<string>() == relative)!;
                Equal(new FileInfo(file).Length, entry["size"]!.GetValue<long>());
                Equal(File.GetLastWriteTimeUtc(file).ToFileTimeUtc(), entry["date"]!.GetValue<long>());
                True(File.ReadAllBytes(file).Take(2).SequenceEqual(originals[file].Take(2)), "XML encoding/BOM changed.");
            }
            True(File.ReadAllBytes(stub).SequenceEqual(stubBytes), "The empty object placeholder was modified.");
            Equal(0, SoundXmlPatchPlanner.Build(targets, donor, ["ANDREW"], time, CancellationToken.None).Files.Count);
        }
        finally { Directory.Delete(root, true); }
    }
}
