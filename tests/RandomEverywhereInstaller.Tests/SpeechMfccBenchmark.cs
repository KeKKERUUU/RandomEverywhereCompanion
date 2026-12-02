using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Speech;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static readonly JsonSerializerOptions AcousticJson = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private sealed record AcousticFile(string Action, string File);
    private sealed record AcousticDataset(string Language, AcousticFile[] Training, AcousticFile[] Validation, bool Synthetic = false);
    private static int BenchmarkMfccDataset(string directory, string output)
    {
        try
        {
            directory = Path.GetFullPath(directory);
            var manifest = Path.Combine(directory, "dataset.json");
            if (new FileInfo(manifest).Length > 1024 * 1024) throw new InvalidDataException("Dataset manifest too large.");
            var data = JsonSerializer.Deserialize<AcousticDataset>(File.ReadAllText(manifest), AcousticJson)!;
            if (data == null || data.Training == null || data.Validation == null || data.Training.Length == 0 || data.Training.Length > 192 || data.Validation.Length == 0 || data.Validation.Length > 256) throw new InvalidDataException("Finite training and held-out recordings required.");
            byte[] Read(AcousticFile file)
            {
                var path = Path.GetFullPath(Path.Combine(directory, file.File));
                if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 192044)
                    throw new InvalidDataException("Unsupported dataset path or audio size.");
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length < 844 || System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" || BitConverter.ToInt32(bytes, 24) != 16000 || BitConverter.ToInt16(bytes, 22) != 1 || BitConverter.ToInt16(bytes, 34) != 16)
                    throw new InvalidDataException("Dataset needs PCM16 mono 16 kHz WAV.");
                return bytes[44..];
            }
            var trainingHashes = new HashSet<string>(StringComparer.Ordinal);
            var trainTimer = Stopwatch.StartNew();
            var examples = data.Training.Select(file =>
            {
                var pcm = Read(file);
                if (!trainingHashes.Add(Convert.ToHexString(SHA256.HashData(pcm)))) throw new InvalidDataException("Training recordings must be distinct.");
                return new SpeechMfccDtw.Template { Action = file.Action, Frames = SpeechMfccDtw.Extract(pcm) };
            }).ToArray();
            var model = SpeechMfccDtw.Train(examples); trainTimer.Stop();
            var results = new List<object>(); var times = new List<double>(); int correct = 0, wrong = 0, rejected = 0, falseAccept = 0, positive = 0, negative = 0;
            using var process = Process.GetCurrentProcess(); double cpuBefore = process.TotalProcessorTime.TotalMilliseconds; long allocated = GC.GetAllocatedBytesForCurrentThread();
            foreach (var file in data.Validation)
            {
                var pcm = Read(file);
                if (trainingHashes.Contains(Convert.ToHexString(SHA256.HashData(pcm)))) throw new InvalidDataException("Held-out audio duplicates training.");
                var timer = Stopwatch.StartNew(); var result = model.Match(SpeechMfccDtw.Extract(pcm)); times.Add(timer.Elapsed.TotalMilliseconds);
                string detected = result.Accepted ? result.Action : string.Empty;
                if (file.Action.Length == 0) { negative++; if (detected.Length != 0) falseAccept++; }
                else { positive++; if (detected == file.Action) correct++; else if (detected.Length == 0) rejected++; else wrong++; }
                results.Add(new { file.File, Expected = file.Action, Detected = detected, Milliseconds = times[^1] });
            }
            if (positive == 0 || negative == 0) throw new InvalidDataException("Positive and negative held-out recordings are both required.");
            process.Refresh();
            var report = new { Engine = "MFCC + DTW", SpeechMfccDtw.Version, data.Language, data.Synthetic,
                Training = examples.Length, Commands = examples.Select(t => t.Action).Distinct().Count(), Positive = positive, Negative = negative,
                Correct = correct, Wrong = wrong, Rejected = rejected, FalseAccepts = falseAccept, Accuracy = (double)correct / positive,
                TrainMs = trainTimer.Elapsed.TotalMilliseconds, MeanMs = times.Average(), P95Ms = times.OrderBy(v => v).ElementAt((int)Math.Ceiling(times.Count * .95) - 1),
                CpuMs = process.TotalProcessorTime.TotalMilliseconds - cpuBefore, AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated,
                ModelPayloadBytes = model.PayloadBytes, ProcessPeakRssBytes = process.PeakWorkingSet64, Environment.ProcessorCount,
                Platform = System.Runtime.InteropServices.RuntimeInformation.OSDescription, Results = results,
                Limitation = data.Synthetic ? "Synthetic eSpeak recordings. Fresh tempo/pitch variants, not human voice/headset/MSFS accuracy evidence. Process RSS includes runtime; model payload excludes runtime/object overhead." : "Local labelled recordings; standalone algorithm harness, not microphone capture/MSFS or production Windows measurements." };
            File.WriteAllText(output, JsonSerializer.Serialize(report, AcousticJson));
            Console.WriteLine(JsonSerializer.Serialize(new { correct, positive, falseAccept, negative, MeanMs = times.Average(), model.PayloadBytes }));
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ArgumentException) { Console.Error.WriteLine(error.Message); return 1; }
    }
}
