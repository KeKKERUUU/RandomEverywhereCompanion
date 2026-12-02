using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;
using NAudio.Wave;

internal static class FeedbackTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var savedAlertLevel = NewDispatchAlerts.Level;
        var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
        check(serializer.Deserialize<RuntimePreferences>("{}").DispatchAlertLevel == 100, "Old preferences preserve dispatch volume");
        check(serializer.Deserialize<RuntimePreferences>(serializer.Serialize(new RuntimePreferences { DispatchAlertLevel = 23 })).DispatchAlertLevel == 23, "Dispatch volume persists independently");
        try
        {
            foreach (int level in new[] { 0, 20, 100 })
            {
                NewDispatchAlerts.Level = level;
                check(Math.Abs(NewDispatchAlerts.Gain("AND.NEW.DISPATCH.wav") - level / 100f) < .0001, "Dispatch gain at " + level);
                check(Math.Abs(NewDispatchAlerts.Gain("recorded.wav", "L:MISSION_DISPATCHED") - level / 100f) < .0001, "Recorded dispatch gain at " + level);
                check(NewDispatchAlerts.Gain("crew.wav") == 1 && NewDispatchAlerts.Gain("radio-beep.wav") == 1, "Crew and radio gain unaffected at " + level);
            }
            NewDispatchAlerts.Level = -10;
            check(NewDispatchAlerts.Gain("AND.NEW.DISPATCH1.wav") == 0, "Dispatch gain clamps negative settings");
            NewDispatchAlerts.Level = 200;
            check(NewDispatchAlerts.Gain("AND.Inside.TabletAlarm2.wav") == 1, "Dispatch gain clamps excessive settings");
        }
        finally { NewDispatchAlerts.Level = savedAlertLevel; }
        foreach (bool floating in new[] { false, true })
        {
            byte[] input;
            using (var stream = new MemoryStream())
            {
                using (var writer = new WaveFileWriter(stream, floating ? WaveFormat.CreateIeeeFloatWaveFormat(44100, 2) : new WaveFormat(44100, 16, 2)))
                    for (int i = 0; i < 80; i++) writer.WriteSample(i % 2 == 0 ? 0.5f : -0.25f);
                input = stream.ToArray();
            }
            var rendered = SyntheticNotificationAudio.Render(input, 20, 50);
            using (var reader = new WaveFileReader(new MemoryStream(rendered)))
            {
                float[] samples = new float[80];
                var count = reader.ToSampleProvider().Read(samples, 0, samples.Length);
                check(count == 80 && reader.WaveFormat.Channels == 2 && Math.Abs(samples[0] - 0.05) < 0.001 && Math.Abs(samples[1] + 0.025) < 0.001,
                    "Notification gain preserves stereo and scales " + (floating ? "float" : "PCM16"));
            }
            using (var reader = new WaveFileReader(new MemoryStream(SyntheticNotificationAudio.Render(input, 0, 100))))
            {
                float[] samples = new float[80]; reader.ToSampleProvider().Read(samples, 0, 80);
                check(samples.All(value => value == 0), "Notification mute is exact silence");
            }
        }
        var previousRoot = Ctx.BaseDir; var previousSettings = Ctx.Settings;
        try
        {
            Ctx.BaseDir = Path.Combine(root, "feedback"); Ctx.Settings = new Settings(); Ctx.Settings.Normalize();
            Directory.CreateDirectory(Ctx.PiperVoicesDir);
            string model = Path.Combine(Ctx.PiperVoicesDir, "test.onnx");
            File.WriteAllText(model, "model"); File.WriteAllText(model + ".json", "config");
            string other = Path.Combine(Ctx.PiperVoicesDir, "other.onnx"); File.WriteAllText(other, "other");
            string engine = Path.Combine(Ctx.BaseDir, "piper.exe"); File.WriteAllText(engine, "engine");
            var actor = Ctx.Settings.Languages.First().Value.Actors[0]; actor.Voice = "piper:test:speaker";
            bool blocked = false; try { PiperVoiceRemoval.Remove("test"); } catch (InvalidOperationException) { blocked = true; }
            check(blocked && File.Exists(model), "Assigned model including multi-speaker voices cannot be removed");
            actor.Voice = "";
            PiperVoiceRemoval.Remove("test");
            check(!File.Exists(model) && !File.Exists(model + ".json") && File.Exists(other) && File.Exists(engine), "Voice removal preserves other voices and Piper engine");
            blocked = false; try { PiperVoiceRemoval.Remove("../escape"); } catch (InvalidDataException) { blocked = true; }
            check(blocked, "Voice removal rejects path traversal");
            Directory.CreateDirectory(VoicePacks.Dir);
            string xml = Path.Combine(VoicePacks.Dir, "TEST.xml");
            const string original = "<voicepack name=\"TEST\" language=\"EN\" version=\"1\"><message key=\"READY\"><o>Ready {0}.</o></message></voicepack>";
            File.WriteAllText(xml, original);
            var pack = VoicePacks.Load(xml);
            check(pack.Messages.ContainsKey("READY"), "Variant fixture loads real pack parser");
            CustomTextVariants.Save(pack, "READY", new[] { "Ready {0}.", "Standing by {0}." });
            CustomTextVariants.Apply(pack);
            check(pack.Messages["READY"].Options.Count == 2 && File.ReadAllText(xml) == original, "Custom variants apply without modifying original pack");
            blocked = false; try { CustomTextVariants.Save(pack, "READY", new[] { "Missing parameter" }); } catch (InvalidDataException) { blocked = true; }
            check(blocked, "Custom variants preserve placeholders");
            var grouped = new PackMessage { Group = "conversation" };
            grouped.Options.Add("Ready");
            blocked = false; try { CustomTextVariants.Validate(grouped, new[] { "Ready", "Another" }); } catch (InvalidDataException) { blocked = true; }
            check(blocked, "Conversation variants preserve paired option counts");
            CustomTextVariants.Validate(grouped, new[] { "Standing by" });
            check(true, "Conversation responses can be edited without changing their count");
            File.WriteAllText(xml, original.Replace("Ready {0}.", "Updated {0}."));
            pack = VoicePacks.Load(xml); CustomTextVariants.Apply(pack);
            check(pack.Messages["READY"].Options.Single() == "Updated {0}.", "Conflicting variants do not overwrite updated base text");
        }
        finally { Ctx.BaseDir = previousRoot; Ctx.Settings = previousSettings; }
    }
}
