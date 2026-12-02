using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

// The phrase page: words the recognizer really heard ("host app") become extra phrases of a command, saved beside the settings.
internal static class SpeechExtraPhraseTests
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "re-extra-phrases-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "speech-extra-phrases.json");
        var previous = SpeechExtraPhrases.PathProvider;
        var previousSource = SpeechDictation.Source;
        var previousProfile = SpeechCalibration.PathProvider;
        var previousCapture = SpeechCalibrationService.Capture;
        SpeechCalibration.PathProvider = () => Path.Combine(root, "acoustic-profile.json");
        SpeechExtraPhrases.PathProvider = () => file;
        var previousMinimum = SpeechCommands.MinimumPercent;
        try
        {
            // the bar of confidence is an option: 80 percent (88 for one word) by default, 30 to 95 when set
            Func<string, float> needed = phrase => SpeechCommands.NeededConfidence(phrase);
            SpeechCommands.MinimumPercent = SpeechCommands.DefaultMinimumPercent;
            check(Math.Abs(needed("hoist up") - 0.80f) < 0.001f && Math.Abs(needed("hoist") - 0.88f) < 0.001f, "The default bar is 0.80, 0.88 for one word");
            SpeechController.SetMic(new System.Collections.Generic.Dictionary<string, object> { { "MinConfidence", 50 } });
            check(Math.Abs(needed("hoist up") - 0.50f) < 0.001f && Math.Abs(needed("hoist") - 0.58f) < 0.001f, "The option lowers the bar");
            SpeechController.SetMic(new System.Collections.Generic.Dictionary<string, object> { { "MinConfidence", 5 } });
            check(SpeechCommands.MinimumPercent == 30, "The bar never goes below 30 percent");
            SpeechController.SetMic(new System.Collections.Generic.Dictionary<string, object> { { "MinConfidence", 200 } });
            check(SpeechCommands.MinimumPercent == 95 && needed("hoist") <= 0.99f, "The bar never goes above 95 percent and a word never needs a sure thing");
            SpeechCommands.MinimumPercent = SpeechCommands.DefaultMinimumPercent;
            check(WindowsSpeechInput.EngineRejectionPercent() == 60, "The recognizer's own bar stays at its 60 by default");
            SpeechCommands.MinimumPercent = 50;
            check(WindowsSpeechInput.EngineRejectionPercent() == 40, "The recognizer's own bar stays under the program's bar");
            SpeechCommands.MinimumPercent = SpeechCommands.DefaultMinimumPercent;

            check(SpeechExtraPhrases.Clean("  Host,  APP! ") == "host app", "A phrase is cleaned to lower case words");
            check(SpeechExtraPhrases.Clean("...") == "", "A phrase of punctuation only is empty");

            var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), "EN", "en-US");
            var hoistUp = contract.Actions.First(action => action.Id == "begin_hoist_up");
            var other = contract.Actions.First(action => action.Id != "begin_hoist_up");

            var added = SpeechExtraPhrases.Add("EN", "begin_hoist_up", "Host app");
            check(added.Ok && added.Code == "added" && added.Phrase == "host app", "A heard phrase is added to the command");
            check(File.Exists(file), "The phrase is written to the file");
            var again = SpeechExtraPhrases.Add("EN", "begin_hoist_up", "host app");
            check(again.Ok && again.Code == "exists", "Adding the same phrase to the same command again changes nothing");
            check(SpeechExtraPhrases.For("EN")["begin_hoist_up"].Length == 1, "The repeated phrase is stored once");

            var conflict = SpeechExtraPhrases.Add("EN", other.Id, "host app");
            check(!conflict.Ok && conflict.Code == "conflict" && conflict.Other == "begin_hoist_up", "A phrase of another command is refused and names the owner");
            var baseConflict = SpeechExtraPhrases.Add("EN", other.Id, hoistUp.Phrases[0].ToUpperInvariant());
            check(!baseConflict.Ok && baseConflict.Code == "conflict" && baseConflict.Other == "begin_hoist_up", "A phrase of the contract is refused for another command, whatever its case");
            check(SpeechExtraPhrases.Add("EN", "no_such_command", "something").Code == "unknown_action", "An unknown command is refused");
            check(SpeechExtraPhrases.Add("EN", "begin_hoist_up", " ?! ").Code == "empty", "An empty phrase is refused");
            check(SpeechExtraPhrases.Add("EN", "begin_hoist_up", new string('a', 61)).Code == "too_long", "A phrase over 60 characters is refused");

            var merged = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), "EN", "en-US");
            SpeechExtraPhrases.Merge(merged, "EN");
            var mergedHoist = merged.Actions.First(action => action.Id == "begin_hoist_up").Phrases;
            check(mergedHoist.Contains("host app") && mergedHoist.Length == hoistUp.Phrases.Length + 1, "The extra phrase joins the grammar of its command");
            check(merged.Actions.Where(action => action.Id != "begin_hoist_up").Select(action => action.Phrases.Length).SequenceEqual(
                contract.Actions.Where(action => action.Id != "begin_hoist_up").Select(action => action.Phrases.Length)), "The other commands are not touched");
            var german = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), "DE", "de-DE");
            SpeechExtraPhrases.Merge(german, "DE");
            check(!german.Actions.First(action => action.Id == "begin_hoist_up").Phrases.Contains("host app"), "The phrases of one language are not used in another");
            var bridge = new MissionSpeechBridge(merged, new MissionSpeechContractTests.NoTransport(), () => 0);
            check(bridge.ActionIds.Count() == merged.Actions.Length, "The bridge accepts the contract with the extra phrases");

            check(SpeechExtraPhrases.Remove("EN", "begin_hoist_up", "HOST APP") && SpeechExtraPhrases.For("EN").Count == 0, "A phrase is removed");
            check(!SpeechExtraPhrases.Remove("EN", "begin_hoist_up", "host app"), "Removing a missing phrase reports it");

            File.WriteAllText(file, "{ this is not json");
            check(SpeechExtraPhrases.For("EN").Count == 0, "An unreadable file means no extra phrases");
            check(SpeechExtraPhrases.Add("EN", "begin_hoist_up", "hoist app").Ok && SpeechExtraPhrases.For("EN").Count == 1, "A new phrase replaces an unreadable file");

            // the one-shot dictation goes through the seam; the text is what the recognizer understood
            if (WindowsSpeechInput.AvailableCultures().Any(name => name.StartsWith("en-", StringComparison.OrdinalIgnoreCase)))
            {
                string askedCulture = ""; int askedSeconds = 0;
                string[] askedPhrases = new string[] { "unset" };
                SpeechDictation.Source = (culture, seconds, phrases) => { askedCulture = culture; askedSeconds = seconds; askedPhrases = phrases; return new SpeechDictation.Outcome { Text = "host app", Confidence = 0.4f }; };
                var heard = SpeechController.Dictate(new System.Collections.Generic.Dictionary<string, object> { { "Language", "EN" }, { "Seconds", 6 } });
                check(heard.GetType().GetProperty("Text").GetValue(heard).ToString() == "host app", "The dictation returns the words that were understood");
                check(askedCulture.StartsWith("en-", StringComparison.OrdinalIgnoreCase) && askedSeconds == 6 && askedPhrases == null, "The dictation uses the recognizer of the language and the requested time, with no grammar");

            }
            // Product phrase tests now require a verified acoustic profile, even for a legacy ASR/Compare payload.
            SpeechDictation.Source = (culture, seconds, phrases) => { throw new Exception("Native ASR fallback was invoked"); };
            SpeechCalibrationService.Capture = ambient => { throw new Exception("Uncalibrated phrase test opened capture"); };
            Func<object, string, string> field = (value, name) => Convert.ToString(value.GetType().GetProperty(name).GetValue(value));
            foreach (var oldEngine in new[] { "dtw" })
            {
                var tested = SpeechController.TestPhrase(new System.Collections.Generic.Dictionary<string, object>
                    { { "Language", "EN" }, { "Engine", oldEngine }, { "Compare", true } });
                check(field(tested, "Error") == "calibration_required" && field(tested, "Action") == "" && field(tested, "Accepted") == "False",
                    "The voice print engine without a trained command never opens capture or the native recognizer: " + oldEngine);
            }

        }
        finally
        {
            SpeechCommands.MinimumPercent = previousMinimum;
            SpeechExtraPhrases.PathProvider = previous;
            SpeechDictation.Source = previousSource;
            SpeechCalibration.PathProvider = previousProfile;
            SpeechCalibrationService.Capture = previousCapture;
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
