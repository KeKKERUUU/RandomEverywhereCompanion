using System;
using System.Collections.Generic;
using System.IO;
using HPGMissionCompanion;

// Issue 118: the sounds of the push to talk. The generated click and squelch have the shape the user expects (a very short click, a burst of noise and not a tone),
// a pre-roll of silence protects a short sound from the device start-up, and every edge writes the reason of what was played or not.
internal static class PttSoundFilesTests
{
    internal static void Run(Action<bool, string> require)
    {
        var audio = Ctx.AudioDir; var log = Ctx.Log; var settings = Ctx.Settings; var sink = PttFeedback.Sink;
        var root = Path.Combine(Path.GetTempPath(), "rae-tests-ptt-" + Guid.NewGuid().ToString("N"));
        try
        {
            Ctx.AudioDir = root;
            PttFeedback.EnsureFiles();
            double clickMs, squelchMs, squelchCrossings, toneCrossings, squelchRms;
            Measure(Path.Combine(PttFeedback.Folder, "click.wav"), out clickMs, out _, out _);
            Measure(Path.Combine(PttFeedback.Folder, "squelch.wav"), out squelchMs, out squelchCrossings, out squelchRms);
            Measure(Path.Combine(PttFeedback.Folder, "beep1.wav"), out _, out toneCrossings, out _);
            require(clickMs >= 15 && clickMs <= 30, "The generated click is a very short sound: " + clickMs + " ms");
            require(squelchMs >= 80 && squelchMs <= 150, "The generated squelch lasts 80-150 ms: " + squelchMs + " ms");
            require(squelchCrossings > 0.25 && squelchCrossings > toneCrossings * 2, "The squelch is noise, not a tone (zero crossings per sample " + squelchCrossings.ToString("0.00") + " against " + toneCrossings.ToString("0.00") + " of a beep)");
            require(squelchRms > 500, "The squelch is not silent: rms " + squelchRms.ToString("0"));

            var wav = File.ReadAllBytes(Path.Combine(PttFeedback.Folder, "click.wav"));
            var plain = SyntheticNotificationAudio.Render(wav, 100, 100).Length;
            var rolled = SyntheticNotificationAudio.Render(wav, 100, 100, PttFeedback.PreRollMs).Length;
            var expected = PttFeedback.PreRollMs * 22050 / 1000 * 2;
            require(Math.Abs(rolled - plain - expected) <= 64, "The pre-roll adds " + PttFeedback.PreRollMs + " ms of silence before the sound: " + (rolled - plain) + " bytes");

            var lines = new List<string>();
            Ctx.Log = line => lines.Add(line);
            Ctx.Settings = new Settings();
            Ctx.Settings.Ptt.Enabled = true; Ctx.Settings.Ptt.Press = "Click"; Ctx.Settings.Ptt.Release = "Squelch"; Ctx.Settings.Ptt.Squelch = true; Ctx.Settings.Ptt.Sidetone = false;
            PttFeedback.Sink = (file, level) => { };
            PttFeedback.OnPress(true); PttFeedback.OnRelease(true);
            require(lines.Exists(l => l.StartsWith("[PTT] press: sound click.wav")) && lines.Exists(l => l.StartsWith("[PTT] release: sound squelch.wav")), "Every edge logs the sound it chose");
            lines.Clear();
            PttFeedback.OnPress(false); PttFeedback.OnRelease(false);
            require(lines.Exists(l => l.Contains("[PTT] press: click only, no power or no simulator data")) && lines.Exists(l => l.Contains("[PTT] release: no sound, no power or no simulator data")), "A silent edge logs why");
            require(SpeechController.RadioReason(null, 0).Contains("no snapshot"), "The decision names its reason");
            // Issue 118: the sounds of the push to talk need power only; CARLS 0 (not connected to the dispatcher group) must not silence them.
            Func<double, double, double, long, MissionSpeechSnapshot> snap = (battery, gpcp, carls, at) => new MissionSpeechSnapshot { Connected = true, ReceivedAt = at, Values = new Dictionary<string, double> { { SimLink.CtxRadio, battery }, { SimLink.CtxPower, gpcp }, { SimLink.CtxCarls, carls } } };
            require(SpeechController.PttSoundsCanPlay(snap(1, 0, 0, 1000), 1000), "Battery on and CARLS 0: the push to talk sounds play");
            require(SpeechController.PttSoundsCanPlay(snap(0, 1, 0, 1000), 1000), "GPCP switch on and CARLS 0: the push to talk sounds play");
            require(!SpeechController.PttSoundsCanPlay(snap(0, 0, 1, 1000), 1000), "No power: no sound, whatever CARLS says");
            require(!SpeechController.PttSoundsCanPlay(snap(1, 0, 1, 1000), 3000), "A stale snapshot: no sound");
            require(!SpeechController.PttSoundsCanPlay(new MissionSpeechSnapshot(), 0), "No simulator link: no sound");
        }
        finally
        {
            Ctx.AudioDir = audio; Ctx.Log = log; Ctx.Settings = settings; PttFeedback.Sink = sink;
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // 16 bit mono PCM written by the program: duration in ms, zero crossings per sample, rms
    static void Measure(string path, out double ms, out double crossingsPerSample, out double rms)
    {
        var bytes = File.ReadAllBytes(path);
        var count = (bytes.Length - 44) / 2;
        int crossings = 0; double sum = 0; short previous = 0;
        for (int i = 0; i < count; i++)
        {
            var sample = (short)(bytes[44 + i * 2] | (bytes[45 + i * 2] << 8));
            if (i > 0 && (previous < 0) != (sample < 0)) crossings++;
            sum += (double)sample * sample; previous = sample;
        }
        ms = count * 1000.0 / 22050; crossingsPerSample = count > 1 ? crossings / (double)(count - 1) : 0; rms = count > 0 ? Math.Sqrt(sum / count) : 0;
    }
}
