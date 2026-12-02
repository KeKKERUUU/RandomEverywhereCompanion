using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class NamedCrewTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "named-crews");
        var library = new NamedCrewLibrary(folder);
        var settings = new Settings(); settings.Normalize();
        settings.Get("EN", 1).Voice = "piper:model:7";
        settings.Get("EN", 1).Speed = 1.25;
        settings.Get("EN", 8).Random = true;
        settings.Get("EN", 8).Pool = new List<string> { "piper:model:2", "piper:model:9" };
        var original = new JavaScriptSerializer().Serialize(settings);
        library.Save("UK crew", settings, false);
        var loaded = new NamedCrewLibrary(folder).Get("UK CREW");
        check(loaded.Crew.Languages["EN"].Actors[0].Voice == "piper:model:7" && loaded.Crew.Languages["EN"].Actors[0].Speed == 1.25,
            "Named crew preserves speaker ID and speed across restart");
        check(loaded.Crew.Languages["EN"].Actors[7].Pool.SequenceEqual(settings.Get("EN", 8).Pool), "Named crew preserves random voice pools");
        library.Rename("UK crew", "US crew", true);
        library.Rename("US crew", "German crew", false);
        check(library.Read().Presets.Count == 2 && library.Get("German crew") != null, "Crew duplicate and rename preserve both entries");
        var conflict = false;
        try { library.Save("UK crew", settings, false); } catch (InvalidOperationException) { conflict = true; }
        check(conflict, "Named crew replacement requires explicit overwrite");
        var path = Path.Combine(folder, "crew-presets.json");
        var bytes = File.ReadAllBytes(path);
        var failed = false;
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { library.Delete("UK crew"); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { failed = true; }
        }
        check(failed && File.ReadAllBytes(path).SequenceEqual(bytes) && library.Read().Presets.Count == 2, "Failed library write preserves stored presets");
        library.Delete("German crew");
        check(library.Read().Presets.Count == 1 && new JavaScriptSerializer().Serialize(settings) == original,
            "Library operations do not alter the active crew or unrelated settings");
        settings.SwitchCrewProfile(3);
        settings.Get("EN", 1).Voice = "other-live-voice";
        settings.AudioFolder = "keep-audio-path"; settings.MasterVolume = 19;
        settings.AudioOut.HeadsetDevice = "keep-device";
        var preferencesBefore = new JavaScriptSerializer().Serialize(settings.Ptt);
        var otherSlot = new JavaScriptSerializer().Serialize(settings.CrewProfiles[0]);
        var liveBefore = new JavaScriptSerializer().Serialize(settings);
        var settingsPath = Path.Combine(folder, "voice-settings.json");
        settings.Save(settingsPath);
        var settingsBytes = File.ReadAllBytes(settingsPath);
        var missing = false;
        try { library.Apply("UK crew", settings, new List<VoiceInfo>(), settingsPath); }
        catch (InvalidOperationException) { missing = true; }
        check(missing && File.ReadAllBytes(settingsPath).SequenceEqual(settingsBytes) && new JavaScriptSerializer().Serialize(settings) == liveBefore,
            "Named crew with missing voices preserves current settings and file");
        var voices = new List<VoiceInfo> { new VoiceInfo { Id = "piper:model:7" }, new VoiceInfo { Id = "piper:model:2" }, new VoiceInfo { Id = "piper:model:9" } };
        voices[0].Engine = "piper";
        voices[0].ModelPath = Path.Combine(folder, "model.onnx");
        voices[0].ConfigPath = Path.Combine(folder, "model.onnx.json");
        File.WriteAllText(voices[0].ConfigPath, "{}");
        missing = false;
        try { library.Apply("UK crew", settings, voices, settingsPath); } catch (InvalidOperationException) { missing = true; }
        check(missing && File.ReadAllBytes(settingsPath).SequenceEqual(settingsBytes), "Stale catalog cannot load a removed Piper model");
        File.WriteAllText(voices[0].ModelPath, "fixture model");
        File.Delete(voices[0].ConfigPath);
        missing = false;
        try { library.Apply("UK crew", settings, voices, settingsPath); } catch (InvalidOperationException) { missing = true; }
        check(missing, "Crew preflight requires the Piper model configuration too");
        File.WriteAllText(voices[0].ConfigPath, "{}");
        var switched = library.Apply("UK crew", settings, voices, settingsPath);
        check(switched.ActiveCrewProfile == 3 && switched.Get("EN", 1).Voice == "piper:model:7" &&
            new JavaScriptSerializer().Serialize(switched.CrewProfiles[0]) == otherSlot, "Named preset loads into the existing active slot only");
        check(switched.AudioFolder == "keep-audio-path" && switched.MasterVolume == 19 && switched.AudioOut.HeadsetDevice == "keep-device" &&
            new JavaScriptSerializer().Serialize(switched.Ptt) == preferencesBefore, "Named preset preserves paths, devices, master gain and PTT");
        check(library.Matches(library.Get("UK crew"), switched) && !library.Matches(library.Get("UK crew"), settings), "Preset matching distinguishes loaded and edited crews");
        check(Settings.Load(settingsPath).ActiveCrewProfile == 3 && new JavaScriptSerializer().Serialize(settings) == liveBefore,
            "Named load persists before replacing live settings");
        var german = Settings.Load(settingsPath);
        german.DefaultLanguage = "DE";
        german.Get("DE", 1).Voice = "fixture:german";
        german.Get("DE", 1).Speed = 0.9;
        german.Get("DE", 8).Random = true;
        german.Get("DE", 8).Pool = new List<string> { "fixture:german" };
        voices.Add(new VoiceInfo { Id = "fixture:german", Engine = "windows" });
        library.Save("German crew", german, false);
        var germanLoaded = new NamedCrewLibrary(folder).Apply("German crew", switched, voices, settingsPath);
        check(germanLoaded.DefaultLanguage == "DE" && germanLoaded.Get("DE", 1).Voice == "fixture:german" &&
            germanLoaded.Get("DE", 1).Speed == 0.9 && germanLoaded.Get("DE", 8).Pool.SequenceEqual(new[] { "fixture:german" }),
            "Second named crew restores distinct language, voice, speed and random pool");
        var englishReloaded = new NamedCrewLibrary(folder).Apply("UK crew", germanLoaded, voices, settingsPath);
        check(englishReloaded.DefaultLanguage == "EN" && englishReloaded.Get("EN", 1).Voice == "piper:model:7" &&
            englishReloaded.Get("EN", 1).Speed == 1.25 && englishReloaded.Get("EN", 8).Pool.SequenceEqual(new[] { "piper:model:2", "piper:model:9" }),
            "Alternating crews restores the original accent assignments without overwriting the other preset");
        check(englishReloaded.MasterVolume == 19 && englishReloaded.AudioOut.HeadsetDevice == "keep-device" &&
            new JavaScriptSerializer().Serialize(englishReloaded.Ptt) == preferencesBefore && library.Read().Presets.Count == 2,
            "Alternating named crews preserves unrelated controls and both saved crews");
        foreach (var invalid in new[] { "{", "{\"Version\":99,\"Presets\":[]}", "{\"Presets\":[]}" })
        {
            File.WriteAllText(path, invalid);
            var rejected = false;
            try { library.Save("new crew", settings, false); } catch (InvalidDataException) { rejected = true; }
            check(rejected && File.ReadAllText(path) == invalid, "Invalid or unsupported crew library is not overwritten");
        }
    }
}
