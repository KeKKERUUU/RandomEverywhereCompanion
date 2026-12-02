using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class NamedCrewCommandTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var dispatch = typeof(Worker).GetMethod("Dispatch", flags);
        var preferenceField = typeof(Worker).GetField("preferences", flags);
        var runningField = typeof(Worker).GetField("running", flags);
        var oldPreferences = preferenceField.GetValue(null);
        var oldRunning = runningField.GetValue(null);
        var oldSettings = Ctx.Settings; var oldRoot = Ctx.BaseDir; var oldVoices = Ctx.Voices;
        var json = new JavaScriptSerializer();
        try
        {
            Ctx.BaseDir = Directory.CreateDirectory(Path.Combine(root, "crew-command-fixture")).FullName;
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize();
            Ctx.Settings.Get("EN", 1).Voice = "fixture-voice";
            Ctx.Voices = new List<VoiceInfo> { new VoiceInfo { Id = "fixture-voice", Engine = "windows", Display = "Fixture voice", Family = "EN" } };
            var preferences = new RuntimePreferences { Mode = "recorded", RecordedPack = "preserve-pack", RecordedDevice = "preserve-device" };
            preferenceField.SetValue(null, preferences); runningField.SetValue(null, false);
            var before = json.Serialize(preferences);
            Func<string, string, string, bool, Dictionary<string, object>> call = (operation, name, next, confirmed) =>
                (Dictionary<string, object>)json.DeserializeObject(json.Serialize(dispatch.Invoke(null, new object[]
                {
                    "crew-presets", new Dictionary<string, object> { { "Operation", operation }, { "Name", name }, { "NewName", next }, { "Confirmed", confirmed } }
                })));
            var saved = call("save", "First", "", false);
            check(((object[])saved["Presets"]).Length == 1 && saved.ContainsKey("State"), "Worker crew save returns the library and UI snapshot");
            var rejected = false;
            try { call("delete", "First", "", false); }
            catch (TargetInvocationException error) { rejected = error.InnerException is InvalidOperationException; }
            check(rejected && new NamedCrewLibrary(Ctx.BaseDir).Read().Presets.Count == 1, "Worker requires deletion confirmation before mutation");
            call("duplicate", "First", "Second", false);
            call("rename", "Second", "Renamed", false);
            Ctx.Settings.Get("EN", 1).Voice = "changed";
            call("load", "First", "", false);
            check(Ctx.Settings.Get("EN", 1).Voice == "fixture-voice" && json.Serialize(preferences) == before,
                "Worker named load preserves recorded mode and preferences");
            runningField.SetValue(null, true);
            rejected = false;
            try { call("save", "While running", "", false); }
            catch (TargetInvocationException error) { rejected = error.InnerException is InvalidOperationException; }
            check(rejected && new NamedCrewLibrary(Ctx.BaseDir).Read().Presets.Count == 2, "Worker blocks preset mutation during playback");
            runningField.SetValue(null, false);
            call("delete", "Renamed", "", true);
            check(new NamedCrewLibrary(Ctx.BaseDir).Read().Presets.Count == 1 && !File.Exists(Path.Combine(Ctx.BaseDir, "runtime-preferences.json")),
                "Worker preset operations do not rewrite recorded preferences");
        }
        finally
        {
            preferenceField.SetValue(null, oldPreferences); runningField.SetValue(null, oldRunning);
            Ctx.Settings = oldSettings; Ctx.BaseDir = oldRoot; Ctx.Voices = oldVoices;
        }
    }
}
