#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace RandomEverywhereInstaller.Speech
{
    // Fixed 16 kHz PCM16 frontend. No model service, GPU, FFT package or worker pool.
    internal static class SpeechMfccDtw
    {
        internal const string Version = "mfcc-dtw-16k-25ms-10ms-26mel-c1to13-pool96-v1";
        internal const int Coefficients = 13, MaxFrames = 96, MaxTemplates = 192, MaxPcmBytes = 192000;
        const int Window = 400, Hop = 160, FftSize = 512, Filters = 26;
        static readonly double[] window = Enumerable.Range(0, Window).Select(n => 0.54 - 0.46 * Math.Cos(2 * Math.PI * n / (Window - 1))).ToArray();
        static readonly double[,] filters = MakeFilters();
        static readonly double[,] dct = MakeDct();
        internal sealed class Template { public string Action; public float[][] Frames; }
        internal sealed class Result
        {
            public string Action = "";
            public double Distance, Limit, Margin;
            public bool Accepted;
            public int Milliseconds;
        }
        internal sealed class Model
        {
            internal Template[] Templates;
            internal double[] Mean, Scale;
            internal Dictionary<string, double> Limits;
            internal long PayloadBytes { get { return Templates.Sum(t => (long)t.Frames.Length * Coefficients * sizeof(float)) + Coefficients * 2 * sizeof(double); } }
            internal Result Match(float[][] raw)
            {
                var timer = Stopwatch.StartNew();
                var result = new Result { Distance = double.PositiveInfinity };
                if (!Valid(raw)) return result;
                var query = Normalize(raw, Mean, Scale);
                var scores = new List<KeyValuePair<string, double>>();
                foreach (var group in Templates.GroupBy(t => t.Action))
                {
                    var distances = group.Select(t => Distance(query, t.Frames)).OrderBy(v => v).Take(2).ToArray();
                    scores.Add(new KeyValuePair<string, double>(group.Key, distances.Length < 2 ? double.PositiveInfinity : (distances[0] + distances[1]) / 2));
                    if (timer.ElapsedMilliseconds > 1500) return new Result { Milliseconds = (int)timer.ElapsedMilliseconds }; // finite work, never a partial winner
                }
                var ranked = scores.OrderBy(p => p.Value).ToArray();
                if (ranked.Length == 0) return result;
                double limit;
                result.Distance = ranked[0].Value; result.Action = ranked[0].Key;
                result.Limit = Limits.TryGetValue(result.Action, out limit) ? limit : 0;
                double other = ranked.Length > 1 ? ranked[1].Value : double.PositiveInfinity;
                result.Margin = other - result.Distance;
                result.Accepted = result.Limit > 0 && result.Distance <= result.Limit && result.Margin >= 0.08 && other >= result.Distance * 1.18;
                result.Milliseconds = (int)timer.ElapsedMilliseconds;
                return result;
            }
        }
        internal static bool Valid(float[][] frames)
        {
            return frames != null && frames.Length >= 4 && frames.Length <= MaxFrames && frames.All(f => f != null && f.Length == Coefficients && f.All(v => !float.IsNaN(v) && !float.IsInfinity(v)));
        }
        internal static float[][] Extract(byte[] pcm)
        {
            if (pcm == null || pcm.Length < Window * 2 || pcm.Length > MaxPcmBytes || (pcm.Length & 1) != 0) return Array.Empty<float[]>();
            int count = 1 + (pcm.Length / 2 - Window) / Hop;
            var raw = new float[count][]; var re = new double[FftSize]; var im = new double[FftSize]; var energies = new double[Filters];
            for (int frame = 0; frame < count; frame++)
            {
                Array.Clear(re, 0, re.Length); Array.Clear(im, 0, im.Length);
                int start = frame * Hop;
                for (int n = 0; n < Window; n++)
                {
                    int at = 2 * (start + n);
                    double value = (short)(pcm[at] | pcm[at + 1] << 8) / 32768.0;
                    double previous = at == 0 ? 0 : (short)(pcm[at - 2] | pcm[at - 1] << 8) / 32768.0;
                    re[n] = (value - 0.97 * previous) * window[n];
                }
                Fft(re, im);
                for (int mel = 0; mel < Filters; mel++)
                {
                    double energy = 0;
                    for (int bin = 0; bin <= FftSize / 2; bin++) energy += filters[mel, bin] * (re[bin] * re[bin] + im[bin] * im[bin]) / FftSize;
                    energies[mel] = Math.Log(Math.Max(1e-12, energy));
                }
                raw[frame] = new float[Coefficients];
                for (int coefficient = 0; coefficient < Coefficients; coefficient++)
                {
                    double value = 0;
                    for (int mel = 0; mel < Filters; mel++) value += energies[mel] * dct[coefficient, mel];
                    raw[frame][coefficient] = (float)value;
                }
            }
            // Average adjacent frames instead of dropping the ends of a long command. DTW storage/work remain bounded.
            if (count <= MaxFrames) return raw;
            var pooled = new float[MaxFrames][];
            for (int n = 0; n < pooled.Length; n++)
            {
                int from = n * count / MaxFrames, to = (n + 1) * count / MaxFrames;
                pooled[n] = new float[Coefficients];
                for (int frame = from; frame < to; frame++) for (int c = 0; c < Coefficients; c++) pooled[n][c] += raw[frame][c] / (to - from);
            }
            return pooled;
        }
        internal static Model Train(Template[] templates)
        {
            if (templates == null || templates.Length == 0 || templates.Length > MaxTemplates || templates.Any(t => t == null || string.IsNullOrEmpty(t.Action) || !Valid(t.Frames)) ||
                templates.GroupBy(t => t.Action).Any(g => g.Count() != 3)) throw new ArgumentException("Exactly three bounded acoustic examples per command are required.");
            var mean = new double[Coefficients]; var scale = new double[Coefficients];
            int count = templates.Sum(t => t.Frames.Length);
            foreach (var t in templates) foreach (var row in t.Frames) for (int c = 0; c < Coefficients; c++) mean[c] += row[c] / count;
            foreach (var t in templates) foreach (var row in t.Frames) for (int c = 0; c < Coefficients; c++) scale[c] += (row[c] - mean[c]) * (row[c] - mean[c]) / count;
            for (int c = 0; c < Coefficients; c++) scale[c] = Math.Max(0.5, Math.Sqrt(scale[c]));
            var normalized = templates.Select(t => new Template { Action = t.Action, Frames = Normalize(t.Frames, mean, scale) }).ToArray();
            var limits = new Dictionary<string, double>(); var timer = Stopwatch.StartNew();
            foreach (var group in normalized.GroupBy(t => t.Action))
            {
                var own = group.ToArray(); double intra = 0;
                foreach (var one in own) intra = Math.Max(intra, own.Where(t => !ReferenceEquals(t, one)).Average(t => Distance(one.Frames, t.Frames)));
                // Absolute acceptance plus runner-up separation are both required. Cross-command ambiguity is rejected at inference.
                limits[group.Key] = Math.Min(2.0, Math.Max(0.20, intra * 1.5 + 0.08));
                if (timer.ElapsedMilliseconds > 1500) throw new TimeoutException("Acoustic calibration work budget exceeded.");
            }
            return new Model { Templates = normalized, Mean = mean, Scale = scale, Limits = limits };
        }
        internal static float[][] Normalize(float[][] frames, double[] mean, double[] scale)
        {
            return frames.Select(row => Enumerable.Range(0, Coefficients).Select(c => (float)((row[c] - mean[c]) / scale[c])).ToArray()).ToArray();
        }
        internal static double Distance(float[][] a, float[][] b)
        {
            if (!Valid(a) || !Valid(b) || a.Length > b.Length * 2 || b.Length > a.Length * 2) return double.PositiveInfinity;
            var before = Enumerable.Repeat(double.PositiveInfinity, b.Length + 1).ToArray(); var current = new double[b.Length + 1];
            var priorSteps = new int[b.Length + 1]; var steps = new int[b.Length + 1]; before[0] = 0;
            int band = Math.Max(6, (int)Math.Ceiling(b.Length * 0.20));
            for (int i = 1; i <= a.Length; i++)
            {
                for (int j = 0; j < current.Length; j++) { current[j] = double.PositiveInfinity; steps[j] = 0; }
                int center = (int)Math.Round((double)i * b.Length / a.Length);
                for (int j = Math.Max(1, center - band); j <= Math.Min(b.Length, center + band); j++)
                {
                    double local = 0;
                    for (int c = 0; c < Coefficients; c++) { double delta = a[i - 1][c] - b[j - 1][c]; local += delta * delta / Coefficients; }
                    double best = before[j - 1]; int length = priorSteps[j - 1];
                    if (before[j] < best) { best = before[j]; length = priorSteps[j]; }
                    if (current[j - 1] < best) { best = current[j - 1]; length = steps[j - 1]; }
                    current[j] = local + best; steps[j] = length + 1;
                }
                var swap = before; before = current; current = swap;
                var swapSteps = priorSteps; priorSteps = steps; steps = swapSteps;
            }
            return Math.Sqrt(before[b.Length] / Math.Max(1, priorSteps[b.Length]));
        }
        static double[,] MakeFilters()
        {
            Func<double, double> mel = hz => 2595 * Math.Log10(1 + hz / 700);
            Func<double, double> hz = m => 700 * (Math.Pow(10, m / 2595) - 1);
            var points = Enumerable.Range(0, Filters + 2).Select(n => hz(mel(80) + n * (mel(7600) - mel(80)) / (Filters + 1))).ToArray();
            var result = new double[Filters, FftSize / 2 + 1];
            for (int m = 0; m < Filters; m++) for (int bin = 0; bin <= FftSize / 2; bin++)
            {
                double f = bin * 16000.0 / FftSize;
                result[m, bin] = Math.Max(0, Math.Min((f - points[m]) / (points[m + 1] - points[m]), (points[m + 2] - f) / (points[m + 2] - points[m + 1])));
            }
            return result;
        }
        static double[,] MakeDct()
        {
            var result = new double[Coefficients, Filters];
            for (int c = 0; c < Coefficients; c++) for (int m = 0; m < Filters; m++) result[c, m] = Math.Sqrt(2.0 / Filters) * Math.Cos(Math.PI * (c + 1) * (m + 0.5) / Filters);
            return result;
        }
        static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) { double x = re[i]; re[i] = re[j]; re[j] = x; }
            }
            for (int length = 2; length <= n; length <<= 1)
            {
                double angle = -2 * Math.PI / length, wr = Math.Cos(angle), wi = Math.Sin(angle);
                for (int start = 0; start < n; start += length)
                {
                    double ur = 1, ui = 0;
                    for (int k = 0; k < length / 2; k++)
                    {
                        int a = start + k, b = a + length / 2;
                        double vr = re[b] * ur - im[b] * ui, vi = re[b] * ui + im[b] * ur;
                        re[b] = re[a] - vr; im[b] = im[a] - vi; re[a] += vr; im[a] += vi;
                        double next = ur * wr - ui * wi; ui = ur * wi + ui * wr; ur = next;
                    }
                }
            }
        }
    }
}
