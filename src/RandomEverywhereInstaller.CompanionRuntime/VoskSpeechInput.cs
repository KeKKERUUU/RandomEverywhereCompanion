using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace HPGMissionCompanion
{
    // Vosk (Kaldi, Apache-2.0), with a small per-language model and a restricted command grammar.
    // Completed PTT speech segments are recognized in a disposable child, never on the capture callback.
    // The models are the small ones of alphacephei.com (about 40 MB) put in speech-models/vosk under the audio folder, one folder each.
    internal sealed class VoskSpeechInput : SegmentedSpeechInput
    {
        [DllImport("kernel32", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string path);

        static bool nativesReady;
        internal VoskSpeechInput(string modelFolder) : base("vosk", modelFolder, "") { }

        internal static string ModelFolder { get { return Path.Combine(Ctx.BaseDir, "speech-models", "vosk"); } }

        // The Vosk native libraries sit beside the program (the installed runtime is a flat folder): loaded in the order of their dependencies,
        // libvosk last, so the import of "libvosk" finds the module already loaded.
        internal static void EnsureNatives()
        {
            if (nativesReady) return;
            var folder = AppDomain.CurrentDomain.BaseDirectory;
            var main = Path.Combine(folder, "libvosk.dll");
            if (File.Exists(main))
            {
                foreach (var dependency in new[] { "libwinpthread-1", "libgcc_s_seh-1", "libstdc++-6" })
                {
                    var path = Path.Combine(folder, dependency + ".dll");
                    if (File.Exists(path) && LoadLibraryW(path) == IntPtr.Zero) throw new InvalidOperationException("Vosk library " + dependency + " cannot be loaded.");
                }
                if (LoadLibraryW(main) == IntPtr.Zero) throw new InvalidOperationException("Vosk library cannot be loaded.");
            }
            nativesReady = true;
        }

        // The model folders found (a Vosk model has an "am" folder inside).
        internal static string[] Models()
        {
            try
            {
                if (!Directory.Exists(ModelFolder)) return new string[0];
                return Directory.GetDirectories(ModelFolder).Where(path => Directory.Exists(Path.Combine(path, "am"))).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        // The chosen model by folder name, else the one made for the language (vosk-model-small-en-us-..., -it-..., -de-..., -fr-..., -es-...).
        internal static string ResolveModel(string name, string languageCode)
        {
            var all = Models();
            if (!string.IsNullOrEmpty(name))
            {
                var chosen = all.FirstOrDefault(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));
                if (chosen != null) return chosen;
            }
            var code = (languageCode ?? "en").ToLowerInvariant();
            return all.FirstOrDefault(path => Regex.IsMatch(Path.GetFileName(path).ToLowerInvariant(), "-" + code + "(-|$)"));
        }

        // Live and trial models belong to disposable recognition processes; none is held in the audio process.
        internal static void Forget() { }

        internal static WhisperRecognizer.Match Recognize(string modelFolder, byte[] pcm, string[] phrases)
        {
            try
            {
                var startup = System.Diagnostics.Stopwatch.StartNew();
                using (var process = new SpeechRecognitionProcess())
                {
                    process.Start(new SpeechRecognitionProcess.Configuration { Engine = "vosk", Model = modelFolder, Phrases = phrases });
                    int loadMs = (int)startup.ElapsedMilliseconds;
                    var match = process.Recognize(pcm); match.LoadMs = loadMs;
                    return match;
                }
            }
            catch (Exception error) { return new WhisperRecognizer.Match { Model = "vosk " + Path.GetFileName(modelFolder), Error = error.Message }; }
        }

        internal static WhisperRecognizer.Match Parse(string json, string[] phrases)
        {
            var match = new WhisperRecognizer.Match();
            var text = Regex.Match(json, "\\\"text\\\"\\s*:\\s*\\\"([^\\\"]*)\\\"");
            match.Text = text.Success ? text.Groups[1].Value.Trim() : "";
            float sum = 0; int count = 0;
            foreach (Match word in Regex.Matches(json, "\\\"conf\\\"\\s*:\\s*([0-9.eE+-]+)"))
            {
                float value;
                if (float.TryParse(word.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) { sum += value; count++; }
            }
            match.Similarity = count == 0 || match.Text.Contains("[unk]") ? 0f : sum / count;
            match.Phrase = match.Text.Contains("[unk]") ? "" : (phrases.FirstOrDefault(candidate => SpeechExtraPhrases.Clean(candidate) == SpeechExtraPhrases.Clean(match.Text)) ?? "");
            return match;
        }
    }
}
