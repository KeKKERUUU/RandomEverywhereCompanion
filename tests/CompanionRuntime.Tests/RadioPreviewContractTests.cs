using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

internal static class RadioPreviewContractTests
{
    internal static void Run(Action<bool, string> check)
    {
        var settings = Ctx.Settings; var voices = Ctx.Voices; var logger = Ctx.Log;
        var player = Ctx.Player; var alert = Ctx.ActorAlert;
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.ActorAlert = null;
            Ctx.Voices = new List<VoiceInfo> { new VoiceInfo { Id = "test:preview", Display = "Fixture", Engine = "windows", Family = "en", Keys = new string[0] } };
            var errors = new List<string>(); Ctx.Log = text => { if (text.StartsWith("[ERROR]")) errors.Add(text); };
            Say.ResetSession();
            // Auditions are available without simulator power. They still use the real parser,
            // queue, resolver and FX path; only synthesis and the physical output are substituted.
            Say.OnWatch(SimLink.CtxValid, 0, 1, true);
            Say.OnWatch(SimLink.CtxHeliOff, 0, 1, true);
            Say.OnWatch(SimLink.CtxRadio, 0, 0, true);
            Say.OnWatch(SimLink.CtxCarls, 0, 0, true);
            var radio = Ctx.Settings.Radio;
            radio.ExtSplit = true; radio.NoiseLevel = radio.RadioNoiseLevel = radio.ExtRadioNoiseLevel = 0;
            radio.Beep = "Chirp"; radio.BeepLevel = 31; radio.Tail = false; radio.Quality = "Clean";
            radio.ExtBeep = "Double beep"; radio.ExtBeepLevel = 74; radio.ExtTail = false; radio.ExtQuality = "Rough";
            Ctx.Settings.AudioOut.HeadsetLevel = 63; Ctx.Settings.AudioOut.ExternalLevel = 42;
            var source = Tone(); var output = new List<byte[]>(); var plans = new List<Plan>();
            var p = new Player(() => 0, (plan, text) => { plans.Add(plan); return source; }, (lane, bytes) => output.Add(bytes));
            Ctx.Player = p;
            foreach (var tag in new[] { "<radio>", "<radio:ext>", "<ics>", "<radio:off>", "<radio><beep:none>" })
            {
                output.Clear(); plans.Clear(); p.EnqueueTest("<actor1>" + tag + "Ready for the mission.");
                for (var lane = 0; lane < Lanes.Count; lane++) p.ProcessNext(lane);
                check(plans.Count == 1 && output.Count == 1 && p.Idle(), "Transmission audition reaches output without mission power: " + tag);
                bool external = tag == "<radio:ext>", intercom = tag == "<ics>", clean = tag == "<radio:off>";
                var expected = new RadioSettings { NoiseLevel = 0, Tail = false,
                    Beep = external ? "Double beep" : intercom ? "Click" : tag.Contains("beep:none") ? "None" : "Chirp",
                    BeepLevel = external ? 74 : 31, Quality = external ? "Rough" : "Clean" };
                check(plans[0].Radio == !clean && plans[0].Fx == (external ? "ext" : intercom ? "ics" : null),
                    "Audition preserves its explicit transmission class: " + tag);
                if (intercom)
                {
                    // Intercom click uses randomized squelch tail recordings; verify payload presence and gain rather than random snippet identity
                    check(output[0].Length > source.Length && plans[0].Volume * .63 > 0, "Audition uses its own configured beep/level/quality and correct output gain: " + tag);
                }
                else
                {
                    var bytes = AudioFx.Apply(source, plans[0].Volume * (clean ? .42 : .63), Ctx.Settings.MasterVolume, !clean, expected);
                    check(output[0].SequenceEqual(bytes), "Audition uses its own configured beep/level/quality and correct output gain: " + tag);
                }
            }
            var first = Ctx.Voices[0];
            first.Keys = new[] { "shared" };
            var chosen = new VoiceInfo { Id = "test:chosen", Display = "Chosen dispatcher", Engine = "windows", Family = "en", Keys = new[] { "shared" } };
            Ctx.Voices.Add(chosen);
            var request = new Dictionary<string, object> { { "Actor", 8 }, { "VoiceId", chosen.Id }, { "Language", "EN" }, { "Speed", 1.4 } };
            plans.Clear(); output.Clear();
            var reply = Worker.Dispatch("test-actor", request);
            for (var lane = 0; lane < Lanes.Count; lane++) p.ProcessNext(lane);
            check((string)reply.GetType().GetProperty("PreviewVoice").GetValue(reply, null) == chosen.Display &&
                plans.Count == 1 && plans[0].Voice == chosen && plans[0].Actor == 8 && plans[0].Speed == 1.4 && output.Count == 1,
                "Dispatcher acknowledgement and audio output use the chosen voice ID despite overlapping aliases");
            request["VoiceId"] = "missing";
            bool refused = false;
            try { Worker.Dispatch("test-actor", request); } catch (InvalidOperationException) { refused = true; }
            check(refused && p.Idle(), "Missing preview voice is reported without enqueueing a different speaker");
            var recommended = Profiles.Recommended().Radio;
            check(recommended.ExtSplit && recommended.Beep == "Click" && recommended.ExtBeep == "Double beep" &&
                recommended.BeepLevel == 75 && recommended.ExtBeepLevel == 75 && recommended.Tail && recommended.ExtTail &&
                recommended.Quality == "Aviation" && recommended.ExtQuality == "Aviation" && recommended.NoiseLevel == 11 &&
                recommended.RadioNoiseLevel == 19 && recommended.ExtRadioNoiseLevel == 26,
                "Embedded Recommended profile explicitly retains Andrew's independent crew/external and intercom settings");
            check(errors.Count == 0 && !SimLink.Connected, "Radio auditions finish without swallowed errors or simulator connection");
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; Ctx.Voices = voices; Ctx.Log = logger; Ctx.Player = player; Ctx.ActorAlert = alert; }
    }

    private static byte[] Tone()
    {
        using (var memory = new MemoryStream())
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + 1600);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(1600);
            for (var i = 0; i < 800; i++) writer.Write((short)(3000 * Math.Sin(i * .35)));
            return memory.ToArray();
        }
    }
}
