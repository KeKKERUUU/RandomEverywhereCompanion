using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace HPGMissionCompanion
{
    // Technical trial of Whisper (whisper.cpp through Whisper.net) as an optional recognizer. It transcribes a clip of free speech;
    // the words are then matched to the closest phrase of the commands. Local only: nothing is recorded or kept, no network.
    // The models are ggml files the user puts in speech-models/whisper under the audio folder (tiny, base, small...).
    internal static class WhisperRecognizer
    {
        internal sealed class Match
        {
            public string Model = "";
            public string Text = "";        // what Whisper wrote
            public string Phrase = "";      // the closest phrase of the commands
            public float Similarity;        // 0..1, how close the words are to that phrase
            public float Probability;       // Whisper's own average confidence of its words
            public int LoadMs, RunMs;
            public int AudioMs;
            public double CpuMs, DtwDistance = -1, DtwMargin = -1;
            public long MemoryBytes;
            public string Error = "";
        }

        static readonly object gate = new object();
        static readonly Dictionary<string, WhisperFactory> factories = new Dictionary<string, WhisperFactory>(StringComparer.OrdinalIgnoreCase);

        // Whisper.net looks for its native libraries in a runtimes\win-x64 subfolder, but the installed runtime is a flat folder of verified
        // files. The libraries sit beside the program (copied there by the build): they are loaded here, in the order Whisper.net uses, and
        // Whisper.net is told they are loaded. Without them beside the program it finds its own folder as usual.
        [DllImport("kernel32", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string path);

        static void EnsureNatives()
        {
            try
            {
                var folder = AppDomain.CurrentDomain.BaseDirectory;
                var whisper = Path.Combine(folder, "libwhisper.dll"); // Whisper.net imports "libwhisper": the module must carry that name
                if (!File.Exists(whisper)) return;
                foreach (var dependency in new[] { "ggml-base-whisper", "ggml-cpu-whisper", "ggml-whisper" })
                {
                    var path = Path.Combine(folder, dependency + ".dll");
                    if (File.Exists(path) && LoadLibraryW(path) == IntPtr.Zero) return;
                }
                if (LoadLibraryW(whisper) == IntPtr.Zero) return;
                RuntimeOptions.LoadedLibrary = RuntimeLibrary.Cpu;
            }
            catch (Exception) { } // the default search of Whisper.net remains
        }

        internal static string ModelFolder { get { return Path.Combine(Ctx.BaseDir, "speech-models", "whisper"); } }

        // The ggml models found, the smallest first.
        internal static string[] Models()
        {
            try
            {
                if (!Directory.Exists(ModelFolder)) return new string[0];
                return Directory.GetFiles(ModelFolder, "ggml-*.bin").OrderBy(path => new FileInfo(path).Length).ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        // The chosen model by file name, else the base one, else the smallest found. Null when there is none.
        internal static string ResolveModel(string name)
        {
            var all = Models();
            if (!string.IsNullOrEmpty(name))
            {
                // a model that was asked for by name is that one or none (the user chose it, and it may not be installed)
                return all.FirstOrDefault(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase));
            }
            return all.FirstOrDefault(path => Path.GetFileName(path).IndexOf("base", StringComparison.OrdinalIgnoreCase) >= 0) ?? all.FirstOrDefault();
        }

        // Lets go of a model (before its file is removed or downloaded again).
        internal static void Forget(string modelPath)
        {
            lock (gate)
            {
                WhisperFactory factory;
                if (factories.TryGetValue(modelPath, out factory)) { factories.Remove(modelPath); try { factory.Dispose(); } catch (Exception) { } }
            }
        }

        internal static void LoadNative(string modelPath)
        {
            lock (gate)
            {
                if (factories.ContainsKey(modelPath)) return;
                EnsureNatives();
                foreach (var previous in factories.Values) previous.Dispose();
                factories.Clear();
                factories[modelPath] = WhisperFactory.FromPath(modelPath);
            }
        }

        // Phrase-page trials use the same killable, bounded process as live speech.
        internal static Match Transcribe(string modelPath, float[] samples, string language, string prompt, IEnumerable<string> phrases)
        {
            try
            {
                if (samples == null || samples.Length > SpeechRecognitionProcess.MaxPcmBytes / 2) throw new ArgumentException("Speech clip exceeds eight seconds.");
                var pcm = new byte[samples.Length * 2];
                for (int n = 0; n < samples.Length; n++)
                {
                    var sample = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, samples[n] * 32768f));
                    pcm[2 * n] = (byte)sample; pcm[2 * n + 1] = (byte)(sample >> 8);
                }
                var startup = Stopwatch.StartNew();
                using (var process = new SpeechRecognitionProcess())
                {
                    process.Start(new SpeechRecognitionProcess.Configuration { Engine = "whisper", Model = modelPath,
                        Language = language, Prompt = prompt, Phrases = (phrases ?? Enumerable.Empty<string>()).ToArray() });
                    int loadMs = (int)startup.ElapsedMilliseconds;
                    var match = process.Recognize(pcm); match.LoadMs = loadMs;
                    return match;
                }
            }
            catch (Exception error) { return new Match { Model = Path.GetFileNameWithoutExtension(modelPath), Error = error.Message }; }
        }

        internal static Match TranscribeNative(string modelPath, float[] samples, string language, string prompt, IEnumerable<string> phrases)
        {
            var match = new Match { Model = Path.GetFileNameWithoutExtension(modelPath), AudioMs = (int)(samples.Length / 16L) };
            try
            {
                LoadNative(modelPath);
                lock (gate)
                {
                    var timer = Stopwatch.StartNew();
                    WhisperFactory factory;
                    if (!factories.TryGetValue(modelPath, out factory)) { factory = WhisperFactory.FromPath(modelPath); factories[modelPath] = factory; }
                    match.LoadMs = (int)timer.ElapsedMilliseconds;
                    timer.Restart();
                    var builder = factory.CreateBuilder().WithLanguage(language).WithThreads(Math.Max(1, Math.Min(2, Environment.ProcessorCount / 2)));
                    if (!string.IsNullOrEmpty(prompt)) builder = builder.WithPrompt(prompt);
                    var text = new StringBuilder(); double probability = 0; int segments = 0;
                    using (var processor = builder.Build())
                    {
                        Task.Run(async () =>
                        {
                            await foreach (var segment in processor.ProcessAsync(samples))
                            {
                                text.Append(segment.Text); probability += segment.Probability; segments++;
                            }
                        }).GetAwaiter().GetResult();
                    }
                    match.RunMs = (int)timer.ElapsedMilliseconds;
                    match.Text = text.ToString().Trim();
                    match.Probability = segments == 0 ? 0f : (float)(probability / segments);
                }
                float similarity;
                match.Phrase = Best(match.Text, phrases, out similarity) ?? "";
                match.Similarity = similarity;
            }
            catch (Exception ex) { match.Error = ex.GetType().Name + ": " + ex.Message; }
            return match;
        }

        // ---- the closest phrase ---------------------------------------------------------------------------------------------------
        internal static string Best(string text, IEnumerable<string> phrases, out float similarity)
        {
            similarity = 0f;
            var heard = SpeechExtraPhrases.Clean(text);
            if (heard.Length == 0 || phrases == null) return null;
            string best = null;
            foreach (var phrase in phrases)
            {
                var clean = SpeechExtraPhrases.Clean(phrase);
                if (clean.Length == 0) continue;
                var score = Similarity(heard, clean);
                if (score > similarity) { similarity = score; best = phrase; }
            }
            return best;
        }

        // 1 for the same words, 0 for nothing in common (Levenshtein distance over the longer text).
        internal static float Similarity(string a, string b)
        {
            if (a == b) return 1f;
            if (a.Length == 0 || b.Length == 0) return 0f;
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var swap = previous; previous = current; current = swap;
            }
            return 1f - previous[b.Length] / (float)Math.Max(a.Length, b.Length);
        }
    }
}
