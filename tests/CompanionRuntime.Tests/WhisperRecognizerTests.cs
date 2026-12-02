using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

// Whisper as an optional recognizer: the closest-phrase matching always runs; the trial on synthesized speech runs only when the
// environment variable RE_WHISPER_SPIKE is set and ggml models are in the audio folder (it prints load and run times).
internal static class WhisperRecognizerTests
{
    internal static void Run(Action<bool, string> check)
    {
        check(WhisperRecognizer.Similarity("skip boarding", "skip boarding") == 1f, "Identical words are fully similar");
        check(WhisperRecognizer.Similarity("", "skip") == 0f, "Nothing is not similar to a phrase");
        var phrases = new[] { "skid landing", "skip boarding", "show dispatch", "hoist up" };
        float similarity;
        check(WhisperRecognizer.Best("Skip boarding.", phrases, out similarity) == "skip boarding" && similarity == 1f, "Punctuation and case do not matter");
        check(WhisperRecognizer.Best("skip board", phrases, out similarity) == "skip boarding" && similarity > 0.7f, "A truncated phrase still finds its command");
        check(WhisperRecognizer.Best("skid boarding", phrases, out similarity) != null && similarity < 1f, "A mix of two phrases is not a perfect match");
        check(WhisperRecognizer.Best("...", phrases, out similarity) == null && similarity == 0f, "Words with no letters match nothing");

        // Vosk and Whisper start without a Windows recognizer for the language; Windows itself still needs one
        check(SpeechController.ResolveCultureFor(false, "", "IT", new string[0]) == "it-IT", "Vosk or Whisper in Italian start without a Windows Italian recognizer");
        bool refusedWindows = false;
        try { SpeechController.ResolveCultureFor(true, "", "IT", new string[0]); } catch (InvalidOperationException) { refusedWindows = true; }
        check(refusedWindows, "The Windows recognizer still needs its language installed");
        // models by name, else base, else the smallest; the chosen engine falls back to Windows with a note when it has no model
        var root = Path.Combine(Path.GetTempPath(), "re-engine-" + Guid.NewGuid().ToString("N"));
        var saved = Ctx.BaseDir;
        try
        {
            Ctx.BaseDir = root;
            Directory.CreateDirectory(WhisperRecognizer.ModelFolder);
            check(WhisperRecognizer.ResolveModel("") == null, "No Whisper model gives none");
            SpeechController.Engine = "whisper"; SpeechController.EngineModel = "";
            SpeechController.ChooseInput("EN");
            check(SpeechController.EngineInUse == "windows" && SpeechController.EngineNote.Length > 0, "Whisper without a model falls back to Windows with a note");
            SpeechController.Engine = "vosk";
            SpeechController.ChooseInput("EN");
            check(SpeechController.EngineInUse == "windows" && SpeechController.EngineNote.Length > 0, "Vosk without a model falls back to Windows with a note");
            File.WriteAllBytes(Path.Combine(WhisperRecognizer.ModelFolder, "ggml-tiny-q5_1.bin"), new byte[10]);
            File.WriteAllBytes(Path.Combine(WhisperRecognizer.ModelFolder, "ggml-base-q5_1.bin"), new byte[20]);
            check(Path.GetFileName(WhisperRecognizer.ResolveModel("")) == "ggml-base-q5_1.bin", "The base model is the default");
            check(Path.GetFileName(WhisperRecognizer.ResolveModel("ggml-tiny-q5_1")) == "ggml-tiny-q5_1.bin", "A model is found by its name");
            Directory.CreateDirectory(Path.Combine(VoskSpeechInput.ModelFolder, "vosk-model-small-it-0.22", "am"));
            Directory.CreateDirectory(Path.Combine(VoskSpeechInput.ModelFolder, "vosk-model-small-en-us-0.15", "am"));
            check(Path.GetFileName(VoskSpeechInput.ResolveModel("", "IT")) == "vosk-model-small-it-0.22", "The Vosk model of the language is chosen");
            check(Path.GetFileName(VoskSpeechInput.ResolveModel("", "EN")) == "vosk-model-small-en-us-0.15", "The English Vosk model is chosen");
            check(VoskSpeechInput.ResolveModel("", "DE") == null, "No Vosk model for a language gives none");
        }
        finally { SpeechController.Engine = "windows"; Ctx.BaseDir = saved; try { Directory.Delete(root, true); } catch (Exception) { } }

        if (Environment.GetEnvironmentVariable("RE_MODEL_SPIKE") == "1")
        {
            // real download of a small model into a temporary folder: checked against its SHA-256, installed, repaired, removed; a wrong hash installs nothing
            var spikeRoot = Path.Combine(Path.GetTempPath(), "re-model-" + Guid.NewGuid().ToString("N"));
            var before = Ctx.BaseDir;
            try
            {
                Directory.CreateDirectory(spikeRoot); Ctx.BaseDir = spikeRoot;
                var entry = SpeechModels.Find("vosk-es");
                long last = 0;
                SpeechModels.Install(entry, (done, total) => last = done);
                check(SpeechModels.IsInstalled(entry) && last == entry.Size, "MODEL SPIKE: the Vosk model downloads, extracts and counts as installed");
                var bad = new SpeechModels.Entry { Id = "x", Engine = "whisper", Name = "x", File = "ggml-tiny-q5_1.bin", Url = SpeechModels.Find("whisper-tiny").Url, Size = SpeechModels.Find("whisper-tiny").Size, Sha256 = new string('0', 64) };
                bool refused = false;
                try { SpeechModels.Install(bad, null); } catch (IOException) { refused = true; }
                check(refused && !File.Exists(SpeechModels.TargetOf(bad)), "MODEL SPIKE: a download whose hash differs is refused and nothing is kept");
                SpeechModels.Install(entry, null);
                check(SpeechModels.IsInstalled(entry), "MODEL SPIKE: repair installs it again");
                SpeechModels.Remove(entry);
                check(!SpeechModels.IsInstalled(entry), "MODEL SPIKE: remove deletes the model");
                Console.WriteLine("MODEL SPIKE done");
            }
            finally { Ctx.BaseDir = before; try { Directory.Delete(spikeRoot, true); } catch (Exception) { } }
        }

        if (Environment.GetEnvironmentVariable("RE_WHISPER_SPIKE") != "1") return;
        var previous = Ctx.BaseDir;
        Ctx.BaseDir = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "RandomAndEverywhereCompanion", "Audio");
        try
        {
            var models = WhisperRecognizer.Models();
            Console.WriteLine("WHISPER SPIKE models: " + string.Join(", ", models.Select(Path.GetFileName)));
            foreach (var text in new[] { "skip boarding", "show dispatch", "hoist up", "begin hoisting", "skid landing" })
            {
                byte[] pcm;
                using (var memory = new MemoryStream())
                {
                    using (var synth = new System.Speech.Synthesis.SpeechSynthesizer())
                    {
                        synth.SetOutputToAudioStream(memory, new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
                        synth.Speak(text);
                    }
                    pcm = memory.ToArray();
                }
                var samples = new float[pcm.Length / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
                var voskFolder = VoskSpeechInput.ResolveModel("", "EN");
                if (voskFolder != null)
                {
                    VoskSpeechInput.EnsureNatives();
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    Vosk.Vosk.SetLogLevel(-1);
                    using (var voskModel = new Vosk.Model(voskFolder))
                    using (var voskRecognizer = new Vosk.VoskRecognizer(voskModel, 16000f, "[" + string.Join(",", phrases.Select(p => "\"" + p + "\"").Concat(new[] { "\"[unk]\"" })) + "]"))
                    {
                        var load = clock.ElapsedMilliseconds; clock.Restart();
                        voskRecognizer.SetWords(true);
                        var padded = pcm.Concat(new byte[16000]).ToArray();
                        for (int at = 0; at < padded.Length; at += 1280) voskRecognizer.AcceptWaveform(padded.Skip(at).Take(1280).ToArray(), Math.Min(1280, padded.Length - at));
                        Console.WriteLine("VOSK SPIKE said='" + text + "' -> " + voskRecognizer.FinalResult().Replace((char)10, (char)32) + " load=" + load + "ms run=" + clock.ElapsedMilliseconds + "ms");
                    }
                }
                foreach (var model in models)
                    for (int pass = 0; pass < 2; pass++)
                    {
                        var match = WhisperRecognizer.Transcribe(model, samples, "en", "hoist up, skip boarding, show dispatch, skid landing", phrases);
                        Console.WriteLine("WHISPER SPIKE said='" + text + "' " + match.Model + " pass" + pass + " -> '" + match.Text + "' phrase='" + match.Phrase + "' sim=" + match.Similarity.ToString("0.00") +
                            " prob=" + match.Probability.ToString("0.00") + " audio=" + match.AudioMs + "ms load=" + match.LoadMs + "ms run=" + match.RunMs + "ms " + match.Error);
                    }
            }
        }
        finally { Ctx.BaseDir = previous; }
    }
}
