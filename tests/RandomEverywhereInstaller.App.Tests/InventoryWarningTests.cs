using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void MissionLogsAreCopiedForSharing()
    {
        using var f = new Fixture(savedWorkFolder: true);
        Directory.CreateDirectory(f.WorkFolder);
        Directory.CreateDirectory(f.Vm.StoragePath);
        var sources = new[]
        {
            Path.Combine(f.WorkFolder, CompanionWorkFolderService.ManualSnapshotName),
            Path.Combine(f.WorkFolder, CompanionWorkFolderService.AutomaticSnapshotName)
        };
        foreach (var path in sources) File.WriteAllText(path, "fixture-" + Path.GetFileName(path));
        f.Vm.ApplyRuntimeLog(["fixture saved diagnostic"]);
        Check(f.Vm.SaveDiagnosticsTo(Path.Combine(f.Vm.StoragePath, "chosen.log")), "Explicit log export failed.");
        f.Vm.RefreshWorkFileViews();
        Check(f.Vm.LogFiles.Count(row => row.Exists) == 3, "Mission and app log rows are not shown together");
        foreach (var row in f.Vm.LogFiles.Where(row => row.Exists))
        {
            var original = File.ReadAllBytes(row.Path);
            var copy = f.Vm.PrepareDragFile(row);
            Check(copy is not null && copy != row.Path && File.ReadAllBytes(copy).SequenceEqual(original), "Drag-out did not prepare an independent file copy");
            Check(File.ReadAllBytes(row.Path).SequenceEqual(original) && row.When.Length > 0 && row.Detail.Contains(row.FileName, StringComparison.Ordinal), "Sharing changed the live log or hid filename/time");
        }
        Check(f.Vm.PrepareAllDragFiles().Length == 3, "Drag all did not collect the available logs");
    }

    private static void MissionLogDragSurvivesAHeldCopyAndExplainsFailures()
    {
        using var f = new Fixture(savedWorkFolder: true);
        Directory.CreateDirectory(f.WorkFolder);
        Directory.CreateDirectory(f.Vm.StoragePath);
        var source = Path.Combine(f.WorkFolder, CompanionWorkFolderService.ManualSnapshotName);
        File.WriteAllText(source, "snapshot-v1");
        f.Vm.RefreshWorkFileViews();
        var row = f.Vm.LogFiles.First(item => item.FileName == CompanionWorkFolderService.ManualSnapshotName);
        var first = f.Vm.PrepareDragFile(row);
        Check(first is not null && Path.GetFileName(first) == CompanionWorkFolderService.ManualSnapshotName, "The first drag must offer the snapshot under its own name");
        // The program that received the first drop (Discord, a browser) still holds that copy open: the next drag must not fail because of it.
        using (var held = new FileStream(first!, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            File.WriteAllText(source, "snapshot-v2");
            var second = f.Vm.PrepareDragFile(row);
            Check(second is not null && second != first && File.ReadAllText(second) == "snapshot-v2", "A held copy of the previous drag must not block the next one");
            Check(f.Vm.DragFailure is null, "A successful copy must not report a failure");
        }
        // A snapshot the mission has not written, and a source that disappears, say why nothing is dragged.
        var missing = new DragFileRow("Previous", CompanionWorkFolderService.PreviousMissionSnapshotName, string.Empty, string.Empty, false);
        Check(f.Vm.PrepareDragFile(missing) is null && !string.IsNullOrEmpty(f.Vm.DragFailure) && f.Vm.DragFailure.Contains(missing.FileName, StringComparison.Ordinal), "A missing snapshot must be named");
        File.Delete(source);
        Check(f.Vm.PrepareDragFile(row) is null && !string.IsNullOrEmpty(f.Vm.DragFailure), "A source deleted after listing must be explained");
        f.Vm.ShowDragFailure();
        Check(f.Vm.Status == f.Vm.DragFailure, "The reason must reach the status line");
        f.Vm.RefreshWorkFileViews();
        Check(f.Vm.PrepareAllDragFiles().All(File.Exists), "Drag all must only offer files that exist");
    }

    private static void AppLogIsSavedAutomaticallyAndNoticesFollowTheDot()
    {
        using var f = new Fixture(savedWorkFolder: true);
        Check(File.Exists(f.Vm.DefaultLogPath) == false, "Fixture log already exists");
        // Button / drag / closing: forced, no earlier save needed, no dialog.
        Check(f.Vm.AutoSaveDiagnostics(true) && File.Exists(f.Vm.DefaultLogPath), "A forced save must create the log without being asked where");
        var row = f.Vm.LogFiles.Last();
        Check(row.Exists && row.Path == Path.GetFullPath(f.Vm.DefaultLogPath), "After the first save the app log row must exist and be draggable");
        Check(f.Vm.PrepareDragFile(row) is { } copy && File.Exists(copy), "The saved log must be offered for drag");
        // After an error: a series of errors waits one minute between saves.
        Check(!f.Vm.AutoSaveDiagnostics(false), "A second save inside one minute must wait");
        Check(f.Vm.SaveLogCommand.CanExecute(null), "The save button has no command");
        f.Vm.SaveLogCommand.Execute(null);
        Check(f.Vm.Status.Contains("RandomEverywhereCompanion-", StringComparison.Ordinal), "The save button must say where the log went");
        var options = f.Options(); options.SelectPage("Tools");
        Check(options.FindName("SaveLogButton") is Button, "There is no save-log button beside the drag box");
        Check(options.FindName("MaintenanceSaveLogButton") is Button && options.FindName("MaintenanceAppLogDrag") is Border, "Maintenance must offer the app-log drag box with its save button, always");
        var notices = (FrameworkElement)options.FindName("MaintenanceNoticesMission");
        options.Measure(new Size(1000, 620)); options.Arrange(new Rect(0, 0, 1000, 620)); options.UpdateLayout(); Pump();
        Check(!f.Vm.HasAnyNotice && notices.Visibility != Visibility.Visible, "With no warning the notices column must not take space");
    }

    private static void SetupSettingsAndDiagnosticsLayoutIssues87To89()
    {
        using var f = new Fixture(savedWorkFolder: true);
        // 87: the final step names what it is doing.
        Check(!f.Vm.IsSetupBusy && f.Vm.SetupBusyText.Length == 0, "Issue 87: the setup must not look busy at rest");
        typeof(CompanionViewModel).GetField("_setupActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, true);
        f.Vm.SetupWork(2, "C.Setup.Work.Inventory");
        Check(f.Vm.IsSetupBusy && f.Vm.SetupBusyPercent > 25 && f.Vm.SetupBusyPercent < 32 && f.Vm.SetupBusyText.Contains('2') && f.Vm.SetupBusyText.Contains('7'), "Issue 87: step 2 of 7 was not shown: " + f.Vm.SetupBusyText);
        f.Vm.SetupWorkDone();
        Check(!f.Vm.IsSetupBusy, "Issue 87: the progress must end with the work");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            foreach (var key in new[] { "C.Setup.Work", "C.Setup.Work.Install", "C.Setup.Work.Inventory", "C.Setup.Work.Script", "C.Setup.Work.Sound", "C.Setup.Work.Scan", "C.Setup.Work.Voices", "C.Setup.Work.Engine", "C.ErrorReports.Earlier" })
                Check(f.Localization.GetText(key) != key, culture + ": missing text " + key);
        }
        // 89: advanced options sit in the free right column, open; Diagnostica has a second door.
        var options = f.Options(); options.SelectPage("General");
        var advanced = options.FindName("AdvancedSettingsExpander") as Expander;
        Check(advanced is not null && Grid.GetColumn(advanced) == 2 && advanced.IsExpanded, "Issue 89: advanced options must be open in the right column");
        Check(options.FindName("MaintenanceDiagnosticsButton") is Button, "Issue 89: Maintenance must offer Diagnostica");
    }

    private static void SpeechCommandsPageListsEveryActionOnceByPhase()
    {
        // Issue 85, V04/V05: the page is drawn from the contract of the mission and follows the live availability.
        using var f = new Fixture(savedWorkFolder: true);
        var rows = f.Vm.SpeechCommandRows;
        var commands = rows.Where(row => !row.IsHeader).ToArray();
        Check(commands.Length >= 33, "Issue 85: the page must list every action of the contract, got " + commands.Length);
        Check(commands.Select(row => row.Id).Distinct().Count() == commands.Length, "Issue 85: an action appears more than once");
        Check(commands.All(row => row.Title.Length > 0 && row.Detail.Length > 0), "Issue 85: a command has no phrase or no description");
        Check(rows.Count(row => row.IsHeader) >= 5 && rows[0].IsHeader, "Issue 85: commands must be divided by flight phase");
        f.Vm.SpeechCommandSearch = "dispatch";
        var found = f.Vm.SpeechCommandRows.Where(row => !row.IsHeader).ToArray();
        Check(found.Length > 0 && found.Length < commands.Length && found.All(row => (row.Title + " " + row.Detail).Contains("dispatch", StringComparison.OrdinalIgnoreCase)), "Issue 85: the search must filter the commands");
        f.Vm.SpeechCommandSearch = string.Empty;
        Check(f.Vm.SpeechCommandRows.Count(row => !row.IsHeader) == commands.Length, "Issue 85: clearing the search must bring every command back");

        var state = typeof(CompanionViewModel).GetField("_speechState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var refresh = typeof(CompanionViewModel).GetMethod("RefreshSpeechCommandRows", BindingFlags.Instance | BindingFlags.NonPublic)!;
        state.SetValue(f.Vm, System.Text.Json.JsonDocument.Parse("{\"MissionReady\":true,\"Available\":[\"skip\"]}").RootElement.Clone());
        refresh.Invoke(f.Vm, null);
        Check(f.Vm.SpeechCommandRows.Where(row => !row.IsHeader).Single(row => row.Id == "skip").Available &&
              f.Vm.SpeechCommandRows.Count(row => row.Available) == 1, "Issue 85: the live indicator must follow the mission availability");
        state.SetValue(f.Vm, System.Text.Json.JsonDocument.Parse("{\"MissionReady\":false,\"Available\":[\"skip\"]}").RootElement.Clone());
        refresh.Invoke(f.Vm, null);
        Check(!f.Vm.SpeechCommandRows.Any(row => row.Available), "Issue 85: no command is available while the mission is not ready");

        f.Vm.SpeechLanguage = f.Vm.SpeechLanguages.First(choice => choice.Id == "DE");
        refresh.Invoke(f.Vm, null);
        Check(f.Vm.SpeechCommandRows.Where(row => !row.IsHeader).Select(row => row.Title).Any(title => title.Contains("Einsatz", StringComparison.Ordinal)), "Issue 85: the phrases must follow the chosen speech language");

        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            foreach (var key in new[] { "C.Speech.Commands.Title", "C.Speech.Commands.Search", "C.Speech.Commands.Count", "C.Speech.Commands.Phases", "C.Speech.Commands.Now",
                "C.Speech.Phase.before_mission", "C.Speech.Phase.flight_to_scene", "C.Speech.Phase.approach_landing", "C.Speech.Phase.ground_operations",
                "C.Speech.Phase.hoist", "C.Speech.Phase.transport", "C.Speech.Phase.hospital", "C.Speech.Phase.return" })
                Check(f.Localization.GetText(key) != key, culture + ": missing text " + key);
        }
        var options = f.Options(); options.SelectPage("Speech");
        Check(options.FindName("SpeechCommandsExpander") is Expander && options.FindName("SpeechCommandList") is ItemsControl, "Issue 85: the voice page must hold the commands list");

        // Phrase page: the words the recognizer heard become extra phrases of a command; they are listed on the command and can be removed.
        Check(options.FindName("SpeechPendingPanel") is Border && options.FindName("SpeechPendingBox") is TextBox && options.FindName("SpeechExtraList") is ItemsControl && options.FindName("SpeechSearchTest") is Button,
            "Phrase page: the voice page must hold the pending phrase box and the list of the user's phrases");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            foreach (var key in new[] { "Say", "SayHint", "Listening", "Pending", "Add", "Discard", "Remove", "Mine", "Added", "Exists", "Conflict", "Empty", "TooLong", "Limit", "Silence", "Failed", "Unknown", "Removed", "Test", "TestHint", "TestSearchHint", "AvailableDot", "Help", "ListeningAny", "TestOk", "TestOther", "TestWeak", "TestUnknown", "NoAudio" })
                Check(f.Localization.GetText("C.Speech.Phrases." + key) != "C.Speech.Phrases." + key, culture + ": missing text C.Speech.Phrases." + key);
        }
        f.Localization.SetCulture("en-US");
        f.Vm.SpeechLanguage = f.Vm.SpeechLanguages.First(choice => choice.Id == "EN");
        refresh.Invoke(f.Vm, null);
        var extras = typeof(CompanionViewModel).GetField("_speechExtras", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var extrasLanguage = typeof(CompanionViewModel).GetField("_speechExtrasLanguage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        extras.SetValue(f.Vm, new Dictionary<string, string[]> { ["begin_hoist_up"] = ["host app"] });
        extrasLanguage.SetValue(f.Vm, "EN");
        typeof(CompanionViewModel).GetMethod("ApplySpeechExtras", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(f.Vm.SpeechCommandRows.Single(row => row.Id == "begin_hoist_up").ExtraText.Contains("host app", StringComparison.Ordinal) &&
              f.Vm.SpeechCommandRows.Where(row => !row.IsHeader && row.Id != "begin_hoist_up").All(row => row.ExtraText.Length == 0), "Phrase page: the extra phrase shows only on its own command");
        Check(f.Vm.HasSpeechExtras && f.Vm.SpeechExtraRows.Single().Phrase == "host app" && f.Vm.SpeechExtraRows.Single().ActionId == "begin_hoist_up", "Phrase page: the user's phrases are listed for removal");
        Check(!f.Vm.AddSpeechPhraseCommand.CanExecute(null), "Phrase page: nothing can be added before a phrase was heard");
        typeof(CompanionViewModel).GetMethod("SetSpeechPending", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, ["begin_hoist_up", "begin hoisting", "host app"]);
        Check(f.Vm.HasSpeechPending && f.Vm.AddSpeechPhraseCommand.CanExecute(null) && f.Vm.SpeechPendingCommand == "begin hoisting" && f.Vm.SpeechPendingLabel.Length > 0, "Phrase page: a heard phrase waits for the user's decision");
        f.Vm.SpeechPendingPhrase = "   ";
        Check(!f.Vm.SpeechPendingLabel.Contains("{0}", StringComparison.Ordinal), "Phrase page: the label of the heard phrase is complete, the command is shown apart");
        Check(!f.Vm.AddSpeechPhraseCommand.CanExecute(null), "Phrase page: an empty phrase cannot be added");
        var tested = typeof(CompanionViewModel).GetField("_speechTested", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm) as HashSet<string>;
        tested!.Add("begin_hoist_up");
        typeof(CompanionViewModel).GetField("_speechDetected", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, "begin_hoist_up");
        f.Vm.SpeechCommandSearch = "hoist";
        Check(f.Vm.SpeechCommandRows.Single(row => row.Id == "begin_hoist_up").Tested && f.Vm.SpeechCommandRows.Single(row => row.Id == "begin_hoist_up").Detected, "Phrase page: the green dot and the highlight survive a rebuild of the list");
        Check(f.Vm.SpeechCommandRows.Where(row => !row.IsHeader && row.Id != "begin_hoist_up").All(row => !row.Tested && !row.Detected), "Phrase page: only the tested command is marked");
        f.Vm.SpeechCommandSearch = string.Empty;
        f.Vm.DiscardSpeechPhraseCommand.Execute(null);
        Check(!f.Vm.HasSpeechPending, "Phrase page: discarding clears the pending phrase");
        f.Vm.SpeechLanguage = f.Vm.SpeechLanguages.First(choice => choice.Id == "DE");
        refresh.Invoke(f.Vm, null);
        Check(f.Vm.SpeechCommandRows.Where(row => !row.IsHeader).All(row => row.ExtraText.Length == 0) && !f.Vm.HasSpeechExtras, "Phrase page: the phrases of one language are not shown in another");

        // Recognizer choice and minimum confidence (the voice is understood, but not with the default bar of an accent or a headset)
        Check(options.FindName("SpeechEngineBox") is ComboBox && options.FindName("SpeechConfidenceSlider") is Slider && options.FindName("SpeechRecognizerBox") is null, "Recognition: the voice page holds one recognizer choice (Windows, Vosk, Whisper) and the confidence slider, no separate Windows recognizer");
        Check(options.FindName("SpeechModelInstall") is Button && options.FindName("SpeechModelRemove") is Button && options.FindName("SpeechWhisperModelBox") is null, "Recognition: install or repair and remove are on the page; Tiny and Base are entries of the one list, not a second choice");
        Check(options.FindName("SpeechCompareExpander") is Expander { IsExpanded: false } && options.FindName("SpeechCompareButton") is Button, "Recognition: the comparison of the engines is small and closed by default");
        Check(options.FindName("SpeechMicBox") is ComboBox, "Microphones: the list is named so the page can follow the devices");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            foreach (var key in new[] { "EngineLabel", "EngineHint", "Engine.Windows", "Engine.WindowsCulture", "Engine.Vosk", "Engine.Whisper", "Engine.WindowsHint", "Engine.VoskHint", "Engine.WhisperHint", "Model.Install", "Model.Repair", "Model.Remove", "Model.RemoveConfirm", "Model.Installing", "Model.LineMissing", "Engine.WhisperTiny", "Engine.WhisperBase", "Phrases.NotInstalled", "Compare.Title", "Compare.Line", "ConfidenceLabel", "ConfidenceHint", "ConfidenceText" })
                Check(f.Localization.GetText("C.Speech." + key) != "C.Speech." + key, culture + ": missing text C.Speech." + key);
            foreach (var key in new[] { "EngineLabel", "EngineDownload", "Sum.Engine", "Act.Engine", "Work.Engine" })
                Check(f.Localization.GetText("C.Setup." + key) != "C.Setup." + key, culture + ": missing text C.Setup." + key);
        }
        f.Localization.SetCulture("en-US");
        Check(f.Vm.SpeechEngines.Count >= 3 && f.Vm.SpeechEngines.Any(choice => choice.Id == "vosk") && f.Vm.SpeechEngines.Any(choice => choice.Id == "whisper-base") && f.Vm.SpeechEngines.All(choice => choice.Detail.Length > 0), "Recognition: the list holds Windows, Vosk and Whisper, each with its tooltip");
        Check(f.Vm.SpeechEngine is { } first && first.Id.StartsWith("windows", StringComparison.Ordinal) && !f.Vm.SpeechShowModelPanel, "Recognition: Windows is the default and has no model panel");
        Check(f.Vm.SpeechEngines.Any(choice => choice.Id == "whisper-tiny") && f.Vm.SpeechEngines.Any(choice => choice.Id == "whisper-base") && !f.Vm.SpeechEngines.Any(choice => choice.Id == "whisper"), "Recognition: Whisper Tiny and Whisper Base are two entries of the same list");
        f.Vm.SpeechEngine = f.Vm.SpeechEngines.First(choice => choice.Id == "whisper-tiny");
        Check(f.Vm.SpeechShowModelPanel && f.Vm.SpeechWhisperModelSetting == "tiny" && f.Vm.SpeechEngineSetting == "whisper", "Recognition: Whisper Tiny shows install and remove and saves the tiny model");
        f.Vm.SpeechEngine = f.Vm.SpeechEngines.First(choice => choice.Id == "whisper-base");
        Check(f.Vm.SpeechWhisperModelSetting == "base", "Recognition: Whisper Base saves the base model");
        f.Vm.SpeechEngine = f.Vm.SpeechEngines.First(choice => choice.Id == "vosk");
        Check(f.Vm.SpeechShowModelPanel, "Recognition: Vosk shows install and remove");
        f.Vm.SpeechEngine = f.Vm.SpeechEngines.First(choice => choice.Id.StartsWith("windows", StringComparison.Ordinal));
        Check(!f.Vm.SpeechShowModelPanel, "Recognition: going back to Windows hides the model panel");
        Check(f.Vm.SetupEngines.Count == 4 && f.Vm.SetupEngines.Any(choice => choice.Id == "dtw") && f.Vm.SetupEngines.All(choice => choice.Detail.Length > 0), "Wizard: Windows, Vosk and Whisper are offered, with their tooltips");
        Check(f.Vm.SpeechMinConfidence == 80 && f.Vm.SpeechMinConfidenceText.Contains("80 %", StringComparison.Ordinal) && f.Vm.SpeechMinConfidenceText.Contains("88 %", StringComparison.Ordinal), "Recognition: the default bar is 80 percent, 88 for one word");
        f.Vm.SpeechMinConfidence = 55;
        Check(f.Vm.SpeechMinConfidence == 55 && f.Vm.SpeechMinConfidenceText.Contains("55 %", StringComparison.Ordinal) && f.Vm.SpeechMinConfidenceText.Contains("63 %", StringComparison.Ordinal), "Recognition: the bar follows the slider");
        f.Vm.SpeechMinConfidence = 5;
        Check(f.Vm.SpeechMinConfidence == 30, "Recognition: the bar never goes below 30 percent");
        f.Vm.SpeechMinConfidence = 80;
    }

    private static void AcceptedInventoryWarningIsVisible()
    {
        using var f = new Fixture();
        var definition = new PackageDefinition("fixture", "Fixture", true, 1, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, "https://example.test");
        var result = new PackageScanResult(definition, PackageState.Installed, null, [], "details") { HasVerificationWarning = true };
        var shell = new CompanionWindow(f.Vm);
        try
        {
            var installer = new InstallerView();
            var list = (ListBox)installer.FindName("CommunityPackageList");
            foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
            {
                f.Localization.SetCulture(culture);
                var warning = f.Localization.GetText("Package.VerificationWarning");
                var row = new PackageStatusViewModel(result, f.Localization.GetText("PackageState.Installed"), "required", verificationWarningText: warning);
                Check(row.HasVerificationWarning && row.VerificationWarning == warning && row.StatusColor == "#F3BF5B", "Accepted version hides warning presentation");
                Check(row.Result.RequirementSatisfied && !row.ShowDownload && row.SortRank == 4, "Warning changed acceptance or offered a downgrade");
                foreach (var template in new[] { (DataTemplate)shell.Resources["PackageRow"], list.ItemTemplate })
                {
                    var view = (FrameworkElement)template.LoadContent();
                    view.DataContext = row;
                    view.Measure(new Size(520, double.PositiveInfinity));
                    view.Arrange(new Rect(0, 0, 520, view.DesiredSize.Height)); view.UpdateLayout(); Pump();
                    var text = Descendants(view).OfType<TextBlock>().Single(block => block.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == "VerificationWarning");
                    Check(text.Text == warning && text.Visibility == Visibility.Visible && text.ActualHeight > 0, culture + ": inventory warning was not rendered");
                }
                var exact = new PackageStatusViewModel(result with { HasVerificationWarning = false }, "installed", "required", verificationWarningText: warning);
                Check(!exact.HasVerificationWarning && exact.VerificationWarning.Length == 0 && exact.StatusColor == "#38D985", "Exact installation is falsely warned");
            }
        }
        finally { shell.CloseAfterUpdate(); Pump(); }
    }

    private static void AcceptedInventoryWarningDoesNotFlagMandatoryAddonMissing()
    {
        using var f = new Fixture(savedCommunity: true);
        typeof(CompanionViewModel).GetField("_inventoryReady", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, true);
        var definition = new PackageDefinition("fixture", "Fixture", true, 1, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, "https://example.test");
        var warningResult = new PackageScanResult(definition, PackageState.Installed, null, [], "details") { HasVerificationWarning = true };
        var warningRow = new PackageStatusViewModel(warningResult, f.Localization.GetText("PackageState.Installed"), "required", verificationWarningText: "warning");
        f.Vm.InstalledPackages.Add(warningRow);
        Check(!f.Vm.MandatoryAddonsMissing, "Installed mandatory add-on with verification warning was falsely reported as missing");
        Check(f.Vm.MandatoryAddonsText == f.Localization.GetText("C.Mission.MandatoryMissing", "0"), "Mandatory missing count is not 0 for installed add-on with warning");

        var missingResult = new PackageScanResult(new PackageDefinition("missing", "Missing", true, 2, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, "https://example.test"), PackageState.RequiredMissing, null, [], "not found");
        var missingRow = new PackageStatusViewModel(missingResult, f.Localization.GetText("PackageState.RequiredMissing"), "required");
        f.Vm.InstalledPackages.Add(missingRow);
        Check(f.Vm.MandatoryAddonsMissing, "Truly missing mandatory add-on was not detected");
        Check(f.Vm.MandatoryAddonsText == f.Localization.GetText("C.Mission.MandatoryMissing", "1"), "Mandatory missing count did not report 1 for missing package");
    }

    private static void AddonsAndUpdatesPresentationAgreeAcrossLanguages()
    {
        using var f = new Fixture(savedCommunity: true);
        var def = new PackageDefinition("IT_VEHICLES", "H145 Action Pack Vehicles IT", false, 40, ".*", new HashSet<SimulatorType>(), "https://flightsim.to", "68ponyGT", "1.1");
        var warningResult = new PackageScanResult(def, PackageState.Installed, null, [], "different") { HasVerificationWarning = true };
        
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            var warningText = f.Localization.GetText("Package.VerificationWarning");
            var orAbove = f.Localization.GetText("C.Pkg.OrAbove");
            var row = new PackageStatusViewModel(warningResult, f.Localization.GetText("PackageState.Installed"), "Optional", "1.1",
                orAboveText: orAbove, verificationWarningText: warningText);

            // C07: InfoLine identifies the requirement clearly, distinct from installed version
            Check(row.InfoLine.Contains("v1.1", StringComparison.Ordinal), culture + ": InfoLine must contain version");
            Check(row.InfoLine.Contains("Optional", StringComparison.Ordinal) || row.InfoLine.Contains("1.1", StringComparison.Ordinal), culture + ": Requirement must be labeled");

            // Check Updates AddonUpdateRow presentation agreement
            f.Vm.InstalledPackages.Clear();
            f.Vm.InstalledPackages.Add(row);
            typeof(CompanionViewModel).GetMethod("RefreshAddonRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
            var updateRow = f.Vm.AddonRows.FirstOrDefault(r => r.Title == row.Name);
            Check(updateRow is not null, culture + ": update row missing");
            // Add-ons and Updates must agree: both present the warning text
            Check(updateRow!.State == warningText, culture + ": Updates state must match Add-ons warning state");
            Check(updateRow.Detail == row.InfoLine, culture + ": Updates detail must match Add-ons InfoLine");
        }
    }

    private static void RecoveryFoldersAreAccessibleAndPreserved()
    {
        using var f = new Fixture();
        var options = f.Options(); options.SelectPage("Tools");
        var button = (Button)options.FindName("OpenRecoveryFoldersButton");
        Check(button.GetBindingExpression(Button.CommandProperty)?.ParentBinding.Path.Path == nameof(f.Vm.OpenRecoveryFoldersCommand), "Recovery folders have no UI entry point");
        var backup = Directory.CreateDirectory(Path.Combine(f.Vm.DataStoragePath, "Backups")).FullName;
        File.WriteAllText(Path.Combine(backup, "old.zip"), "old backup");
        foreach (var name in new[] { "PackageBackups", "SoundXmlRecovery", "RestoreRecovery" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(f.Vm.DataStoragePath, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "retain.bin"), "keep recovery");
        }
        Check(CompanionViewModel.ClearBackups(backup, null) == 1, "Ordinary backup cleanup did not run");
        foreach (var name in new[] { "PackageBackups", "SoundXmlRecovery", "RestoreRecovery" })
            Check(File.ReadAllText(Path.Combine(f.Vm.DataStoragePath, name, "retain.bin")) == "keep recovery", "Cleanup removed separate recovery data");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            // The backup actions are on the App tab of the Tools page: select it, as the person would.
            for (DependencyObject node = button; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
                if (node is TabItem item && item.Parent is TabControl tabs) { tabs.SelectedItem = item; break; }
            options.Measure(new Size(1000, 620)); options.Arrange(new Rect(0, 0, 1000, 620)); options.UpdateLayout(); Pump();
            Check(button.Content as string == f.Localization.GetText("C.Backup.RecoveryOpen"), culture + ": recovery action did not relocalize");
            Check(button.ActualHeight > 0, culture + ": recovery action is not laid out");
        }
    }
}
