using System.Reflection;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    // Issue 154 C01/C10: the crew button and the texts built in code follow the crew and the language.
    private static void ManageVoicesButtonFollowsCrewAndLanguage()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        ApplyPackSnapshot(vm, [Pack("EN", 16)], "", "EN");
        var notifications = new HashSet<string>();
        vm.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? "");
        if (!vm.IsSyntheticMode) vm.GetType().GetProperty("IsSyntheticMode")!.GetSetMethod(true)?.Invoke(vm, [true]);
        f.Localization.SetCulture("it-IT");
        Check(notifications.Contains(nameof(vm.ManageVoicesSuffix)) && notifications.Contains(nameof(vm.MissionAudioNote)), "Language change did not raise the crew button and the mission audio note");
        Check(vm.ManageVoicesCrewText == vm.L["C.Crew.Of"].Replace("{0}", "1"), "Crew text did not follow the language: " + vm.ManageVoicesCrewText);
        notifications.Clear();
        typeof(CompanionViewModel).GetField("_crewProfile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, 3);
        f.Localization.SetCulture("en-US");
        Check(vm.ManageVoicesCrewText.EndsWith('3') && vm.ManageVoicesCrewText.StartsWith("crew", StringComparison.OrdinalIgnoreCase), "Crew text lost the selected crew or the language: " + vm.ManageVoicesCrewText);
    }

    private static void ActorPreviewUsesEligiblePool()
    {
        var fixedVoice = new CompanionChoice("fixed", "Fixed");
        var first = new CompanionChoice("one", "First");
        var second = new CompanionChoice("two", "Second");
        CompanionChoice[] installed = [fixedVoice, first, second];
        var row = new ActorVoiceViewModel(8, "Dispatcher") { Voice = fixedVoice, Pool = ["missing", "one", "two"], Random = true };
        var previous = row.ChoosePreviewVoice(installed);
        for (var i = 0; i < 6; i++)
        {
            var next = row.ChoosePreviewVoice(installed);
            Check((next == first || next == second) && next != previous, "Preview repeated a voice or left the eligible pool");
            previous = next;
        }
        row.Random = false;
        Check(row.ChoosePreviewVoice(installed) == fixedVoice, "Fixed preview ignored its row voice");
        row.Random = true;
        row.Pool = ["missing"];
        Check(row.ChoosePreviewVoice(installed) == fixedVoice, "Unavailable pool should use the row voice");
        row.Pool = ["two"];
        Check(row.ChoosePreviewVoice(installed) == second && row.ChoosePreviewVoice(installed) == second && row.Voice == fixedVoice, "Single pool voice changed the actor assignment");
    }

    // Issue 154 C02: nothing edited means nothing pending, and a discard clears the state.
    private static void UneditedAudioIsNotPending()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        ApplyPackSnapshot(vm, [Pack("EN", 16)], "", "EN");
        Check(!vm.HasPendingAudioEdits, "Fresh load is reported as edited");
        vm.SyntheticVolume = vm.SyntheticVolume == 80 ? 70 : 80;
        Check(vm.HasPendingAudioEdits, "A real edit was not detected");
        vm.DiscardAudioEdits("all");
        Check(!vm.HasPendingAudioEdits, "Discard did not clear the pending state");
        Check(CompanionViewModel.DescribeAudioDifference("{\"Values\":{\"A\":1},\"Actors\":[],\"Sounds\":[]}", "{\"Values\":{\"A\":2},\"Actors\":[],\"Sounds\":[]}").Contains("A 1 -> 2", StringComparison.Ordinal), "Difference text is wrong");
    }

    // Issue 150 C01: the stored recognizer culture follows the speech language.
    private static void SpeechCultureFollowsLanguage()
    {
        using var f = new Fixture();
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        f.Vm.SpeechLanguage = f.Vm.SpeechLanguages.First(choice => choice.Id == "EN");
        settings.SpeechCulture = "en-GB";
        f.Vm.SpeechLanguage = f.Vm.SpeechLanguages.First(choice => choice.Id == "IT");
        Check(settings.SpeechCulture.Length == 0, "A recognizer culture of the old language stayed after the change: " + settings.SpeechCulture);
    }

    // Issue 153: ring toggles are one option each, an absent global shows the mission default, a value outside the choices is flagged and kept.
    private static readonly string[] YesNo = ["no", "yes"];
    private static void MissionSettingsCatalogueAndDefaults()
    {
        var catalogue = MissionSettingsModel.LoadCatalog();
        foreach (var global in new[] { "POLI_RNG_VISIBLE", "AMBU_RNG_VISIBLE" })
        {
            var option = catalogue.SingleOrDefault(o => o.Global == global);
            Check(option is not null && option.Choices.Select(c => c.Value?.ToString()).OrderBy(v => v).SequenceEqual(YesNo), global + " is not a yes/no option of the catalogue");
        }
        Check(!catalogue.Any(o => o.Global == "ambu_force"), "ambu_force is a side effect of the movement buttons, not an option");
        var withDefault = catalogue.First(o => o.Default is not null && o.Kind == "choice");
        var model = new MissionSettingsModel(catalogue, new System.Text.Json.Nodes.JsonObject());
        Check(model.Current(withDefault.Global)?.ToJsonString() == withDefault.Default!.ToJsonString() && !model.HasValue(withDefault.Global), "An absent global does not show the mission default");
        Check(!model.IsDirty, "Showing a default must not count as an edit");
        var choice = catalogue.First(o => o.Kind == "choice" && o.Choices.Count > 0);
        var odd = new MissionSettingsModel(catalogue, new System.Text.Json.Nodes.JsonObject { [choice.Global] = 987654 });
        Check(odd.IsOutsideChoices(choice) && odd.Current(choice.Global)!.ToJsonString() == "987654" && !odd.IsDirty, "A value outside the choices is not flagged or was dropped");
    }

    // Issue 153 C06 (mixed solution): every text of the catalogue has a mission key or an application key; the application keys exist and are translated, English is the fallback.
    private static void MissionSettingsTextsAreTranslatable()
    {
        using var f = new Fixture();
        var catalogue = MissionSettingsModel.LoadCatalog();
        var keys = catalogue.SelectMany(o => new[] { o.LabelKey, o.SectionKey }.Concat(o.Choices.Select(c => c.Key))).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToArray();
        Check(catalogue.All(o => !string.IsNullOrEmpty(o.LabelKey) && !string.IsNullOrEmpty(o.SectionKey)), "An option or a section of the catalogue has no key");
        f.Localization.SetCulture("it-IT");
        var own = keys.Where(k => k!.StartsWith("C.", StringComparison.Ordinal)).ToArray();
        Check(own.Length > 0 && own.All(k => !f.Localization.GetText(k!).StartsWith('[')), "An application key of the catalogue is missing from the language files");
        var model = new MissionSettingsModel(catalogue, null) { Translate = key => key.StartsWith("C.", StringComparison.Ordinal) ? f.Localization.GetText(key) : null };
        var option = catalogue.First(o => o.LabelKey!.StartsWith("C.", StringComparison.Ordinal));
        Check(model.Text(option.LabelKey, option.Label) != option.Label, "The label of " + option.Global + " was not translated in Italian");
        var unknown = new MissionSettingsModel(catalogue, null) { Translate = _ => null };
        Check(unknown.Text(option.LabelKey, option.Label) == option.Label, "A text without translation must fall back to English");
    }

    // Issue 163: CICERS OSM (value 3) is shown but locked: only the mission sets it; the explanation exists in every language.
    private static void CicersOsmChoiceIsLocked()
    {
        using var f = new Fixture();
        var catalogue = MissionSettingsModel.LoadCatalog();
        var service = catalogue.Single(o => o.Global == "DATAQUERYSERVICE");
        var cicers = service.Choices.Single(c => c.Title == "CICERS OSM");
        Check(cicers.Locked && cicers.Value?.ToString() == "3" && cicers.Key == "UI.0012", "CICERS OSM must be the locked choice 3 with the mission key UI.0012");
        Check(service.Choices.Where(c => c.Title != "CICERS OSM").All(c => !c.Locked), "Only CICERS OSM is locked");
        var model = new MissionSettingsModel(catalogue, new System.Text.Json.Nodes.JsonObject { ["DATAQUERYSERVICE"] = 3 });
        Check(!model.IsOutsideChoices(service) && model.Current("DATAQUERYSERVICE")!.ToJsonString() == "3" && !model.IsDirty, "A file holding 3 must show CICERS OSM, not an outside value, and not count as an edit");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            Check(!f.Localization.GetText("C.MSet.LockedChoiceNote").StartsWith('['), "The note of the locked choice is missing in " + culture);
        }
    }

    // Issue 149 C02: the Cancel of the voice command switch exists but is not offered while nothing is switching.
    private static void CancelSpeechOnlyWhileSwitching()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        Check(vm.CancelSpeechCommand is not null && !vm.IsSpeechOperation && !vm.CancelSpeechCommand.CanExecute(null), "Cancel of the voice commands must be unavailable when no switch is running");
    }

    // Issue 154 C11: the default output device entry follows the language of the application.
    private static void DefaultDeviceTextFollowsLanguage()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        vm.Devices.Add(new CompanionChoice("", vm.L["C.Audio.DefaultDevice"]));
        f.Localization.SetCulture("it-IT");
        Check(vm.Devices[0].Name == f.Localization.GetText("C.Audio.DefaultDevice") && vm.Devices[0].Name.Contains("predefinita", StringComparison.OrdinalIgnoreCase), "Default device did not become Italian: " + vm.Devices[0].Name);
        f.Localization.SetCulture("en-US");
        Check(vm.Devices[0].Name == "Windows default output", "Default device did not become English: " + vm.Devices[0].Name);
    }
}
