using System;
using System.Collections.Generic;
using System.Threading;
using HPGMissionCompanion;

// Issue 168: the VOX glitch of the intercom. The mission publishes L:HMC_VOX_DUR and a counter L:HMC_VOX_SEQ; a new counter value plays the noise of the keyed intercom for DUR ms,
// no voice (the renderer of the player must never be called), only while the intercom is powered, never for the value at load or a repeat.
internal static class VoxBurstTests
{
    internal static void Run(Action<bool, string> check)
    {
        var settings = Ctx.Settings; var voices = Ctx.Voices; var logger = Ctx.Log; var player = Ctx.Player;
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize();
            Ctx.Voices = new List<VoiceInfo>();
            var log = new List<string>(); Ctx.Log = text => { lock (log) log.Add(text); };
            Say.ResetSession();
            var radio = Ctx.Settings.Radio; radio.NoiseLevel = 50; radio.AmbientOn = false;
            var output = new List<byte[]>(); var rendered = 0;
            var p = new Player(() => 0, (plan, text) => { rendered++; return new byte[44]; }, (lane, bytes) => { lock (output) output.Add(bytes); });
            Ctx.Player = p;
            Say.OnWatch(SimLink.CtxValid, 0, 1, true);
            Say.OnWatch(SimLink.CtxHeliOff, 0, 0, true);
            Say.OnWatch(SimLink.CtxRadio, 0, 1, true);

            Say.OnWatch(SimLink.VoxDur, 0, 1500, true);
            Say.OnWatch(SimLink.VoxSeq, 0, 5, true);
            Drain(p, output, 0);
            check(output.Count == 0, "VOX: the counter value at load is not a burst");

            Say.OnWatch(SimLink.VoxSeq, 5, 6, false);
            Drain(p, output, 1);
            check(output.Count == 1 && rendered == 0, "VOX: a new counter value plays one burst and never calls the voice renderer");
            if (output.Count == 1)
            {
                double ms = (output[0].Length - 44) / 2 / 22050.0 * 1000;
                check(Math.Abs(ms - 1500) < 120, "VOX: the burst lasts the duration published by the mission (" + ms.ToString("0") + " ms for 1500)");
                double sum = 0; int n = (output[0].Length - 44) / 2;
                for (int i = 0; i < n; i++) { double x = BitConverter.ToInt16(output[0], 44 + i * 2); sum += x * x; }
                check(n > 0 && Math.Sqrt(sum / n) > 5, "VOX: the burst is audible noise (intercom hiss), not silence");
            }

            output.Clear();
            Say.OnWatch(SimLink.VoxSeq, 6, 6, false);
            Say.OnWatch(SimLink.VoxSeq, 6, 0, false);
            Drain(p, output, 0);
            check(output.Count == 0, "VOX: a repeat and a reset of the counter are not bursts");

            Say.OnWatch(SimLink.VoxDur, 1500, 800, false);
            Say.OnWatch(SimLink.VoxSeq, 0, 1, false);
            Drain(p, output, 1);
            check(output.Count == 1, "VOX: the next burst plays after a reset, with the new duration");

            output.Clear();
            Say.OnWatch(SimLink.CtxRadio, 1, 0, false);
            Say.OnWatch(SimLink.CtxHeliOff, 0, 1, false);
            Say.OnWatch(SimLink.VoxSeq, 1, 2, false);
            Drain(p, output, 0);
            check(output.Count == 0 && log.Exists(l => l.Contains("[VOX]") && l.Contains("not powered")), "VOX: with the intercom not powered the burst is not played and the log says why");
        }
        finally { Ctx.Settings = settings; Ctx.Voices = voices; Ctx.Log = logger; Ctx.Player = player; }
    }

    // the burst is queued from a pool thread: wait for it (up to 2 s), then let every lane play what it has
    static void Drain(Player p, List<byte[]> output, int expected)
    {
        var end = DateTime.UtcNow.AddSeconds(expected > 0 ? 2 : 0.4);
        while (DateTime.UtcNow < end) { Thread.Sleep(20); if (expected > 0 && !p.Idle()) break; }
        for (var lane = 0; lane < Lanes.Count; lane++) p.ProcessNext(lane);
    }
}
