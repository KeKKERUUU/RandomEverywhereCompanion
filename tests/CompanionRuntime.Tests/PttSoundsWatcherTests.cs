using System;
using System.Collections.Generic;
using System.Linq;
using HPGMissionCompanion;

// Issue 151: the push to talk sounds play with the voice commands off, on power only (battery master or GPCP switch), and never twice with the speech controller.
// No sound card, simulator or keyboard is touched.
internal static class PttSoundsWatcherTests
{
    sealed class Link : IMissionSpeechTransport
    {
        public readonly Dictionary<string, double> Values = new Dictionary<string, double>();
        public Func<long> Now;
        public MissionSpeechSnapshot Read() { return new MissionSpeechSnapshot { Connected = true, ReceivedAt = Now(), Values = new Dictionary<string, double>(Values) }; }
        public void Publish(IReadOnlyList<MissionSpeechWrite> request) { }
    }

    internal static void Run(Action<bool, string> check)
    {
        long time = 1000;
        Func<long> clock = () => time;
        var originalSettings = Ctx.Settings; var originalAudio = Ctx.AudioDir;
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RE-PttW-" + Guid.NewGuid().ToString("N"));
        Ctx.Settings = new Settings(); Ctx.AudioDir = folder;
        var sounds = new List<string>();
        PttFeedback.Sink = (file, level) => sounds.Add(file);
        PttFeedback.Master = () => 100;
        var link = new Link { Now = clock };
        bool key = false;
        try
        {
            SpeechController.Stop();
            PttSoundsWatcher.StartCore(link, clock, binding => key, false);
            Action<bool> press = down => { key = down; time += 50; PttSoundsWatcher.Tick(); };
            link.Values[SimLink.CtxRadio] = 0; link.Values[SimLink.CtxPower] = 0; link.Values[SimLink.CtxCarls] = 0;
            press(true); press(false);
            check(sounds.SequenceEqual(new[] { "click.wav" }), "Without battery and GPCP switch only the click of the press sounds (voice commands off)");
            sounds.Clear();
            link.Values[SimLink.CtxRadio] = 1;
            press(true); press(false);
            check(sounds.SequenceEqual(new[] { "click.wav", "squelch.wav" }), "Press and release sound with the battery on, the voice commands off and the CARLS not connected");
            sounds.Clear();
            link.Values[SimLink.CtxRadio] = 0; link.Values[SimLink.CtxPower] = 1;
            press(true); press(false);
            check(sounds.Count == 2, "The GPCP switch alone is enough power");
            sounds.Clear();
            Ctx.Settings.Ptt.Enabled = false;
            press(true); press(false);
            check(sounds.Count == 0, "The option that turns the feedback sounds off silences the watcher too");
            Ctx.Settings.Ptt.Enabled = true;
            PttSoundsWatcher.Stop();
            check(!PttSoundsWatcher.Running, "Stop ends the watcher");
        }
        finally
        {
            PttSoundsWatcher.Stop(); PttFeedback.Sink = null; Ctx.Settings = originalSettings; Ctx.AudioDir = originalAudio;
            try { if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); } catch (Exception) { }
        }
    }
}
