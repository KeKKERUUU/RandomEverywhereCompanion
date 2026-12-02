using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Threading;
using NAudio.Wave;

namespace HPGMissionCompanion
{
    // One listening of the phrase page, only when the user presses "Say it" or "Test": free dictation (the words as the Windows
    // recognizer understands them, to save as an extra phrase) or the grammar of the commands (is this command understood?).
    // Local recognizer, nothing is recorded or kept. The sound is the one the live commands recognizer already captures when it is
    // running: a second capture of the same device would give nothing on some microphones (Bluetooth headsets), while the level bar
    // of the app showed the sound arriving.
    internal static class SpeechDictation
    {
        internal sealed class Outcome
        {
            public string Text = "";
            public float Confidence;
            public bool Recognized;   // a phrase of the grammar matched (false: refused, or dictation)
            public string Error = "";  // "silence" (sound arrived, nothing was said), "nodata" (no sound arrived), or a failure
            public string Via = "";    // which capture fed the recognizer, for the log
            public int Bytes;          // sound that reached the recognizer
            public float Peak;         // loudest sample, 0..1
            // The other engines (Whisper models, Vosk) listen to the same sound after it was recorded; empty for the dictation and when none was asked for
            public List<WhisperRecognizer.Match> Engines = new List<WhisperRecognizer.Match>();
        }

        // What one listening is asked to do, set by the caller around it: the Windows grammar recognizer (live), and the Whisper models and the
        // Vosk model that recognize the recorded clip.
        internal static bool WantWindows = true;
        internal static string[] WhisperModels = new string[0];
        internal static string VoskFolder = "";
        internal static string WhisperLanguage = "en";
        internal static string WhisperPrompt = "";
        internal static float DetectionLevel = 0.04f; // a 40 ms piece of sound at least this loud (after the gain) counts as speech

        // Test seam: (culture, seconds, phrases) to what was heard; no phrases means free dictation, phrases mean the grammar of the commands.
        internal static Func<string, int, string[], Outcome> Source = Listen;

        // The clip is cut to the speech (a quarter second before, a third after) and given to every model; 1.1 s at least, Whisper wants it.
        static void RunClips(Outcome outcome, List<byte[]> recorded, List<float> levels, string[] phrases)
        {
            List<byte[]> pieces; List<float> loud;
            lock (levels) { pieces = new List<byte[]>(recorded); loud = new List<float>(levels); }
            int first = loud.FindIndex(level => level >= DetectionLevel), last = loud.FindLastIndex(level => level >= DetectionLevel);
            if (first < 0) { outcome.Engines.Add(new WhisperRecognizer.Match { Model = "-", Error = "no speech detected" }); return; }
            int from = Math.Max(0, first - 6), to = Math.Min(pieces.Count - 1, last + 8);
            var samples = new List<float>(); var bytes = new List<byte>();
            for (int index = from; index <= to; index++)
            {
                bytes.AddRange(pieces[index]);
                for (int offset = 0; offset + 1 < pieces[index].Length; offset += 2) samples.Add((short)(pieces[index][offset] | (pieces[index][offset + 1] << 8)) / 32768f);
            }
            while (samples.Count < 17600) samples.Add(0f);
            var clip = samples.ToArray();
            foreach (var model in WhisperModels) outcome.Engines.Add(WhisperRecognizer.Transcribe(model, clip, WhisperLanguage, WhisperPrompt, phrases));
            if (!string.IsNullOrEmpty(VoskFolder)) outcome.Engines.Add(VoskSpeechInput.Recognize(VoskFolder, bytes.ToArray(), phrases));
        }

        internal static Outcome Listen(string cultureName, int seconds, string[] grammarPhrases)
        {
            var outcome = new Outcome();
            var recognizer = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(candidate => candidate.Culture.Name == cultureName);
            if (WantWindows && recognizer == null) { outcome.Error = "No local Windows speech recognizer is installed for " + cultureName + "."; return outcome; }
            if (WaveInEvent.DeviceCount == 0) { outcome.Error = "No microphone was found."; return outcome; }
            seconds = Math.Max(3, Math.Min(20, seconds));
            bool whisperOn = grammarPhrases != null && grammarPhrases.Length > 0 && ((WhisperModels != null && WhisperModels.Length > 0) || !string.IsNullOrEmpty(VoskFolder));
            var recorded = new List<byte[]>(); var levels = new List<float>(); int speechPieces = 0; long lastSpeechAt = 0;
            using (var engine = WantWindows && recognizer != null ? new SpeechRecognitionEngine(recognizer) : null)
            {
                var stream = new WindowsSpeechInput.LiveStream();
                var done = new ManualResetEvent(false);
                var guard = new object();
                string text = ""; float confidence = 0f; int bytes = 0; float peak = 0f;
                WaveInEvent capture = null;
                Action<byte[]> tap = null;
                try
                {
                    if (engine == null) { }
                    else if (grammarPhrases == null || grammarPhrases.Length == 0)
                    {
                        engine.LoadGrammar(new DictationGrammar { Name = "dictation" });
                        engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(600);
                    }
                    else
                    {
                        var builder = new GrammarBuilder { Culture = recognizer.Culture };
                        builder.Append(new Choices(grammarPhrases));
                        engine.LoadGrammar(new Grammar(builder));
                        WindowsSpeechInput.ApplyRejection(engine); // the same bar of the engine as the live commands recognizer
                        engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(180); // the same timings as the live commands recognizer
                        engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(350);
                    }
                    if (engine != null)
                    {
                        engine.SpeechRecognized += (sender, args) =>
                        {
                            lock (guard) { text = args.Result.Text ?? ""; confidence = args.Result.Confidence; outcome.Recognized = true; }
                            done.Set();
                        };
                        engine.SpeechRecognitionRejected += (sender, args) =>
                        {
                            // a refused result still carries the best guess and its confidence; a click or a breath with no words does not end the listening
                            if (args.Result == null || string.IsNullOrEmpty(args.Result.Text)) return;
                            lock (guard) { text = args.Result.Text; confidence = args.Result.Confidence; }
                            done.Set();
                        };
                        engine.SetInputToAudioStream(stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                    }
                    Action<byte[]> feed = chunk =>
                    {
                        float level = 0f;
                        for (int offset = 0; offset + 1 < chunk.Length; offset += 2)
                        {
                            int sample = (short)(chunk[offset] | (chunk[offset + 1] << 8));
                            float magnitude = (sample < 0 ? -sample : sample) / 32768f;
                            if (magnitude > level) level = magnitude;
                        }
                        lock (guard)
                        {
                            bytes += chunk.Length; if (level > peak) peak = level;
                            if (whisperOn) { recorded.Add(chunk); levels.Add(level); if (level >= DetectionLevel) { speechPieces++; lastSpeechAt = Stopwatch.GetTimestamp(); } }
                        }
                        stream.Write(chunk);
                    };
                    if (WindowsSpeechInput.IsCapturing)
                    {
                        // the live recognizer already holds the microphone (with the chosen device and its gain): listen to the same sound
                        outcome.Via = "live microphone stream";
                        tap = feed;
                        WindowsSpeechInput.AudioTap += tap;
                    }
                    else
                    {
                        outcome.Via = "own capture of " + (string.IsNullOrEmpty(WindowsSpeechInput.MicDevice) ? "the default microphone" : WindowsSpeechInput.MicDevice);
                        capture = new WaveInEvent
                        {
                            DeviceNumber = WindowsSpeechInput.ResolveDevice(WindowsSpeechInput.MicDevice),
                            WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 4
                        };
                        // the same gain the commands recognizer works with, so the words match what it will hear
                        capture.DataAvailable += (sender, args) =>
                        {
                            int count = args.BytesRecorded & ~1;
                            if (count <= 0) return;
                            double total = WindowsSpeechInput.ProbeGain() * WindowsSpeechInput.Volume;
                            var output = new byte[count];
                            for (int offset = 0; offset < count; offset += 2)
                            {
                                double value = (short)(args.Buffer[offset] | (args.Buffer[offset + 1] << 8)) * total;
                                if (value > 32767) value = 32767; else if (value < -32768) value = -32768;
                                var sample = (short)value;
                                output[offset] = (byte)(sample & 0xFF); output[offset + 1] = (byte)((sample >> 8) & 0xFF);
                            }
                            feed(output);
                        };
                        capture.StartRecording();
                    }
                    if (engine != null) engine.RecognizeAsync(RecognizeMode.Multiple);
                    if (!whisperOn) done.WaitOne(seconds * 1000);
                    else
                    {
                        // listen until the speech is over (0.7 s of quiet after it) or the time is up, then give Windows a moment to finish its own result
                        var clock = Stopwatch.StartNew();
                        while (clock.ElapsedMilliseconds < seconds * 1000)
                        {
                            Thread.Sleep(50);
                            lock (guard) { if (speechPieces >= 3 && (Stopwatch.GetTimestamp() - lastSpeechAt) * 1000 / Stopwatch.Frequency > 700) break; }
                        }
                        if (engine != null) done.WaitOne(400);
                    }
                }
                catch (Exception ex) { outcome.Error = ex.Message; }
                finally
                {
                    if (tap != null) WindowsSpeechInput.AudioTap -= tap;
                    if (capture != null) { try { capture.StopRecording(); } catch (Exception) { } capture.Dispose(); }
                    stream.Close();
                    if (engine != null) { try { engine.RecognizeAsyncCancel(); } catch (Exception) { } }
                }
                lock (guard) { outcome.Text = text.Trim(); outcome.Confidence = confidence; outcome.Bytes = bytes; outcome.Peak = peak; }
                if (outcome.Error.Length == 0 && outcome.Text.Length == 0) outcome.Error = bytes == 0 ? "nodata" : "silence";
                if (whisperOn) RunClips(outcome, recorded, levels, grammarPhrases);
            }
            return outcome;
        }
    }
}
