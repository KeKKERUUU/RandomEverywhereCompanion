using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

internal static class SpeechCalibrationTests
{
    static MissionSpeechContract Contract()
    {
        return new MissionSpeechContract { Culture = "en-US", Actions = new[] {
            new MissionSpeechAction { Id = "ready", Phrases = new[] { "ready now" } },
            new MissionSpeechAction { Id = "hoist", Phrases = new[] { "hoist up" } }
        } };
    }
    static SpeechCalibration.Context Context()
    {
        return new SpeechCalibration.Context { Language = "EN", Culture = "en-US", Engine = "whisper", Model = "fixture", ModelStamp = "fixture-v1",
            Microphone = "fixture mic", RequestedMicrophone = "fixture mic", Volume = 100, AutoVolume = true, Minimum = 80,
            Grammar = SpeechCalibration.GrammarKey(Contract()) };
    }
    static byte[] Clip(float level, int identity)
    {
        var pcm = new byte[1280 * 20];
        short amplitude = (short)(level * 32768);
        for (int n = 1280 * 4; n < 1280 * 10; n += 2) { pcm[n] = (byte)amplitude; pcm[n + 1] = (byte)(amplitude >> 8); }
        // Distinct capture fingerprints; marker is below the voice floor and outside speech.
        pcm[pcm.Length - 2] = (byte)identity;
        return pcm;
    }
    static WhisperRecognizer.Match Recognize(SpeechCalibration.Context context, string[] phrases, byte[] pcm)
    {
        float level = SpeechCalibration.SpeechPeak(pcm);
        if (level >= 0.05f && level < 0.06f) return new WhisperRecognizer.Match { Text = "testing microphone", Phrase = "", Similarity = 0.99f };
        string phrase = level < 0.06f ? "ready now" : "hoist up";
        return new WhisperRecognizer.Match { Text = phrase, Phrase = phrase, Similarity = 0.99f, RunMs = 12 };
    }
    static SpeechCalibration.Session Train(Func<SpeechCalibration.Context, string[], byte[], WhisperRecognizer.Match> recognize, float first = 0.02f)
    {
        var session = new SpeechCalibration.Session(Context(), Contract(), recognize);
        session.Record(new byte[1280 * 20]);
        for (int n = 0; n < 3; n++) session.Record(Clip(first, n + 1));
        for (int n = 0; n < 3; n++) session.Record(Clip(0.12f, n + 4));
        return session;
    }
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "re-calibration-" + Guid.NewGuid().ToString("N"));
        var saved = SpeechCalibration.PathProvider;
        SpeechCalibration.PathProvider = () => Path.Combine(root, "profile.json");
        try
        {
            var session = new SpeechCalibration.Session(Context(), Contract(), Recognize);
            check(session.State().Stage == "ambient", "Calibration starts with an explicit background recording, not a microphone opened at construction");
            session.Record(new byte[25600]);
            var first = Clip(0.02f, 1);
            session.Record(first);
            check(session.State().Repetition == 2 && session.Record(first).Code == "duplicate", "A command needs three distinct training recordings, repeated audio does not advance it");
            session.Record(Clip(0.02f, 2)); session.Record(Clip(0.02f, 3));
            check(session.State().Stage == "training" && session.State().Action == "hoist" && session.State().Repetition == 1, "Exactly three repetitions advance to the next command");
            for (int n = 4; n <= 6; n++) session.Record(Clip(0.12f, n));
            check(session.State().Stage == "validation" && session.Result.Training.Count == 6 && session.Result.Level >= 0.008f && session.Result.Level < 0.04f, "Training finishes for every command and derives a bounded personal speech threshold");
            check(session.Record(first).Code == "duplicate" && session.Result.Baseline.Samples == 0, "Training audio cannot be reused as independent validation");
            session.Record(Clip(0.02f, 7)); session.Record(Clip(0.12f, 8));
            check(session.State().Stage == "negative" && !session.State().Complete, "Positive validation alone cannot activate a profile");
            for (int n = 0; n < 2; n++) session.Record(new byte[25600]);
            session.Record(Clip(0.055f, 9));
            check(session.State().Complete && session.Result.Improved && session.Result.Baseline.Correct == 1 && session.Result.Personal.Correct == 2 && session.Result.Personal.NoiseFalseAccepts == 0,
                "Fresh paired recordings measure the quiet-voice gain and require three negative checks");
            check(session.State().Captured == session.State().Total, "Calibration progress includes ambient, all repetitions, fresh checks and negatives");
            session.Result.SavedUtc = DateTime.UtcNow.ToString("O");
            SpeechCalibration.Save(session.Result);
            var profile = SpeechCalibration.Load(Context());
            check(profile != null && profile.Improved && profile.Training.Count == 6 && new FileInfo(SpeechCalibration.PathProvider()).Length < SpeechCalibration.MaxProfileBytes,
                "Validated personal profile survives local persistence within the finite storage budget");
            check(Directory.GetFiles(root).Length == 1 && !File.ReadAllText(SpeechCalibration.PathProvider()).Contains("Pcm"), "Only derived profile data is saved; no recordings or temporary files remain");
            foreach (var field in new[] { "Microphone", "Language", "ModelStamp", "Grammar" })
            {
                var changed = Context(); typeof(SpeechCalibration.Context).GetField(field).SetValue(changed, "changed");
                check(SpeechCalibration.Load(changed) == null, "A profile for another " + field + " is never applied");
            }
            var changedSettings = Context(); changedSettings.Volume = 50;
            check(SpeechCalibration.Load(changedSettings) == null, "Changed microphone conditioning invalidates the profile");
            var old = File.ReadAllBytes(SpeechCalibration.PathProvider());
            CaptureAndCancel(check);
            check(old.SequenceEqual(File.ReadAllBytes(SpeechCalibration.PathProvider())), "Cancel preserves the previously saved profile byte for byte");
            SpeechCalibration.Delete(); check(!File.Exists(SpeechCalibration.PathProvider()), "Removing a profile restores the original path without touching extra-phrase files");

            var same = Train(Recognize, 0.12f);
            same.Record(Clip(0.12f, 7)); same.Record(Clip(0.12f, 8)); for (int n = 0; n < 2; n++) same.Record(new byte[25600]); same.Record(Clip(0.055f, 9));
            check(!same.Result.Improved, "Equal results are never reported as an improvement");
            var bad = Train((c, p, audio) => new WhisperRecognizer.Match { Error = "fixture native failure" }, 0.10f);
            check(bad.Result.Training.Count == 0 && bad.State().Stage == "training", "Recognizer failures cannot count as completed training");
            var empty = new SpeechCalibration.Session(Context(), Contract(), Recognize); empty.Record(new byte[25600]);
            check(empty.Record(new byte[25600]).Code == "too_quiet" && empty.Record(new byte[SpeechRecognitionProcess.MaxPcmBytes + 2]).Code == "no_audio", "Silence and oversized clips are rejected without advancing training");

            var noisy = Train(Recognize);
            noisy.Record(Clip(0.02f, 7)); noisy.Record(Clip(0.12f, 8));
            for (int n = 0; n < 3; n++) noisy.Record(Clip(0.02f, n + 90));
            check(!noisy.Result.Improved && noisy.Result.Personal.Correct > noisy.Result.Baseline.Correct && noisy.Result.Personal.NoiseFalseAccepts == 3,
                "More correct commands cannot justify false activations on held-out background audio");
            AliasesAndRegression(check);
            File.WriteAllText(SpeechCalibration.PathProvider(), "not JSON");
            check(SpeechCalibration.Load(Context()) == null, "Malformed profiles fall back to unpersonalized recognition");
            File.WriteAllBytes(SpeechCalibration.PathProvider(), new byte[SpeechCalibration.MaxProfileBytes + 1]);
            check(SpeechCalibration.Load(Context()) == null, "Oversized profile input is bounded before parsing");
        }
        finally { SpeechCalibration.PathProvider = saved; if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    static void CaptureAndCancel(Action<bool, string> check)
    {
        var capture = SpeechCalibrationService.Capture; var microphone = SpeechCalibrationService.Microphone;
        var engine = SpeechController.Engine; var volume = WindowsSpeechInput.Volume; var auto = WindowsSpeechInput.AutoVolume; int minimum = SpeechCommands.MinimumPercent;
        try
        {
            var context = Context(); context.Engine = "windows";
            SpeechController.Engine = "windows"; WindowsSpeechInput.Volume = 1; WindowsSpeechInput.AutoVolume = true; SpeechCommands.MinimumPercent = 80;
            SpeechCalibrationService.Microphone = () => "fixture mic";
            var pcm = Clip(0.001f, 31);
            SpeechCalibrationService.Capture = _ => pcm;
            var session = new SpeechCalibration.Session(context, Contract(), (c, phrases, audio) => { throw new InvalidDataException("fixture malformed ASR"); });
            SpeechCalibrationService.SetSessionForTest(session, context);
            var state = (SpeechCalibration.View)SpeechCalibrationService.Record();
            check(state.Stage == "training" && pcm.All(v => v == 0), "Capture buffers are cleared after extracting ambient features");
            pcm = Clip(0.12f, 32);
            state = (SpeechCalibration.View)SpeechCalibrationService.Record();
            check(state.Code == "recognizer_error" && session.Result.Training.Count == 0 && pcm.All(v => v == 0),
                "Malformed ASR output preserves progress and clears captured voice data on failure");
            SpeechCalibrationService.Cancel();
            check(!SpeechCalibrationService.Running, "Cancel releases the calibration session and its retained recognizer");
        }
        finally
        {
            SpeechCalibrationService.Cancel(); SpeechCalibrationService.Capture = capture; SpeechCalibrationService.Microphone = microphone;
            SpeechController.Engine = engine; WindowsSpeechInput.Volume = volume; WindowsSpeechInput.AutoVolume = auto; SpeechCommands.MinimumPercent = minimum;
        }
    }
    static void AliasesAndRegression(Action<bool, string> check)
    {
        // A stable transcript may become an alias, never a phrase already owned by another command.
        var aliases = Train((c, phrases, pcm) =>
        {
            bool ready = SpeechCalibration.SpeechPeak(pcm) < 0.11f;
            string heard = ready ? "already now" : "hoist up";
            return new WhisperRecognizer.Match { Text = heard, Phrase = phrases.Contains(heard) ? heard : "", Similarity = 1f };
        }, 0.10f);
        check(aliases.Result.Aliases.ContainsKey("ready") && aliases.Result.Aliases["ready"] == "already now", "A repeated non-conflicting transcript is proposed as a personal alias");
        var conflict = Train((c, phrases, pcm) => new WhisperRecognizer.Match { Text = "hoist up", Phrase = "hoist up", Similarity = 1f }, 0.10f);
        check(conflict.Result.Aliases.Count == 0, "An existing command phrase cannot be learned for another action");
        var shared = Train((c, phrases, pcm) => new WhisperRecognizer.Match { Text = "same alternative", Phrase = "", Similarity = 1f }, 0.10f);
        check(shared.Result.Aliases.Count == 0, "Two commands cannot learn the same new alias");
        var contract = Contract();
        aliases.Result.Improved = true; SpeechCalibration.Merge(contract, aliases.Result);
        check(contract.Actions[0].Phrases.Contains("already now") && contract.Actions[1].Phrases.SequenceEqual(new[] { "hoist up" }), "Personalization adds only approved aliases to the original action mapping");

        bool validating = false; int call = 0;
        var regress = Train((c, phrases, pcm) =>
        {
            if (!validating) return Recognize(c, phrases, pcm);
            bool candidate = ++call % 2 == 0;
            string text = candidate ? "ready now" : "hoist up";
            return new WhisperRecognizer.Match { Text = text, Phrase = text, Similarity = 1f };
        }, 0.1f);
        validating = true;
        regress.Record(Clip(0.1f, 7)); regress.Record(Clip(0.12f, 8)); for (int n = 0; n < 2; n++) regress.Record(new byte[25600]); regress.Record(Clip(0.055f, 9));
        check(!regress.Result.Improved && regress.Result.Regression, "Losing a previously correct command vetoes profile activation");
    }
}
