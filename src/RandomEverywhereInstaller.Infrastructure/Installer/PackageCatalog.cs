using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

internal static class PackageCatalog
{
    private const string MainModPage = "https://flightsim.to/addon/44159/hpg-airbus-h145-action-pack-hems-random-and-anywhere-mission";
    private static readonly IReadOnlySet<SimulatorType> Both = new HashSet<SimulatorType> { SimulatorType.Msfs2020, SimulatorType.Msfs2024 };
    private static readonly IReadOnlySet<SimulatorType> Only2024 = new HashSet<SimulatorType> { SimulatorType.Msfs2024 };

    // Names and authors are the ones of the flightsim.to download pages (checked 2026-10-24).
    public static IReadOnlyList<PackageDefinition> All { get; } =
    [
        new("FR_VEHICLES", "Pack Vehicules et personnages Français", true, 10, @"^(?=.*pack)(?=.*vehic(?:le|ule)s)(?=.*(?:^|[\s_.-])fr(?:[\s_.-]|$)).*", Both, "https://flightsim.to/file/42450/pack-vehicules-et-personnages-franais", "Batteroulio", "2.0"),
        new("30WEST_HEMS", "HEMS-Objects", true, 20, @"^(?=.*30[\s_.-]*west)(?=.*hems)(?=.*objects).*", Both, "https://it.flightsim.to/file/69699/hems-objects", "30West", "1.5"),
        new("30WEST_SMOKE", "MSFS2024 HEMS-Effects (secondary download of HEMS-Objects, MSFS 2024 only)", false, 21, @"^(?=.*30[\s_.-]*west)(?=.*smoke).*", Only2024, "https://it.flightsim.to/file/69699/hems-objects", "30West", "1.4"),
        new("DE_VEHICLES", "H145 Action Pack Vehicles DE", false, 30, @"^(?=.*(?:^|[\s_.-])de(?:[\s_.-]|$))(?=.*vehicles)(?=.*action.*pack).*", Both, "https://flightsim.to/file/42133/h145-action-pack-vehicles-de", "68ponyGT", "1.1"),
        new("IT_VEHICLES", "H145 Action Pack Vehicles IT", false, 40, @"^(?=.*(?:^|[\s_.-])it(?:[\s_.-]|$))(?=.*vehicles)(?=.*action.*pack).*", Both, "https://flightsim.to/file/47085/h145-action-pack-vehicles-it", "68ponyGT", "1.1"),
        new("US_VEHICLES", "H145 Action Pack Vehicles US", false, 50, @"^(?=.*(?:^|[\s_.-])us(?:a)?(?:[\s_.-]|$))(?=.*vehicles)(?=.*action.*pack).*", Both, "https://flightsim.to/file/41995/h145-action-pack-vehicles-us", "68ponyGT", "1.2"),
        new("NL_VEHICLES", "H145 Action Pack Vehicles NL", false, 60, @"^(?=.*(?:^|[\s_.-])nl(?:[\s_.-]|$))(?=.*vehicles)(?=.*action.*pack).*", Both, "https://flightsim.to/file/45600/h145-action-pack-vehicles-nl", "68ponyGT", "1.1"),
        new("UK_VEHICLES", "H145 Action Pack Vehicles UK", false, 70, @"^(?=.*(?:^|[\s_.-])uk(?:[\s_.-]|$))(?=.*vehicles)(?=.*action.*pack).*", Both, "https://flightsim.to/file/42197/h145-action-pack-vehicles-uk", "68ponyGT", "1.2"),
        new("ANDREW_MISSION_PACK", "HPG Airbus H145 Action pack: HEMS Random and Anywhere mission", true, 90, @"^(?=.*h145)(?=.*andrew)(?=.*mission)(?=.*pack).*", Both, MainModPage, "davierosoft", "0.997"),
        new("BUNDLE_VOICE_PACK", "HPG Airbus H145 Action pack: HEMS Random and Anywhere Realistic Voice PACK", false, 100, @"^(?=.*bundle)(?=.*voice)(?=.*pack).*", Both, "https://it.flightsim.to/file/80628/hpg-airbus-h145-action-pack-hems-random-and-anywhere-realistic-voice-pack", "Cicers", "0.4.2"),
        new("DUSTIN_VOICE_PACK", "HEMS Random and Anywhere Realistic German Voice PACK ADD-ON (HPG H145)", false, 110, @"^(?=.*h145)(?=.*dustin)(?=.*voice)(?=.*pack).*", Both, "https://it.flightsim.to/file/81564/hems-random-and-anywhere-realistic-german-voice-pack-add-on-hpg-h145", "Dustin93", "0.32"),
        new("ITALIAN_VOICE_PACK", "Italian HEMS for Random & Everywhere H145", false, 120, @"^(?=.*italian)(?=.*voice)(?=.*pack).*", Both, "https://flightsim.to/addon/108017/italian-hems-for-random-everywhere-h145", "", "1.2"),
        new("H145_HEMS_OBJECTS", "H145 Action Pack HEMS Objects", true, 999, @"^(?:(?=.*h145)(?=.*action.*pack)(?=.*hems)(?=.*objects)|(?=.*68ponygt)(?=.*hems)(?=.*objects)).*", Both, "https://flightsim.to/file/47913/h145-action-pack-hems-objects", "68ponyGT", "1.1")
    ];
}
