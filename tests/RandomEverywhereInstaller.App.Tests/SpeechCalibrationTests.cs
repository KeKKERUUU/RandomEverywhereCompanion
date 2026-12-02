using System.Text.Json;
using System.Windows.Controls;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void SpeechTimeoutFeedback()
    {
        using var f = new Fixture();
        var type = f.Vm.GetType();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)type.GetField("_settings", flags)!.GetValue(f.Vm)!;
        settings.SpeechEnabled = settings.SpeechConsent = true;
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture);
            foreach (var code in new[] { "timeout", "done" })
            {
                var state = System.Text.Json.JsonSerializer.SerializeToElement(new { Active = true, Mic = "Listening", Heard = "request police",
                    MissionReady = code != "timeout", OutcomeCode = code, OutcomeArg = "request_police" });
                type.GetMethod("ApplySpeechState", flags)!.Invoke(f.Vm, [state]);
                var expected = f.Localization.GetText("C.Speech.Out." + code, "request police");
                Check(f.Vm.SpeechBadge.Contains(expected) && f.Vm.SpeechLines.Contains(expected), culture + " hid the command result " + code);
                if (code == "done") Check(!f.Vm.SpeechLines.Contains(f.Localization.GetText("C.Speech.Out.timeout", "request police")),
                    culture + " retained the previous timeout");
            }
        }
    }

    private static void SpeechCalibrationWorkflow()
    {
        using var f = new Fixture();
        var options = f.Options();
        Check(options.FindName("SpeechCalibrationPanel") is Expander && options.FindName("SpeechTrainingOpen") is Button && options.FindName("SpeechTrainingDelete") is Button,
            "The voice print training is reachable from the voice options");
        Check(RandomEverywhereInstaller.App.Services.CompanionRuntimeClient.LimitFor("speech-state") < RandomEverywhereInstaller.App.Services.CompanionRuntimeClient.LimitFor("speech-dictate")
            && RandomEverywhereInstaller.App.Services.CompanionRuntimeClient.LimitFor("speech-model-install") > RandomEverywhereInstaller.App.Services.CompanionRuntimeClient.LimitFor("speech-dictate"),
            "A hung quick speech request is cut short so it cannot hold back the state poll and the snapshot");
        var trainingWindow =new RandomEverywhereInstaller.App.SpeechTrainingWindow(f.Vm);
        Check(trainingWindow.FindName("TrainRecord") is Button, "The training window builds with every resource it uses");
        trainingWindow.Close();
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            foreach (var key in new[] { "Title", "Help", "WizardHelp", "None", "Summary", "News", "Say", "Saved", "Record", "Skip", "Close", "Open", "StateNew", "StateChanged", "Error.too_quiet", "Error.clipped" })
                Check(f.Localization.GetText("C.Speech.Train." + key) != "C.Speech.Train." + key && !f.Localization.GetText("C.Speech.Train." + key).StartsWith('['), "Training text exists in " + culture + ": " + key);
            Check(f.Localization.GetText("C.Speech.Engine.Dtw").Contains("MFCC+DTW", StringComparison.Ordinal), "The voice print engine has its friendly name in " + culture);
        }
        f.Localization.SetCulture("it-IT");
        Check(f.Localization.GetText("C.Speech.Engine.Dtw") == "Motore a impronta vocale MFCC+DTW (da addestrare)", "The Italian name of the voice print engine is the agreed one");
        f.Localization.SetCulture("en-US");
        var type = typeof(RandomEverywhereInstaller.App.ViewModels.CompanionViewModel);
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)type.GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(f.Vm)!;
        settings.SpeechConsent = true; settings.SpeechEnabled = true; settings.SpeechEngine = string.Empty; settings.SpeechTrainedCommands = 0; f.Store.Save(settings);
        Check(f.Vm.SpeechEngineSetting == "windows" && !f.Vm.SpeechNeedsTraining, "Without a choice the Windows recognizer is the default");
        settings.SpeechEngine = "dtw"; f.Store.Save(settings);
        Check(f.Vm.SpeechEngineSetting == "dtw" && f.Vm.SpeechNeedsTraining && !f.Vm.SpeechEnabled && f.Vm.SpeechButtonText.Contains("TRAIN", StringComparison.Ordinal),
            "The voice print engine without a trained command keeps the voice commands off and the button asks for the training");

        var requests = new List<string>(); int records = 0; bool trained = false, changed = false;
        f.Vm.CalibrationTransport = (command, payload) =>
        {
            requests.Add(command);
            object data = command switch
            {
                "speech-training-status" => new
                {
                    Items = new object[]
                    {
                        new { Id = "accept_dispatch", Phrase = "accept dispatch", Rank = 0, Trained = trained, Changed = trained && changed, New = false },
                        new { Id = "show_briefing", Phrase = "show briefing", Rank = 1, Trained = false, Changed = false, New = trained && changed }
                    }
                },
                "speech-training-record" => ++records % 3 == 0 ? new { Action = "accept_dispatch", Count = 3, Done = true, Code = "" }
                    : new { Action = "accept_dispatch", Count = records % 3, Done = false, Code = "" },
                _ => new { Ok = true }
            };
            if (command == "speech-training-record" && records % 3 == 0) trained = true;
            return Task.FromResult(JsonSerializer.SerializeToElement(data));
        };
        f.Vm.SpeechTrainingRequested += () =>
        {
            Check(f.Vm.SpeechTrainRows.Count == 2 && f.Vm.SpeechTrainRows[0].Id == "accept_dispatch", "The training lists the commands from the most important");
            Check(f.Vm.SpeechTrainingPrompt.Contains("accept dispatch", StringComparison.Ordinal) && f.Vm.SpeechTrainingPrompt.Contains("1 of 3", StringComparison.Ordinal), "The first untrained command is offered first");
            for (var n = 0; n < 3; n++) ((AsyncRelayCommand)f.Vm.RecordSpeechTrainingCommand).ExecuteAsync().GetAwaiter().GetResult();
            Check(f.Vm.SpeechTrainRows[0].Trained && !f.Vm.SpeechNeedsTraining, "One trained command is enough: the engine is usable after the first command");
            Check(f.Vm.SpeechTrainingPrompt.Contains("show briefing", StringComparison.Ordinal), "After a command the training goes to the next one");
            return true;
        };
        ((AsyncRelayCommand)f.Vm.OpenSpeechTrainingCommand).ExecuteAsync().GetAwaiter().GetResult();
        Check(requests.Count(r => r == "speech-training-record") == 3 && requests.Contains("speech-training-cancel"), "Three examples are recorded for the command and the pending state is cleared when the window closes");
        Check(!f.Vm.SpeechNeedsTraining && f.Vm.SpeechEnabled && f.Vm.SpeechButtonText.Contains("Voice commands", StringComparison.Ordinal),
            "After a partial training the voice commands turn on and the button is the normal one");
        Check(!f.Vm.SpeechTrainingDot, "No dot while every listed command is current");
        changed = true;
        ((AsyncRelayCommand)f.Vm.OpenSpeechTrainingCommand).ExecuteAsync().GetAwaiter().GetResult();
        Check(f.Vm.SpeechTrainingDot, "A new or changed command shows the dot while the voice print engine is active");
        settings.SpeechEngine = "windows"; f.Store.Save(settings);
        Check(!f.Vm.SpeechTrainingDot && !f.Vm.SpeechNeedsTraining, "Another engine never shows the dot or asks for the training");
        settings.SpeechEngine = "dtw"; f.Store.Save(settings);
        ((AsyncRelayCommand)f.Vm.DeleteSpeechCalibrationCommand).ExecuteAsync().GetAwaiter().GetResult();
        Check(requests.Contains("speech-calibration-delete") && f.Vm.SpeechNeedsTraining, "Removing the trained commands asks for the training again");
    }
}
