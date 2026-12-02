using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;
using RandomEverywhereInstaller.Speech;

internal static class SpeechAcousticTests
{
    static byte[] Voice(int command, int variant)
    {
        var pcm = new byte[40000]; double phase = 0;
        int count = 10400;
        for (int n = 0; n < count; n++)
        {
            double t = (double)n / count;
            phase += 2 * Math.PI * (180 + command * 190 + 35 * Math.Sin(t * Math.PI * (command + 1)) + variant * .4) / 16000;
            double envelope = Math.Pow(Math.Sin(Math.PI * t), 2);
            short sample = (short)(envelope * (Math.Sin(phase) + .28 * Math.Sin(phase * (2.5 + command * .13))) * (7000 + variant * 20));
            pcm[2 * n] = (byte)sample; pcm[2 * n + 1] = (byte)(sample >> 8);
        }
        return pcm;
    }
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "re-acoustic-" + Guid.NewGuid().ToString("N"));
        var previous = SpeechCalibration.PathProvider;
        SpeechCalibration.PathProvider = () => Path.Combine(root, "profile.json");
        try
        {
            var contract = new MissionSpeechContract { Culture = "en-US", Actions = new[] {
                new MissionSpeechAction { Id = "ready", Phrases = new[] { "ready now" } },
                new MissionSpeechAction { Id = "hoist", Phrases = new[] { "hoist up" } }
            } };
            var context = new SpeechCalibration.Context { Engine = "dtw", Language = "EN", Culture = "en-US", Model = SpeechMfccDtw.Version,
                ModelStamp = SpeechMfccDtw.Version, Microphone = "fixture", RequestedMicrophone = "fixture", Volume = 100, Minimum = 80,
                Grammar = SpeechCalibration.GrammarKey(contract) };
            int calls = 0;
            var session = new SpeechCalibration.Session(context, contract, (c, phrases, pcm) =>
            {
                calls++;
                return new WhisperRecognizer.Match { Text = calls == 2 ? "hoist up" : "", Phrase = calls == 2 ? "hoist up" : "", Similarity = .99f,
                    CpuMs = 50, MemoryBytes = 200000000, RunMs = 30 };
            }, true, context);
            session.Record(new byte[64000]);
            for (int command = 0; command < 2; command++) for (int n = 0; n < 3; n++) session.Record(Voice(command, n));
            check(calls == 0 && session.State().Stage == "validation" && session.Result.DraftExamples.Count == 6,
                "MFCC training keeps exactly three acoustic examples per action without running ASR or tuning on held-out data");
            session.Record(Voice(0, 7)); session.Record(Voice(1, 7));
            session.Record(new byte[64000]); session.Record(new byte[64000]);
            var unrelated = new byte[40000]; var random = new Random(159);
            for (int n = 0; n < 20000; n += 2) { short value = (short)random.Next(-6500, 6500); unrelated[n] = (byte)value; unrelated[n + 1] = (byte)(value >> 8); }
            session.Record(unrelated);
            check(session.State().Complete && session.Result.Personal.Correct == 2 && session.Result.Personal.NoiseFalseAccepts == 0 && session.Result.Improved,
                "Fresh acoustic recordings compare DTW with the same Vosk fixtures and reject negative controls");
            check(session.Result.Personal.MemoryBytes > 0 && session.Result.Baseline.MemoryBytes == 200000000 && session.Result.Baseline.CpuMs > 0,
                "Comparison retains measured CPU and explicitly different model-payload/process-RSS memory quantities");
            SpeechCalibration.Save(session.Result);
            var loaded = SpeechCalibration.Load(context);
            check(loaded != null && loaded.Acoustic && loaded.Examples.Count == 6, "Acoustic profile manifest survives atomic local persistence");
            var folder = Path.Combine(root, "speech-acoustic-examples", loaded.ExampleSet);
            check(Directory.GetFiles(folder, "*.wav").Length == 6 && Directory.GetFiles(folder, "*.mfcc").Length == 6 && loaded.ExampleBytes < SpeechAcousticStore.MaxBytes,
                "Three local PCM WAV examples and bounded MFCC caches per command are retained");
            loaded.AcousticModel = SpeechAcousticStore.Load(loaded);
            check(SpeechCalibration.MatchAcoustic(loaded, Voice(0, 8)).Phrase == "ready now", "Reloaded acoustic examples recognize a new sample and retain the original action phrase");
            var manifestBeforeCancel = File.ReadAllBytes(SpeechCalibration.PathProvider());
            SpeechCalibrationService.Cancel();
            check(manifestBeforeCancel.SequenceEqual(File.ReadAllBytes(SpeechCalibration.PathProvider())) && Directory.GetFiles(folder, "*.wav").Length + Directory.GetFiles(folder, "*.mfcc").Length == 12,
                "Cancelling another draft does not remove saved acoustic examples");
            var feature = Path.Combine(folder, loaded.Examples[0].File + ".mfcc"); var bytes = File.ReadAllBytes(feature);
            var corrupt = (byte[])bytes.Clone(); corrupt[0] ^= 1; File.WriteAllBytes(feature, corrupt);
            bool refused = false; try { SpeechAcousticStore.Load(loaded); } catch (InvalidDataException) { refused = true; }
            check(refused, "Changed MFCC cache bytes are rejected before recognition"); File.WriteAllBytes(feature, bytes);
            var wave = Path.Combine(folder, loaded.Examples[0].File + ".wav"); bytes = File.ReadAllBytes(wave); corrupt = (byte[])bytes.Clone(); corrupt[44] ^= 1; File.WriteAllBytes(wave, corrupt);
            refused = false; try { SpeechAcousticStore.Load(loaded); } catch (InvalidDataException) { refused = true; }
            check(refused, "Changed retained acoustic examples cannot silently use stale cached features"); File.WriteAllBytes(wave, bytes);
            var userFile = Path.Combine(folder, "notes.txt"); File.WriteAllText(userFile, "user data");
            SpeechCalibration.Delete();
            check(!File.Exists(SpeechCalibration.PathProvider()) && File.Exists(userFile) && Directory.GetFiles(folder, "*.wav").Length == 0,
                "Remove deletes only the manifest and owned example files, preserving unknown local files");
            // Standalone product calibration must never call the retained comparison delegate.
            SpeechCalibration.Session Standalone(bool fail)
            {
                var value = new SpeechCalibration.Session(context, contract, (c, phrases, pcm) => { throw new Exception("ASR was invoked"); }, true, null, true);
                value.Record(new byte[64000]);
                for (int command = 0; command < 2; command++) for (int n = 0; n < 3; n++) value.Record(Voice(command, n));
                value.Record(Voice(fail ? 1 : 0, 7)); value.Record(Voice(1, 8));
                value.Record(new byte[64000]); value.Record(new byte[64000]); value.Record(unrelated);
                return value;
            }
            var standalone = Standalone(false);
            check(standalone.Result.Improved && standalone.Result.ImprovementReason == "validated" && standalone.Result.Baseline.Samples == 0,
                "Standalone DTW validates every fresh command and negative without loading or invoking any ASR engine");
            SpeechCalibration.Save(standalone.Result);
            check(SpeechCalibration.Load(context)?.Standalone == true, "Standalone validated profile can be loaded without paired baseline scores");
            var oldCapture = SpeechCalibrationService.Capture;
            try
            {
                SpeechCalibrationService.Capture = ambient => Voice(0, 9);
                var tested = SpeechCalibrationService.TestDtw(contract, SpeechCalibration.Load(context));
                check(Convert.ToString(tested.GetType().GetProperty("Action").GetValue(tested)) == "ready" &&
                    (bool)tested.GetType().GetProperty("Accepted").GetValue(tested),
                    "The phrase-page acoustic path recognizes fresh audio using a saved profile");
                SpeechCalibrationService.Capture = ambient => (byte[])unrelated.Clone();
                tested = SpeechCalibrationService.TestDtw(contract, SpeechCalibration.Load(context));
                check(!(bool)tested.GetType().GetProperty("Accepted").GetValue(tested),
                    "The phrase-page acoustic path rejects unrelated audio instead of mapping it to a command");
            }
            finally { SpeechCalibrationService.Capture = oldCapture; }
            var savedBytes = File.ReadAllBytes(SpeechCalibration.PathProvider());
            var failed = Standalone(true); bool blocked = false;
            try { SpeechCalibration.Save(failed.Result); } catch (InvalidOperationException) { blocked = true; }
            check(!failed.Result.Improved && blocked && savedBytes.SequenceEqual(File.ReadAllBytes(SpeechCalibration.PathProvider())),
                "A failed held-out command prevents activation and cannot overwrite an existing verified profile");
            SpeechController.Engine = "dtw";
            var factory = SpeechController.ChooseInput("EN", SpeechCalibration.Load(context));
            using (var input = factory()) check(input is DtwSpeechInput && SpeechController.EngineInUse == "dtw", "A saved acoustic profile selects managed DTW directly");
            SpeechCalibration.ClearDraft(standalone.Result); SpeechCalibration.ClearDraft(failed.Result);
            SpeechCalibration.ClearDraft(session.Result);
            check(session.Result.DraftExamples.Count == 0, "Acoustic training buffers can be released after save or cancellation");
        }
        finally { SpeechCalibration.PathProvider = previous; if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
