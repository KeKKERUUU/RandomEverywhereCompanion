using System.IO;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static readonly (string Culture, string Title, string Import, string Crew)[] Terminology =
    [
        ("de-DE", "Textpakete", "Textpaket-XML importieren", "Benannte Crew-Vorlagen"),
        ("fr-FR", "Packs de textes", "Importer un pack de textes XML", "Préréglages d’équipage"),
        ("es-ES", "Paquetes de textos", "Importar paquete de textos XML", "Preajustes de tripulación")
    ];

    private static void AudioTerminologyDistinguishesConcepts()
    {
        using var fixture = new Fixture();
        foreach (var term in Terminology)
        {
            fixture.Localization.SetCulture(term.Culture);
            Check(fixture.Vm.L["C.Packs.Title"] == term.Title, "Text packs confused with models/recordings");
            Check(fixture.Vm.L["C.Pack.Import"] == term.Import, "Text-pack import terminology drifted");
            Check(fixture.Vm.L["C.CrewPreset.Title"] == term.Crew, "Named crew terminology drifted");
        }
    }

    private static void InvalidSoundMappingIsVisible()
    {
        using var fixture = new Fixture(savedCommunity: true);
        var sound = Path.Combine(fixture.WorkFolder, MissionSoundCheck.PackFolder, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
        Directory.CreateDirectory(sound);
        foreach (var culture in fixture.Localization.SupportedCultures)
        {
            fixture.Localization.SetCulture(culture);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (fixture.Vm.IsBusy && wait.Elapsed < TimeSpan.FromSeconds(5)) { Pump(); Thread.Sleep(1); }
            Check(!fixture.Vm.IsBusy, "Culture inventory refresh did not finish");
            foreach (var xml in new string?[] { null, "<SoundList>", "<SoundList/>" })
            {
                var path = Path.Combine(sound, "SoundMappings.xml");
                if (xml is null) File.Delete(path); else File.WriteAllText(path, xml);
                fixture.Vm.RefreshMapAndSoundStatus();
                Check(fixture.Vm.HasMissionSoundNotice, "Invalid mapping was silently accepted");
                Check(fixture.Vm.MissionSoundNotice == fixture.Vm.L["C.Sounds.InvalidMapping"], "Invalid mapping guidance missing");
                Check(fixture.Vm.RepairMissionSoundsCommand.CanExecute(null), "Repair unavailable");
            }
        }
        File.WriteAllText(Path.Combine(sound, "SoundMappings.xml"), "<SoundList><Sound FileName=\"test.wav\"/></SoundList>");
        File.WriteAllText(Path.Combine(sound, "test.wav"), "fixture");
        fixture.Vm.RefreshMapAndSoundStatus();
        Check(!fixture.Vm.HasMissionSoundNotice, "Repaired mapping warning did not clear");
    }
}
