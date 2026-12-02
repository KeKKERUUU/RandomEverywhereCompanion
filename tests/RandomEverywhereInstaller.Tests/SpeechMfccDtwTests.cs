using System.Diagnostics;
using RandomEverywhereInstaller.Speech;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static byte[] AcousticSignal(int command, int variant, double speed = 1)
    {
        int samples = (int)(16000 * 0.65 * speed);
        var pcm = new byte[samples * 2];
        double phase = 0;
        for (int n = 0; n < samples; n++)
        {
            double t = (double)n / samples;
            double frequency = 180 + command * 190 + 35 * Math.Sin(t * Math.PI * (command % 3 + 1)) + variant * 0.4;
            phase += 2 * Math.PI * frequency / 16000;
            double envelope = Math.Sin(Math.PI * t) * Math.Sin(Math.PI * t);
            double sound = envelope * (Math.Sin(phase) + 0.28 * Math.Sin(phase * (2.5 + command * 0.13)));
            short value = (short)(sound * (7000 + variant * 20));
            pcm[2 * n] = (byte)value; pcm[2 * n + 1] = (byte)(value >> 8);
        }
        return pcm;
    }
    private static void MfccDtwPortable()
    {
        var templates = Enumerable.Range(0, 4).SelectMany(c => Enumerable.Range(0, 3).Select(v =>
            new SpeechMfccDtw.Template { Action = "command" + c, Frames = SpeechMfccDtw.Extract(AcousticSignal(c, v)) })).ToArray();
        True(templates.All(t => SpeechMfccDtw.Valid(t.Frames)), "MFCC yields finite bounded 13-coefficient sequences");
        Equal(0.0, SpeechMfccDtw.Distance(templates[0].Frames, templates[0].Frames));
        var model = SpeechMfccDtw.Train(templates);
        int correct = 0;
        foreach (var c in Enumerable.Range(0, 4))
        {
            var result = model.Match(SpeechMfccDtw.Extract(AcousticSignal(c, 7, 1.08)));
            if (result.Accepted && result.Action == "command" + c) correct++;
        }
        Equal(4, correct);
        False(model.Match(SpeechMfccDtw.Extract(new byte[16000])).Accepted, "Silence is not a known acoustic command");
        var random = new Random(12); var noise = new byte[16000]; random.NextBytes(noise);
        False(model.Match(SpeechMfccDtw.Extract(noise)).Accepted, "Unrelated broadband noise fails acoustic distance/margin gates");
        False(SpeechMfccDtw.Valid(SpeechMfccDtw.Extract(new byte[SpeechMfccDtw.MaxPcmBytes + 2])), "Oversized audio never enters MFCC processing");
        var ambiguous = templates.Take(3).Concat(templates.Take(3).Select(t => new SpeechMfccDtw.Template { Action = "other", Frames = t.Frames })).ToArray();
        False(SpeechMfccDtw.Train(ambiguous).Match(templates[0].Frames).Accepted, "Acoustically indistinguishable actions are rejected instead of selected arbitrarily");
        var changed = templates.Select(t => new SpeechMfccDtw.Template { Action = t.Action, Frames = t.Frames.Select(r => r.ToArray()).ToArray() }).ToArray();
        changed[0].Frames[0][0] = float.NaN;
        bool rejected = false; try { SpeechMfccDtw.Train(changed); } catch (ArgumentException) { rejected = true; }
        True(rejected, "Corrupted coefficients cannot become a model");
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        using var measured = Process.GetCurrentProcess(); double cpu = measured.TotalProcessorTime.TotalMilliseconds;
        var timer = Stopwatch.StartNew();
        for (int n = 0; n < 12; n++) model.Match(SpeechMfccDtw.Extract(AcousticSignal(n % 4, n + 10, 0.95)));
        measured.Refresh();
        Console.WriteLine(FormattableString.Invariant($"MEASURE MFCC-DTW synthetic-only: commands=4; training=3 each; held-out correct={correct}/4; negative false accepts=0/2; repeats=12; wall_ms={timer.Elapsed.TotalMilliseconds:F1}; cpu_ms={measured.TotalProcessorTime.TotalMilliseconds - cpu:F1}; allocated_bytes={GC.GetAllocatedBytesForCurrentThread() - allocated}; model_payload_bytes={model.PayloadBytes}; working_set_bytes={measured.WorkingSet64}. This is generated signal coverage, not user-speech or Vosk accuracy evidence."));
    }
}
