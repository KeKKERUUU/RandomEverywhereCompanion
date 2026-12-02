using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using System.Xml.Linq;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static readonly string[] RadioPreviewOrder = ["<radio:off>", "<ics>", "<radio>", "<radio:ext>", "<ics:wind>"];
    private static readonly string[] RadioPreviewTags = ["<radio>", "<ics>", "<ics:wind>", "<radio:ext>", "<radio:off>"];
    private static void CompanionShellConstruction()
    {
        using var f = new Fixture();
        // Construct the actual compiled shell, but never Show/Run it or fire Loaded.
        // This exercises bindings omitted by isolated options/connection fragments.
        var window = new RandomEverywhereInstaller.App.CompanionWindow(f.Vm);
        try
        {
            Pump();
            Check(!window.IsLoaded, "Shell construction unexpectedly activated startup");
            Check(ReferenceEquals(window.DataContext, f.Vm), "Shell lost its view model");
            f.Vm.HeadsetDevice = new RandomEverywhereInstaller.App.ViewModels.CompanionChoice("changed-output", "Changed output");
            Pump();
            Check(window.FindName("SaveMainAudioButton") is null, "The Sound page carries its own Save besides the one of the strip");
            Check(f.Vm.ShowShellSave, "Changed output has no Save in the strip");
            // Restore the fixture's original draft so normal close does not ask to discard it.
            f.Vm.HeadsetDevice = null;
            Pump();
            var output = (FrameworkElement)window.FindName("AudioOutputPanel");
            var choices = (FrameworkElement)window.FindName("AudioSourceChoices");
            var sound = (Grid)window.FindName("AudioPage");
            sound.Visibility = Visibility.Visible;
            foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
            foreach (var width in new[] { 1000d, 1200d })
            {
                f.Localization.SetCulture(culture);
                sound.Measure(new Size(width, 500)); sound.Arrange(new Rect(0, 0, width, 500)); sound.UpdateLayout(); Pump();
                Check(output.ActualHeight > 0 && choices.ActualHeight > 0, "Audio layout was not measured");
                Check(output.ActualHeight < 340, culture + ": output panel contains excessive empty space");
                Check(Math.Abs(output.TranslatePoint(new Point(), sound).Y - choices.TranslatePoint(new Point(), sound).Y) < 1,
                    culture + ": output panel is above the source boxes");
            }
            Check(Unhandled.Count == 0, "Shell has deferred binding failures");
            var customPreviewBox = (TextBox?)window.FindName("CustomPreviewText");
            var customPreviewBtn = (Button?)window.FindName("CustomPreviewButton");
            Check(customPreviewBox is not null && customPreviewBtn is not null, "Custom preview controls missing from shell");
            Check(ReferenceEquals(customPreviewBtn!.Command, f.Vm.CustomPreviewCommand), "Custom preview button command binding mismatch");
            Check(f.Vm.TestText == "<actor1><speed:1.1><vol:70>This is a test.", "Default custom preview test text changed");
            var options = f.Options();
            options.SelectPage("Diagnostics");
            var engine = (TextBlock)options.FindName("DiagnosticEngineVersion");
            Check(engine.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == "EngineVersion", "Engine version is missing from diagnostics");
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    // Every page of the real shell and the mapping picker: no control may render its type name instead of its label,
    // and the two voice sources are two buttons side by side.
    private static void NoPageRendersTypeNames()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        var window = new RandomEverywhereInstaller.App.CompanionWindow(f.Vm);
        try
        {
            var root = (FrameworkElement)window.Content;
            var options = (CompanionOptionsView)window.FindName("InlineOptions");
            var section = typeof(CompanionViewModel).GetProperty("Section")!;
            var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
            foreach (var recorded in new[] { false, true })
            {
                settings.AudioMode = recorded ? RandomEverywhereInstaller.Core.Companion.CompanionAudioMode.Recorded : RandomEverywhereInstaller.Core.Companion.CompanionAudioMode.Synthetic;
                typeof(CompanionViewModel).GetMethod("OnPropertiesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, [new[] { nameof(f.Vm.IsRecordedMode), nameof(f.Vm.IsSyntheticMode), nameof(f.Vm.HasRecordedPacks) }]);
                foreach (var page in new[] { "Home", "Mission", "Audio", "General", "MissionUpdate", "Tools", "WorldData", "Speech", "Voices", "Setup" })
                {
                    section.SetValue(f.Vm, page is "Home" or "Mission" or "Audio" or "Setup" ? page : "Options");
                    if (page is not ("Home" or "Mission" or "Audio" or "Setup")) options.SelectPage(page);
                    foreach (var culture in new[] { "it-IT", "en-US" })
                    {
                        f.Localization.SetCulture(culture);
                        root.Measure(new Size(1180, 760)); root.Arrange(new Rect(0, 0, 1180, 760)); root.UpdateLayout(); Pump();
                        var bad = Descendants(root).OfType<TextBlock>().FirstOrDefault(text => text.Text.Contains("System.Windows.", StringComparison.Ordinal));
                        Check(bad is null, culture + " " + page + (recorded ? " (recorded)" : " (synthetic)") + " renders a control type name: " + bad?.Text);
                    }
                }
            }
            section.SetValue(f.Vm, "Audio");
            root.Measure(new Size(1180, 760)); root.Arrange(new Rect(0, 0, 1180, 760)); root.UpdateLayout(); Pump();
            var sources = (System.Windows.Controls.Primitives.UniformGrid)window.FindName("AudioSourceChoices");
            var buttons = sources.Children.OfType<Button>().ToArray();
            Check(buttons.Length == 2 && buttons[0].TranslatePoint(new Point(), sources).X < buttons[1].TranslatePoint(new Point(), sources).X
                && Math.Abs(buttons[0].TranslatePoint(new Point(), sources).Y - buttons[1].TranslatePoint(new Point(), sources).Y) < 1, "Synthetic and recorded are not two buttons side by side");
            Check(buttons[0].Content as string != buttons[1].Content as string, "The two voice sources carry the same label");
        }
        finally { window.CloseAfterUpdate(); Pump(); }
        var picker = new RandomEverywhereInstaller.App.MappingPacksWindow([new MappingPackRow("Dustin", "Dustin", "240 recordings"), new MappingPackRow("Kekkeru", "Kekkeru", "234 recordings")], key => key);
        try
        {
            var list = (ListBox)picker.FindName("PackList");
            Check(list.Items.Count == 2, "The mapping picker does not list the packs");
            // The picker is never shown, so its rows are not generated: render one row's template on its own.
            var tick = (CheckBox)list.ItemTemplate.LoadContent();
            tick.DataContext = list.Items[0];
            tick.Measure(new Size(500, 100)); tick.Arrange(new Rect(0, 0, 500, 100)); tick.UpdateLayout(); Pump();
            var texts = Descendants(tick).OfType<TextBlock>().Select(text => text.Text + string.Concat(text.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text))).ToArray();
            Check(texts.Any(text => text.Contains("Dustin", StringComparison.Ordinal)) && !texts.Any(text => text.Contains("System.Windows.", StringComparison.Ordinal)), "The mapping picker row does not render the pack name: " + string.Join(" | ", texts));
        }
        finally { picker.Close(); }
    }

    // Picking in the setup sound list (installed pack, base pack, pack still to download) must not re-enter the combo box (stack overflow in 1.2.49).
    private static void SetupSoundListSurvivesEveryPick()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        {
            var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
            settings.AudioMode = RandomEverywhereInstaller.Core.Companion.CompanionAudioMode.Recorded;
            f.Vm.AppHandlesMissionAudio = true;
            typeof(CompanionViewModel).GetMethod("OnPropertiesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, [new[] { nameof(f.Vm.IsRecordedMode), nameof(f.Vm.IsSyntheticMode) }]);
            f.Vm.RecordedPacks.Add(new CompanionChoice(@"C:\Community\mission\Sound\SoundMappings.xml", CompanionViewModel.RecordedPackDisplayName("Andrew"), "274 sounds"));
            f.Vm.RecordedPacks.Add(new CompanionChoice(@"C:\Community\mission\Sound\SoundMappings.Kekkeru.xml", "Kekkeru", "83 sounds"));
            typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Setup");
            typeof(CompanionViewModel).GetProperty("SetupStep")!.SetValue(f.Vm, 5);
            // The combo box of the setup page, bound the same way (a window is not allowed in this suite).
            var combo = new ComboBox { DataContext = f.Vm, DisplayMemberPath = "Name" };
            combo.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, new System.Windows.Data.Binding("SetupSoundPick"));
            combo.SetBinding(System.Windows.Controls.ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding("SetupSoundChoices"));
            Pump();
            var choices = f.Vm.SetupSoundChoices;
            Check(ReferenceEquals(choices, f.Vm.SetupSoundChoices), "The sound choices are rebuilt on every read");
            Check(choices.Count(choice => choice.Name == "Basepack") == 1 && !choices.Any(choice => choice.Name == "Andrew"), "Basepack must replace Andrew, never sit next to it");
            foreach (var choice in choices.ToArray())
            {
                combo.SelectedItem = choice; Pump();
                Check(ReferenceEquals(f.Vm.SetupSoundPick, choice), "The pick did not stick: " + choice.Name);
            }
        }
    }

    // Review aid: RE_UI_REVIEW=<folder> writes one PNG per page of the real shell (never shown, no runtime).
    private static void UiReviewShots()
    {
        if (Environment.GetEnvironmentVariable("RE_UI_REVIEW") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        var window = new RandomEverywhereInstaller.App.CompanionWindow(f.Vm);
        try
        {
            var root = (FrameworkElement)window.Content;
            var options = (CompanionOptionsView)window.FindName("InlineOptions");
            var section = typeof(CompanionViewModel).GetProperty("Section")!;
            void Shot(string name, string page, string? tab = null)
            {
                section.SetValue(f.Vm, page is "Home" or "Mission" or "Audio" ? page : "Options");
                if (page is not ("Home" or "Mission" or "Audio")) options.SelectPage(page);
                if (tab is not null) ((TabControl)options.FindName("SyntheticTabs")).SelectedItem = options.FindName(tab);
                root.Measure(new Size(1180, 760)); root.Arrange(new Rect(0, 0, 1180, 760)); root.UpdateLayout(); Pump();
                var bitmap = new RenderTargetBitmap(1180, 760, 96, 96, PixelFormats.Pbgra32); bitmap.Render(root);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(file);
            }
            Shot("01-home", "Home"); Shot("02-mission", "Mission"); Shot("03-sound", "Audio");
            Shot("04-settings", "General"); Shot("05-updates", "MissionUpdate"); Shot("06-tools", "Tools"); Shot("07-world", "WorldData");
            Shot("08-speech", "Speech"); Shot("09-voices", "Voices", "TextPackTab"); Shot("10-output", "Voices", "OutputTab");
            Shot("11-piper", "Voices", "PiperTab"); Shot("12-profiles", "Voices", "ProfileTab");
            // Recorded voices: the pack list with the mapping state, and the guided setup's sound and voice-command steps.
            var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
            settings.AudioMode = RandomEverywhereInstaller.Core.Companion.CompanionAudioMode.Recorded;
            typeof(CompanionViewModel).GetMethod("OnPropertiesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, [new[] { nameof(f.Vm.IsRecordedMode), nameof(f.Vm.IsSyntheticMode), nameof(f.Vm.HasRecordedPacks) }]);
            f.Vm.RecordedPacks.Add(new CompanionChoice(@"C:\Community\mission\Sound\SoundMappings.xml", "Andrew", "274 sounds"));
            f.Vm.RecordedPacks.Add(new CompanionChoice(@"C:\Community\mission\Sound\SoundMappings.Kekkeru.xml", "Kekkeru", "83 sounds"));
            Shot("13-recorded", "Voices");
            var setup = typeof(CompanionViewModel).GetProperty("SetupStep")!;
            section.SetValue(f.Vm, "Setup");
            for (var step = 1; step <= 7; step++)
            {
                setup.SetValue(f.Vm, step); root.Measure(new Size(1180, 760)); root.Arrange(new Rect(0, 0, 1180, 760)); root.UpdateLayout(); Pump();
                var wizard = new RenderTargetBitmap(1180, 760, 96, 96, PixelFormats.Pbgra32); wizard.Render(root);
                var wizardEncoder = new PngBitmapEncoder(); wizardEncoder.Frames.Add(BitmapFrame.Create(wizard));
                using var wizardFile = File.Create(Path.Combine(folder, "14-setup-" + step + ".png")); wizardEncoder.Save(wizardFile);
            }
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }
    private static void ShellStatusBindings()
    {
        using var f = new Fixture();
        var window = new CompanionWindow(f.Vm);
        try
        {
            var bar = (Border)window.FindName("ShellStatusBar");
            RenderShell((FrameworkElement)window.Content, new Size(1000, 700));
            var progress = Descendants(bar).OfType<ProgressBar>().Single();
            var progressBinding = System.Windows.Data.BindingOperations.GetBinding(progress, ProgressBar.ValueProperty);
            Check(progressBinding?.Path.Path == nameof(CompanionViewModel.Progress) &&
                progressBinding.Mode == System.Windows.Data.BindingMode.OneWay,
                "Compiled progress control must read the readonly Progress property with a OneWay binding");
            typeof(CompanionViewModel).GetProperty(nameof(CompanionViewModel.Progress))!.SetValue(f.Vm, 42d);
            Pump(); Check(progress.Value == 42d, "Compiled progress binding did not refresh from its source");
            var runs = Descendants(bar).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<System.Windows.Documents.Run>()).ToArray();
            Check(runs.Any(run => run.Text == f.Vm.Status), "Startup status is not rendered");
            typeof(CompanionViewModel).GetProperty(nameof(f.Vm.Status))!.SetValue(f.Vm, "Fixture status update");
            Pump();
            Check(runs.Any(run => run.Text == "Fixture status update"), "One-way status updates stopped refreshing");
            f.Localization.SetCulture("it-IT"); Pump();
            Check(runs.Any(run => run.Text == f.Vm.L["C.Status.Application"]), "Status prefix stopped relocalizing");
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    private static void CompactAudioForms()
    {
        using var f = new Fixture();
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        var view = f.Options();
        view.SelectPage("Voices");
        Check(!f.Vm.PreviewActorCommand.CanExecute(new ActorVoiceViewModel(99, "Foreign")), "Preview accepted an unknown actor");
        Check(!f.Vm.PreviewRadioCommand.CanExecute("<arbitrary>"), "Preview accepted an unknown effect");
        ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName("RadioTab");
        view.Measure(new Size(1000, 900)); view.Arrange(new Rect(0, 0, 1000, 900)); view.UpdateLayout(); Pump();
        var radioButtons = Descendants((DependencyObject)((TabItem)view.FindName("RadioTab")).Content).OfType<Button>()
            .Where(button => ReferenceEquals(button.Command, f.Vm.PreviewRadioCommand)).ToArray();
        Check(radioButtons.Length == 5, "Radio previews must expose the five delivery modes");
        Check(radioButtons.Select(button => button.CommandParameter as string).SequenceEqual(RadioPreviewOrder),
            "Radio previews must run in the order: clean voice, intercom, crew radio, external radio, intercom with wind");
        Check(radioButtons.Select(button => button.CommandParameter as string).OrderBy(value => value)
            .SequenceEqual(RadioPreviewTags.OrderBy(value => value)), "Radio preview delivery tags changed");
        f.Vm.HeadsetDevice = new CompanionChoice("changed-preview-output", "Changed");
        Check(!f.Vm.PreviewRadioCommand.CanExecute("<radio>"), "Preview used unsaved output settings");
        f.Vm.HeadsetDevice = null;
        f.Vm.Voices.Add(new CompanionChoice("fixture:installed", "Installed voice"));
        f.Vm.Voices.Add(new CompanionChoice("fixture:second", "Second voice"));
        var actorPreview = new ActorVoiceViewModel(1, "Pilot");
        f.Vm.Actors.Add(actorPreview);
        typeof(CompanionViewModel).GetMethod("CaptureAudioDraft", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        Check(f.Vm.PreviewActorCommand.CanExecute(actorPreview) && f.Vm.PreviewRadioCommand.CanExecute("<radio>"), "Saved synthetic settings cannot be previewed");
        Check(f.Vm.CustomPreviewCommand.CanExecute(null), "Custom preview cannot be triggered with saved synthetic settings");
        var settings = (RandomEverywhereInstaller.Core.Companion.CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        var previousMode = settings.AudioMode;
        settings.AudioMode = RandomEverywhereInstaller.Core.Companion.CompanionAudioMode.Recorded;
        Check(!f.Vm.PreviewActorCommand.CanExecute(actorPreview) && !f.Vm.PreviewRadioCommand.CanExecute("<radio>") && !f.Vm.CustomPreviewCommand.CanExecute(null), "Synthetic preview leaked into recordings");
        settings.AudioMode = previousMode;
        var tabs = (TabControl)view.FindName("SyntheticTabs");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        foreach (var width in new[] { 1000d, 2000d })
        foreach (var tab in new[] { "OutputTab", "RadioTab", "ProfileTab" })
        {
            f.Localization.SetCulture(culture);
            tabs.SelectedItem = view.FindName(tab);
            view.Measure(new Size(width, 900));
            view.Arrange(new Rect(0, 0, width, 900));
            view.UpdateLayout(); Pump();
            Check(!Descendants(view).OfType<TextBlock>().Any(text => text.Text.Contains("System.Windows.", StringComparison.Ordinal)), "A template renders a control type instead of its label");
            var form = (Grid)view.FindName("OptionsLayout");
            var save = (FrameworkElement)view.FindName("AudioFooter");
            Check(form.ActualWidth >= width - 1 && form.ActualHeight >= 899, culture + " " + tab + " " + width + ": the options must fill the window " + form.ActualWidth + "x" + form.ActualHeight);
            Check(save.ActualHeight <= 60 && save.TranslatePoint(new Point(), view).Y + save.ActualHeight <= 900.5, culture + ": the bottom bar of the options must stay on one compact line inside the window");
            if (tab == "OutputTab")
            {
                var left = Descendants((DependencyObject)view.FindName("HeadsetOutputGroup")).OfType<ComboBox>().Single();
                var right = Descendants((DependencyObject)view.FindName("ExternalOutputGroup")).OfType<ComboBox>().Single();
                Check(Math.Abs(left.TranslatePoint(new Point(), view).Y - right.TranslatePoint(new Point(), view).Y) < 1, "Output selectors have inconsistent baselines");
                // An odd available pixel count splits equal star columns by one pixel.
                Check(Math.Abs(left.ActualWidth - right.ActualWidth) <= 1, $"Output selectors have inconsistent widths: {left.ActualWidth} / {right.ActualWidth}");
                Check(!Descendants((DependencyObject)view.FindName("OutputTab")).OfType<TextBox>().Any(), "Call sign is still in output-device settings");
            }
            if (width == 1000 && culture is "en-US" or "de-DE" &&
                Environment.GetEnvironmentVariable("RE_AUDIO_UI_REVIEW") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                var bitmap = new RenderTargetBitmap(1000, (int)Math.Ceiling(form.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, culture + "-" + tab + ".png"));
                encoder.Save(file);
            }
        }
        tabs.SelectedItem = view.FindName("TextPackTab");
        Check(((RowDefinition)view.FindName("OptionsContentRow")).Height.IsStar, "Voice list lost its resizable space");
    }

    private static void AudioSessionStates()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        ApplyPackSnapshot(vm, [Pack("EN", 16)], "", "EN");
        Check(vm.AudioSessionStatus == vm.L["C.AudioState.Stopped"], "Idle UI incorrectly claims audio is active");
        void Snapshot(bool running, bool connected) =>
            typeof(CompanionViewModel).GetMethod("ApplySnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [JsonSerializer.SerializeToElement(new { Running = running, SimConnected = connected, SimStatus = "Fixture", Logs = Array.Empty<string>() }), false]);
        var notifications = new HashSet<string>();
        vm.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? "");
        Snapshot(true, false);
        Check(vm.AudioSessionStatus == vm.L["C.AudioState.Waiting"], "Worker running was confused with simulator connected");
        Snapshot(true, true);
        Check(vm.AudioSessionStatus == vm.L["C.AudioState.Enabled"], "Connected session was not reported");
        Check(notifications.Contains(nameof(vm.AudioSessionStatus)), "Status binding was not notified");
        notifications.Clear();
        f.Localization.SetCulture("it-IT");
        Check(notifications.Contains(nameof(vm.AudioSessionStatus)) && vm.AudioSessionStatus == vm.L["C.AudioState.Enabled"], "Running session status did not relocalize");
        vm.SyntheticVolume = 0;
        typeof(CompanionViewModel).GetMethod("CaptureAudioDraft", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null);
        Check(vm.AudioSessionStatus == vm.L["C.AudioState.Muted"], "Zero volume is reported as audible");
        Snapshot(false, false);
        Check(vm.AudioSessionStatus == vm.L["C.AudioState.Stopped"], "Disconnect retained an active session label");
        vm.SyntheticVolume = 80;
        Check(vm.HasPendingAudioEdits && vm.AudioSessionStatus == vm.L["C.AudioState.Pending"], "Unsaved setup is reported as enabled");
    }

    // Issue 109: the actor lists offer only the voices of the voice language, so a voice of another language never lands in this language's slot.
    private static void ActorVoiceListFollowsLanguage()
    {
        using var f = new Fixture();
        var vm = f.Vm;
        ApplyPackSnapshot(vm, [Pack("DE", 16)], "DE", "EN", null, [new { Id = "e1", Display = "English one", Family = "en" }, new { Id = "d1", Display = "German one", Family = "de" }]);
        string[] Ids() => vm.ActorVoiceChoices.Cast<CompanionChoice>().Select(c => c.Id).ToArray();
        Check(Ids().SequenceEqual(["", "e1"]), "The English slot offers a voice of another language: " + string.Join(",", Ids()));
        vm.VoiceLanguage = "DE";
        Check(Ids().SequenceEqual(["", "d1"]), "The German slot does not offer only German voices: " + string.Join(",", Ids()));
    }

    private static void AudioConnectionBarLayout()
    {
        using var f = new Fixture();
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        // The strip's Save belongs to the main pages; the settings pages carry their own, so there is never a second one.
        typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Mission");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RandomEverywhereInstaller.slnx"))) directory = directory.Parent;
        Check(directory is not null, "UI source root missing");
        var source = XDocument.Load(Path.Combine(directory!.FullName, "src/RandomEverywhereInstaller.App/CompanionWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        // Render the actual production fragment without constructing its Window/startup events.
        var element = source.Descendants().Single(node => (string?)node.Attribute(x + "Name") == "SimulatorConnectionBar");
        var bar = (Border)XamlReader.Parse(element.ToString());
        bar.DataContext = f.Vm;
        f.Vm.HeadsetDevice = new RandomEverywhereInstaller.App.ViewModels.CompanionChoice("fixture-output", "Fixture output");
        Check(f.Vm.HasPendingAudioEdits && !f.Vm.TestCommand.CanExecute(null), "Output change did not require explicit save");
        Check(f.Vm.ShowShellSave, "Pending edits on a main page have no Save in the strip");
        typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Options");
        Check(f.Vm.ShowShellSave, "The settings pages have no Save in the strip");
        typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Mission");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            bar.Measure(new Size(1000, 120)); bar.Arrange(new Rect(0, 0, 1000, 120)); bar.UpdateLayout(); Pump();
            var audio = Descendants(bar).OfType<TextBlock>().Single(t => BoundPath(t, TextBlock.TextProperty) == "AudioSessionStatus");
            var sim = Descendants(bar).OfType<TextBlock>().Single(t => BoundPath(t, TextBlock.TextProperty) == "SimulatorConnectionStatus");
            var connect = (Button)bar.FindName("ConnectSimulatorButton");
            var save = (Button)bar.FindName("SavePendingAudioButton");
            Check(save.Visibility == Visibility.Visible && ReferenceEquals(save.Command, f.Vm.SaveAudioCommand) && save.Command.CanExecute(null), "Pending output has no usable save action in Settings");
            Check(save.TranslatePoint(new Point(), bar).X + save.ActualWidth <= connect.TranslatePoint(new Point(), bar).X && Math.Abs(save.TranslatePoint(new Point(), bar).Y + save.ActualHeight / 2 - connect.TranslatePoint(new Point(), bar).Y - connect.ActualHeight / 2) < 2, $"Save is not beside Connect: save {save.TranslatePoint(new Point(), bar)} w{save.ActualWidth} connect {connect.TranslatePoint(new Point(), bar)} w{connect.ActualWidth} {culture}");
            Check(sim.TranslatePoint(new Point(), bar).X + sim.ActualWidth <= audio.TranslatePoint(new Point(), bar).X, "Connection overlaps audio status");
            Check(audio.TranslatePoint(new Point(), bar).X + audio.ActualWidth <= save.TranslatePoint(new Point(), bar).X, "Audio status overlaps Save");
            Check(connect.TranslatePoint(new Point(), bar).X + connect.ActualWidth <= bar.ActualWidth, "Connect is outside the visible bar");
            if (culture == "it-IT" && Environment.GetEnvironmentVariable("RE_AUDIO_UI_REVIEW") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                var bitmap = new RenderTargetBitmap(1000, 120, 96, 96, PixelFormats.Pbgra32); bitmap.Render(bar);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, "it-IT-Connection.png")); encoder.Save(file);
            }
        }
    }
}
