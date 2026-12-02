using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

// Incremental training of the voice print engine: one command at a time, usable after the first, new and changed commands detected.
internal static class SpeechTrainingTests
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
    static Dictionary<string, object> With(Dictionary<string, object> source, string action) { var copy = new Dictionary<string, object>(source); copy["Action"] = action; return copy; }
    static object P(object value, string name) { return value.GetType().GetProperty(name).GetValue(value); }
    static object[] Items(object status) { return ((IEnumerable)P(status, "Items")).Cast<object>().ToArray(); }

    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "re-training-" + Guid.NewGuid().ToString("N"));
        var previous = SpeechCalibration.PathProvider; var previousCapture = SpeechCalibrationService.Capture;
        SpeechCalibration.PathProvider = () => Path.Combine(root, "profile.json");
        try
        {
            var payload = new Dictionary<string, object> { { "Language", "EN" }, { "Consent", true } };
            var first = SpeechTraining.Importance[0]; var second = SpeechTraining.Importance[1];
            var status = SpeechTraining.Status(payload);
            var items = Items(status);
            check(!(bool)P(status, "Ready") && items.Length >= 40 && P(items[0], "Id").ToString() == first && P(items[1], "Id").ToString() == second,
                "The training lists every command from the most important and nothing is trained at first");
            var rank = items.Select(i => (int)P(i, "Rank")).ToArray();
            check(rank.SequenceEqual(rank.OrderBy(r => r)), "The list follows the importance order");

            int step = 0; SpeechCalibrationService.Capture = ambient => Voice(0, step++);
            payload["Action"] = first;
            var one = SpeechTraining.Record(payload); var two = SpeechTraining.Record(payload);
            check(!(bool)P(one, "Done") && (int)P(two, "Count") == 2, "Each spoken example is counted and nothing is saved before the third");
            var three = SpeechTraining.Record(payload);
            check((bool)P(three, "Done") && File.Exists(SpeechCalibration.PathProvider()), "The third example saves the command at once");
            status = SpeechTraining.Status(payload);
            check((bool)P(status, "Ready") && (int)P(status, "Trained") == 1 && (bool)P(Items(status)[0], "Trained"), "One trained command makes the engine ready");

            var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), "EN", "en-US");
            var profile = SpeechCalibration.Load(SpeechCalibrationService.Context(payload, contract));
            check(profile != null && profile.Schema == 3 && profile.Acoustic && profile.Improved && profile.Examples.Count == 3, "A partial profile loads with three examples");
            profile.AcousticModel = SpeechAcousticStore.Load(profile); SpeechTraining.Refresh(profile, contract);
            var match = SpeechCalibration.MatchAcoustic(profile, Voice(0, 9));
            check(!string.IsNullOrEmpty(match.Phrase), "The partially trained engine recognizes the trained command: " + match.Phrase + " " + match.DtwDistance);

            payload["Action"] = second; step = 0; SpeechCalibrationService.Capture = ambient => Voice(1, step++);
            SpeechTraining.Record(payload); SpeechTraining.Record(payload); SpeechTraining.Record(payload);
            status = SpeechTraining.Status(payload);
            check((int)P(status, "Trained") == 2, "A second command is added without losing the first");

            payload["Action"] = first; SpeechCalibrationService.Capture = ambient => Voice(0, 1);
            SpeechTraining.Record(payload);
            check(P(SpeechTraining.Record(payload), "Code").ToString() == "duplicate", "The same recording twice is refused");
            SpeechTraining.Cancel();

            SpeechCalibrationService.Capture = ambient => new byte[64000];
            check(P(SpeechTraining.Record(payload), "Code").ToString() == "too_quiet", "Silence is refused");
            SpeechTraining.Cancel();

            // a changed phrase and a new command are reported after the contract moves
            var saved = SpeechCalibration.Load(SpeechCalibrationService.Context(payload, contract));
            saved.PhraseStamp[first] = "other-phrase"; saved.Known.Remove(SpeechTraining.Importance[5]);
            SpeechCalibration.Save(WithDrafts(saved));
            status = SpeechTraining.Status(payload);
            check((int)P(status, "Changed") == 1 && (int)P(status, "New") >= 1, "A changed phrase and a command added since the training are reported");

            var removed = SpeechTraining.Delete(With(payload, first));
            check((int)P(removed, "Trained") == 1, "One command can be removed on its own");
            SpeechTraining.Delete(With(payload, second));
            check(!(bool)P(SpeechTraining.Status(payload), "Ready") && !File.Exists(SpeechCalibration.PathProvider()), "Removing the last command removes the profile");
        }
        finally
        {
            SpeechCalibration.PathProvider = previous; SpeechCalibrationService.Capture = previousCapture;
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // Re-saves a loaded profile (its examples are read back as drafts, as the training itself does).
    static SpeechCalibration.Profile WithDrafts(SpeechCalibration.Profile profile)
    {
        profile.AcousticModel = SpeechAcousticStore.Load(profile);
        profile.DraftExamples = SpeechAcousticStore.ReadDrafts(profile);
        return profile;
    }
}
