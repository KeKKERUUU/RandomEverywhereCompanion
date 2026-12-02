using System.Xml.Linq;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static string SoundXml(params (string Variable, string File)[] sounds) =>
        "<Root>" + string.Concat(sounds.Select(sound =>
            $"<Sound WwiseEvent=\"custom_misc_sound_01\" FileName=\"{sound.File}\" LocalVar=\"{sound.Variable}\"/>")) +
        "<Sound WwiseEvent=\"ambient\" FileName=\"H145.Inside.Rain\" LocalVar=\"\"/></Root>";

    private static void PackageScopesSeparateVoicesFromMission()
    {
        PackageDefinition Def(string id) => new(id, id, false, 1, ".*", new HashSet<SimulatorType>(), string.Empty);
        True(PackageScopes.Includes(PackageScope.Voices, Def("BUNDLE_VOICE_PACK")) && PackageScopes.Includes(PackageScope.Voices, Def("DUSTIN_VOICE_PACK")), "Voice packs missing from the voice scope");
        True(!PackageScopes.Includes(PackageScope.Voices, Def("ANDREW_MISSION_PACK")) && !PackageScopes.Includes(PackageScope.Voices, Def("DE_VEHICLES")), "Mission packages leaked into the voice scope");
        True(!PackageScopes.Includes(PackageScope.Mission, Def("DUSTIN_VOICE_PACK")) && PackageScopes.Includes(PackageScope.Mission, Def("ANDREW_MISSION_PACK")), "The mission scope lists voice packs");
        True(PackageScopes.Includes(PackageScope.All, Def("DUSTIN_VOICE_PACK")) && PackageScopes.Includes(PackageScope.All, Def("ANDREW_MISSION_PACK")), "All must list everything");
    }

    private static void VoicesInstallDoesNotExitBecauseTheMissionIsComplete()
    {
        PackageScanResult Row(string id, bool required, PackageState state) =>
            new(new PackageDefinition(id, id, required, 1, ".*", new HashSet<SimulatorType>(), string.Empty), state, null, [], null);
        var mission = Row("ANDREW_MISSION_PACK", true, PackageState.Installed);
        var missingVoice = Row("BUNDLE_VOICE_PACK", false, PackageState.OptionalMissing);
        True(InstallationFlowPolicy.ShouldExitBeforeAddingInputs([mission, missingVoice], 0), "The complete mission must end the mission installation");
        bool Voices(PackageScanResult item) => PackageScopes.Includes(PackageScope.Voices, item.Definition);
        True(!InstallationFlowPolicy.ShouldExitBeforeAddingInputs([mission, missingVoice], 0, Voices, Voices), "A missing recorded voice pack must keep the voice installation open");
        True(InstallationFlowPolicy.ShouldExitBeforeAddingInputs([mission, Row("BUNDLE_VOICE_PACK", false, PackageState.Installed)], 0, Voices, Voices), "All voice packs installed leaves nothing to do");
        True(!InstallationFlowPolicy.ShouldExitBeforeAddingInputs([mission, missingVoice], 0, null, item => item.Definition.Id == "BUNDLE_VOICE_PACK"), "A voice pack asked with the mission must keep the installation open");
        True(InstallationFlowPolicy.ShouldExitBeforeAddingInputs([mission, missingVoice], 0, null, item => item.Definition.Id == "DUSTIN_VOICE_PACK"), "A voice pack nobody asked for must not keep it open");
    }

    // 1.2.64 report 2026-10-30: HEMS-Effects (Store/APPX content) was declared missing because its unreadable files counted as damage.
    private static void StoreProtectedFilesAreNotDamage()
    {
        True(PackageFileInventory.IsStoreProtected(new IOException("protected") { HResult = unchecked((int)0x80070199) }), "APPX protection is recognised");
        True(!PackageFileInventory.IsStoreProtected(new IOException("locked") { HResult = unchecked((int)0x80070020) }), "another I/O error stays a failed verification");
        True(!PackageFileInventory.IsStoreProtected(new UnauthorizedAccessException()), "access denied stays a failed verification");
    }
    // 1.2.64 report 2026-10-30: the summary listed HEMS-Effects (optional) as an installation that then never happened. The summary now promises only what will be installed; optional packages are an offer the user accepts.
    private static void SetupSummaryPromisesOnlyWhatIsInstalled()
    {
        PackageScanResult Row(string id, bool required, PackageState state) =>
            new(new PackageDefinition(id, id, required, 1, ".*", new HashSet<SimulatorType>(), string.Empty), state, null, [], null);
        PackageScanResult[] inventory = [Row("30WEST_HEMS", true, PackageState.Installed), Row("30WEST_SMOKE", false, PackageState.OptionalMissing), Row("DE_VEHICLES", false, PackageState.Installed), Row("BUNDLE_VOICE_PACK", false, PackageState.OptionalMissing), Row("UK_VEHICLES", false, PackageState.Found)];
        True(!inventory.Any(PackageScopes.NeedsSetupInstall), "A missing optional package must not be promised as an installation");
        True(inventory.Where(PackageScopes.IsOptionalMissing).Select(result => result.Definition.Id).SequenceEqual(["30WEST_SMOKE"]), "Only the missing optional mission package is offered");
        True(InstallationFlowPolicy.ShouldExitBeforeAddingInputs(inventory, 0), "Nothing required is missing, so no download page and nothing promised");
        True(!InstallationFlowPolicy.ShouldExitBeforeAddingInputs(inventory, 0, null, item => item.Definition.Id == "30WEST_SMOKE"), "When the user accepts the offer the download page must open");
        PackageScanResult[] required = [Row("30WEST_HEMS", true, PackageState.RequiredMissing), inventory[1]];
        True(required.Count(PackageScopes.NeedsSetupInstall) == 1 && !InstallationFlowPolicy.ShouldExitBeforeAddingInputs(required, 0), "A missing required package is promised and opens the page");
    }

    // Issue 104: an empty or malformed SoundMappings.xml is not a mapping. The application sets it aside and writes the mapping again; a valid one is left alone.
    private static void SoundMappingEmptyOrMalformedIsRepaired()
    {
        foreach (var damaged in new[] { string.Empty, "<SoundList category=", "<Other/>", "<SoundList category=\"Basepack\"/>" })
        {
            var community = CreateTemporaryDirectory();
            try
            {
                var sound = Path.Combine(community, MissionSoundCheck.PackFolder, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
                Directory.CreateDirectory(sound);
                File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(("CPLANDREW1", "AND.cpl.good"), ("PAX1ANDREWT1", "AND.pax1.t.1")));
                foreach (var name in new[] { "AND.cpl.good", "AND.pax1.t.1" }) File.WriteAllText(Path.Combine(sound, name + ".wav"), "fixture");
                var target = Path.Combine(sound, "SoundMappings.xml");
                File.WriteAllText(target, damaged);
                True(!MissionSoundCheck.Inspect(community).MappingValid, "The damaged mapping is detected: '" + damaged + "'");
                var preview = SoundMappingGenerator.Generate(community, true);
                True(preview.Created is [{ Repaired: true }], "A dry run reports the repair and writes nothing");
                Equal(damaged, File.ReadAllText(target));
                var run = SoundMappingGenerator.Generate(community);
                True(run.Created is [{ Repaired: true, Sounds: 2 }], "The damaged mapping is written again");
                True(MissionSoundCheck.Inspect(community) is { MappingValid: true, Total: 2, Missing.Count: 0 }, "The sound check accepts the new mapping");
                var backup = Directory.GetFiles(sound, "SoundMappings.xml.invalid-*.bak");
                True(backup.Length == 1 && File.ReadAllText(backup[0]) == damaged, "The original is kept aside byte for byte");
                var valid = File.ReadAllText(target);
                True(SoundMappingGenerator.Generate(community).Created.Count == 0 && File.ReadAllText(target) == valid, "A valid mapping is never replaced");
            }
            finally { Directory.Delete(community, true); }
        }
        // A pack that has no mapping at all (an older voice pack) is simply mapped: the same run, no repair involved.
        var plain = CreateTemporaryDirectory();
        try
        {
            var sound = Path.Combine(plain, "voices", "SimObjects", "Airplanes", "ems", "Sound");
            Directory.CreateDirectory(sound);
            File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(("CPLDUSTIN1", "DUS.cpl.good")));
            File.WriteAllText(Path.Combine(sound, "DUS.cpl.good.wav"), "fixture");
            True(SoundMappingGenerator.Generate(plain).Created is [{ Repaired: false }], "An absent mapping is created");
        }
        finally { Directory.Delete(plain, true); }
    }

    private static void SoundMappingFromSoundXml()
    {
        var community = CreateTemporaryDirectory();
        try
        {
            var sound = Path.Combine(community, "mission", "SimObjects", "Airplanes", "ems", "Sound");
            Directory.CreateDirectory(sound);
            File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(
                ("CPLANDREW1", "AND.cpl.good"), ("PAX1ANDREWT1", "AND.pax1.t.1"), ("PLTANDREW30", "AND.sar.1,AND.sar.2"), ("ANDREWDISPATCHED1", "AND.NEW.DISPATCH1"),
                ("CPLKEKKERU1", "KEK.cpl.good"), ("KEKKERUDISPATCHED1", "AND.NEW.DISPATCH1")));
            foreach (var name in new[] { "AND.cpl.good", "AND.pax1.t.1", "AND.sar.1", "AND.sar.2", "AND.NEW.DISPATCH1" }) File.WriteAllText(Path.Combine(sound, name + ".wav"), "fixture");

            // Only the recordings that exist are mapped: the KEK pack is not installed, so nothing is written for it.
            var first = SoundMappingGenerator.Generate(community);
            Equal(1, first.Created.Count);
            Equal(Path.Combine(sound, "SoundMappings.xml"), first.Created[0].File);
            var mapping = XDocument.Load(first.Created[0].File).Root!;
            Equal("CPLAPP1", mapping.Elements("Sound").First(e => (string?)e.Attribute("FileName") == "AND.cpl.good").Attribute("LocalVar")!.Value);
            Equal("PAX1APPT1", mapping.Elements("Sound").First(e => (string?)e.Attribute("FileName") == "AND.pax1.t.1").Attribute("LocalVar")!.Value);
            Equal("PLTAPP30", mapping.Elements("Sound").First(e => ((string?)e.Attribute("FileName") ?? "").StartsWith("AND.sar.1", StringComparison.Ordinal)).Attribute("LocalVar")!.Value);
            Equal("AND.sar.1,AND.sar.2", mapping.Elements("Sound").First(e => (string?)e.Attribute("LocalVar") == "PLTAPP30").Attribute("FileName")!.Value);
            Equal(4, mapping.Elements("Sound").Count());

            // A second run changes nothing, and an existing mapping is never replaced.
            var before = File.ReadAllText(first.Created[0].File);
            var second = SoundMappingGenerator.Generate(community);
            Equal(0, second.Created.Count);
            Equal(before, File.ReadAllText(first.Created[0].File));

            // Once the KEK recordings are there, the pack gets its own file beside the existing one.
            File.WriteAllText(Path.Combine(sound, "KEK.cpl.good.wav"), "fixture");
            var third = SoundMappingGenerator.Generate(community);
            Equal(1, third.Created.Count);
            True(third.Created[0].File.EndsWith("SoundMappings.Kekkeru.xml", StringComparison.Ordinal), "The KEK pack has its own mapping file");
            Equal("CPLAPP1", XDocument.Load(third.Created[0].File).Root!.Elements("Sound").First(e => (string?)e.Attribute("FileName") == "KEK.cpl.good").Attribute("LocalVar")!.Value);

            // A voice pack ships its recordings in its own package: the mapping is written there, next to the wavs.
            // A malformed sound.xml of an unrelated aircraft must not stop the run.
            var broken = Path.Combine(community, "other-aircraft", "SimObjects", "Airplanes", "x", "Sound");
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "sound.xml"), "<Root><Sound A=\"1\" A=\"2\"/></Root>");
            var dustin = Path.Combine(community, "dustin-voice-pack", "SimObjects", "Airplanes", "ems", "Sound");
            Directory.CreateDirectory(dustin);
            File.WriteAllText(Path.Combine(sound, "sound.xml"), SoundXml(
                ("CPLANDREW1", "AND.cpl.good"), ("PAX1ANDREWT1", "AND.pax1.t.1"), ("PLTANDREW30", "AND.sar.1,AND.sar.2"), ("ANDREWDISPATCHED1", "AND.NEW.DISPATCH1"),
                ("CPLKEKKERU1", "KEK.cpl.good"), ("KEKKERUDISPATCHED1", "AND.NEW.DISPATCH1"), ("CPLDUSTIN1", "DUS.cpl.good"), ("PAX1DUSTINT1", "DUS.pax1.t.1")));
            foreach (var name in new[] { "DUS.cpl.good", "DUS.pax1.t.1" }) File.WriteAllText(Path.Combine(dustin, name + ".wav"), "fixture");
            var fourth = SoundMappingGenerator.Generate(community);
            Equal(1, fourth.Created.Count);
            Equal(Path.Combine(dustin, "SoundMappings.xml"), fourth.Created[0].File);
            Equal(2, XDocument.Load(fourth.Created[0].File).Root!.Elements("Sound").Count());
            Equal("PAX1APPT1", XDocument.Load(fourth.Created[0].File).Root!.Elements("Sound").First(e => (string?)e.Attribute("FileName") == "DUS.pax1.t.1").Attribute("LocalVar")!.Value);
        }
        finally { Directory.Delete(community, true); }
    }
}
