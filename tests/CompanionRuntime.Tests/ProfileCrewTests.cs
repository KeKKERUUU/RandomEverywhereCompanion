using System;
using System.Collections.Generic;
using HPGMissionCompanion;

internal static class ProfileCrewTests
{
    internal static void Run(Action<bool, string> require)
    {
        // A radio written before the split: the external radio keeps its double beep and takes the shared level, tail and quality.
        var old = new RadioSettings { Beep = "Click", BeepLevel = 40, Tail = false, Quality = "Rough" };
        old.Normalize();
        require(old.ExtSplit && old.ExtBeep == RadioRules.ExternalBeep && old.ExtBeepLevel == 40 && !old.ExtTail && old.ExtQuality == "Rough", "A radio saved before the split migrates its shared values to the external radio");
        old.ExtBeepLevel = 90; old.Beep = "Beep"; old.BeepLevel = 10;
        old.Normalize();
        require(old.ExtBeepLevel == 90, "Once split, the external radio is no longer overwritten by the crew radio");
        var wild = new RadioSettings { RadioNoiseLevel = 400, ExtRadioNoiseLevel = -3, ExtSplit = true, ExtBeepLevel = 900 };
        wild.Normalize();
        require(wild.RadioNoiseLevel == 100 && wild.ExtRadioNoiseLevel == 0 && wild.ExtBeepLevel == 100, "Radio levels are clamped");
        RadioProfileCompatibility(require);

        // All five crews travel in a profile; a slot chosen at import is the only one replaced.
        var source = new Settings();
        source.Normalize();
        source.CrewProfiles[1].CallSign = "ALPHA"; source.CrewProfiles[1].CallSignMode = "custom";
        source.CrewProfiles[3].CrewNames["pilot"] = "Anna";
        var json = Profiles.ToJson(Profiles.FromSettings(source, "x", "", true));
        var file = Profiles.Parse(json);
        require(file.CrewProfiles.Count == Settings.CrewProfileCount, "An exported profile holds all five crews");
        require(file.CrewProfiles[1].CallSign == "ALPHA" && file.CrewProfiles[3].CrewNames["pilot"] == "Anna", "The names and call signs of every crew are exported");
        var anonymous = Profiles.FromSettings(source, "x", "", false);
        require(anonymous.CrewProfiles[1].CallSign == "" && anonymous.CrewProfiles[3].CrewNames.Count == 0, "A shared profile leaves names and call signs out");

        var target = new Settings();
        target.Normalize();
        target.CrewProfiles[3].CrewNames["pilot"] = "Local pilot";
        Profiles.Apply(file, target, new[] { 2 }, false);
        require(target.CrewProfiles[1].CallSign == "ALPHA", "The chosen crew is imported");
        require(target.CrewProfiles[3].CrewNames["pilot"] == "Local pilot", "A crew that was not chosen keeps its local data");
        var rows = Profiles.InspectImport(file, target);
        require(rows.Count == Settings.CrewProfileCount && (bool)rows[3]["InFile"] && (bool)rows[3]["Customized"], "The import dialog flags a customized local crew");
        require(!(bool)rows[4]["Customized"], "An untouched local crew is not flagged as customized");

        // Exporting and importing the recommended profile does not mark crews as customized.
        var fresh = new Settings();
        Profiles.Apply(Profiles.Recommended(), fresh);
        var freshRows = Profiles.InspectImport(file, fresh);
        require(!(bool)freshRows[0]["Customized"], "A crew set by the recommended profile counts as not customized");

        // Issue 117 C01/C05: the default profile carries the random voice pools chosen by the author (dispatcher 19, ground unit 19, heli rescuer 9).
        var en = fresh.Languages["EN"].Actors;
        require(en.Count >= 12, "The recommended profile has all twelve actors");
        foreach (var pair in new[] { new[] { 8, 19 }, new[] { 9, 19 }, new[] { 12, 9 } })
            require(en[pair[0] - 1].Random && en[pair[0] - 1].Pool != null && en[pair[0] - 1].Pool.Count == pair[1], "Recommended profile: actor " + pair[0] + " is random with a pool of " + pair[1] + " voices");
    }

    private static void RadioProfileCompatibility(Action<bool, string> require)
    {
        // No ExtSplit or external effect fields: this is an actual pre-split JSON profile.
        // External hiss was already independent; the legacy external beep was always Double beep.
        var legacy = Profiles.Parse("{\"Schema\":1,\"Radio\":{\"NoiseLevel\":7,\"RadioNoiseLevel\":23,\"ExtRadioNoiseLevel\":81,\"Beep\":\"Chirp\",\"BeepLevel\":36,\"Tail\":false,\"Quality\":\"Rough\"}}");
        require(legacy.Radio.ExtSplit && legacy.Radio.Beep == "Chirp" && legacy.Radio.ExtBeep == "Double beep",
            "Legacy JSON migration preserves the crew beep and historical external Double beep");
        require(legacy.Radio.ExtBeepLevel == 36 && !legacy.Radio.ExtTail && legacy.Radio.ExtQuality == "Rough",
            "Legacy JSON migration carries shared level, tail and quality to external radio");
        require(legacy.Radio.NoiseLevel == 7 && legacy.Radio.RadioNoiseLevel == 23 && legacy.Radio.ExtRadioNoiseLevel == 81,
            "Legacy JSON migration preserves separately configured external hiss");
        legacy.Radio.Normalize();
        var migrated = new Settings();
        Profiles.Apply(legacy, migrated);
        require(migrated.Radio.ExtSplit && migrated.Radio.ExtRadioNoiseLevel == 81 && migrated.Radio.RadioNoiseLevel == 23 &&
            migrated.Radio.ExtBeep == "Double beep" && migrated.Radio.ExtBeepLevel == 36 && !migrated.Radio.ExtTail && migrated.Radio.ExtQuality == "Rough",
            "Repeated normalization and profile application preserve migrated external settings");

        var source = new Settings();
        source.Normalize();
        source.Radio.NoiseLevel = 9;
        source.Radio.RadioNoiseLevel = 21;
        source.Radio.Beep = "Chirp";
        source.Radio.BeepLevel = 34;
        source.Radio.Tail = false;
        source.Radio.Quality = "Clean";
        source.Radio.ExtRadioNoiseLevel = 87;
        source.Radio.ExtBeep = "Beep";
        source.Radio.ExtBeepLevel = 76;
        source.Radio.ExtTail = true;
        source.Radio.ExtQuality = "Rough";
        var imported = Profiles.Parse(Profiles.ToJson(Profiles.FromSettings(source, "Independent radio", "", false)));
        var target = new Settings();
        Profiles.Apply(imported, target);
        require(target.Radio.RadioNoiseLevel == 21 && target.Radio.Beep == "Chirp" && target.Radio.BeepLevel == 34 &&
            !target.Radio.Tail && target.Radio.Quality == "Clean",
            "Profile JSON round-trip preserves every crew-radio effect setting");
        require(target.Radio.ExtRadioNoiseLevel == 87 && target.Radio.ExtBeep == "Beep" && target.Radio.ExtBeepLevel == 76 &&
            target.Radio.ExtTail && target.Radio.ExtQuality == "Rough",
            "Profile JSON round-trip preserves every independent external-radio effect setting");
        require(target.Radio.NoiseLevel == 9 && target.Radio.ExtSplit,
            "Profile JSON round-trip preserves intercom hiss and the completed radio migration marker");
    }
}
