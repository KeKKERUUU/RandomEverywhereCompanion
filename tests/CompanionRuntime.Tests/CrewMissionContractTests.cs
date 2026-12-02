using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class CrewMissionContractTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var current = Ctx.Settings; var voices = Ctx.Voices; var baseDir = Ctx.BaseDir; var callback = Ctx.CrewProfileChange; var logger = Ctx.Log;
        var field = typeof(Worker).GetField("preferences", BindingFlags.Static | BindingFlags.NonPublic);
        var preferences = field.GetValue(null);
        var json = new JavaScriptSerializer();
        var method = typeof(Worker).GetMethod("SwitchCrewFromSim", BindingFlags.Static | BindingFlags.NonPublic);
        try
        {
            Ctx.BaseDir = Directory.CreateDirectory(Path.Combine(root, "crew-mission-contract")).FullName;
            Ctx.Voices = new List<VoiceInfo>(); Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Log = delegate { };
            field.SetValue(null, new RuntimePreferences { Mode = "synthetic" });
            Ctx.CrewProfileChange = index => method.Invoke(null, new object[] { index });
            check(Ctx.Settings.ActiveCrewProfile == 1 && Ctx.Settings.CrewProfiles.Count == 5, "First start exposes five crews with slot one active");
            for (var slot = 1; slot <= 5; slot++)
            {
                Ctx.Settings.CrewProfiles[slot - 1].CallSign = "Crew " + slot;
                Ctx.Settings.CrewProfiles[slot - 1].CallSignMode = "custom";
            }
            // CaptureCrewProfile saves the live first crew before a real switch.
            Ctx.Settings.CallSign = "Crew 1"; Ctx.Settings.CallSignMode = "custom";
            foreach (var slot in new[] { 2, 3, 4, 5, 1 })
            {
                Say.OnWatch(SimLink.VarCrewProfile, 0, slot, true);
                check(Ctx.Settings.ActiveCrewProfile == slot && Ctx.Settings.CallSign == "Crew " + slot,
                    "Mission-selected crew reaches the actual worker/settings path: " + slot);
                check(Settings.Load(Ctx.SettingsPath).ActiveCrewProfile == slot, "Crew selection is persisted before publication: " + slot);
            }
            json.Serialize(Ctx.Settings);
            var baseline = json.Serialize(Ctx.Settings);
            foreach (var value in new[] { 0d, -1d, 6d, .5, 2.2, 4.9, double.NaN, double.PositiveInfinity, double.MaxValue })
            {
                Say.OnWatch(SimLink.VarCrewProfile, 1, value, false);
                check(json.Serialize(Ctx.Settings) == baseline, "Unset or invalid crew sample leaves the last selection: " + value);
            }
            // Livery priority is evaluated by the mission, which publishes the chosen slot.
            // The application must not independently reinterpret livery/global values.
            Say.OnWatch("L:LIVERY_CREWPROFILE", 0, 5, false);
            Say.OnWatch("L:LIVERY_ACTIVATION", 0, 1, false);
            check(Ctx.Settings.ActiveCrewProfile == 1, "The app does not invent a second livery-selection authority");
            Say.OnWatch(SimLink.VarCrewProfile, 1, 5, false);
            check(Ctx.Settings.ActiveCrewProfile == 5, "The mission's resulting livery crew is consumed");
            check(!SimLink.Connected && Ctx.Player == null, "Crew contract starts no simulator or audio session");
        }
        finally { Ctx.Settings = current; Ctx.Voices = voices; Ctx.BaseDir = baseDir; Ctx.CrewProfileChange = callback; Ctx.Log = logger; field.SetValue(null, preferences); Say.ResetSession(); }
    }
}
