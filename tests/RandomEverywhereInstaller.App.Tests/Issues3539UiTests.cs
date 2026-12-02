using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void MissionSoundErrorsRemainVisible()
    {
        using var f = new Fixture(savedCommunity: true);
        var sound = Directory.CreateDirectory(Path.Combine(f.WorkFolder, MissionSoundCheck.PackFolder, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound")).FullName;
        var mapping = Path.Combine(sound, "SoundMappings.xml");
        File.WriteAllText(mapping, "<SoundList><Sound LocalVar='NOTICE' FileName='AND.NEW.DISPATCH.wav'/></SoundList>");
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture);
            using (var held = new FileStream(mapping, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                f.Vm.RefreshMapAndSoundStatus();
                Check(f.Vm.HasMissionSoundNotice && f.Vm.MissionSoundNotice == f.Vm.L["C.Sounds.CheckFailed"], "Unreadable mapping was hidden in " + culture);
                var notice = f.Vm.MissionSoundNotice; var detail = f.Vm.MissionSoundDetails;
                f.Vm.RefreshMapAndSoundStatus();
                Check(f.Vm.MissionSoundNotice == notice && f.Vm.MissionSoundDetails == detail, "Repeated checks accumulated duplicate notices");
            }
            var map = Directory.CreateDirectory(Path.Combine(f.WorkFolder, "hpg-airbus-h145", "html_ui", "HPG")).FullName;
            File.WriteAllText(Path.Combine(map, "DMAP.json"), "{");
            f.Vm.RefreshMapAndSoundStatus();
            Check(f.Vm.HasMapFixOffer && f.Vm.MapFixStatus.Contains(f.Vm.L["C.Maps.CheckFailed"], StringComparison.Ordinal), "Malformed map error is hidden");
            Check(f.Vm.HasMissionSoundNotice && f.Vm.MissionSoundDetails.Contains("AND.NEW.DISPATCH.wav", StringComparison.Ordinal), "Map failure hid missing sounds");
            File.WriteAllText(Path.Combine(sound, "AND.NEW.DISPATCH.wav"), "sound fixture");
            f.Vm.RefreshMapAndSoundStatus();
            Check(!f.Vm.HasMissionSoundNotice && f.Vm.HasMapFixOffer, "Sound recovery did not clear only the sound warning");
            File.Delete(Path.Combine(sound, "AND.NEW.DISPATCH.wav"));
        }
    }

    private static void MapRecoveryLifecycleAndCleanup()
    {
        using var f = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs { Result = true });
        f.Vm.SoundAutoCheck = false;
        var package = Directory.CreateDirectory(Path.Combine(f.WorkFolder, "hpg-airbus-h145")).FullName;
        var ui = Directory.CreateDirectory(Path.Combine(package, "html_ui", "HPG")).FullName;
        var target = Path.Combine(ui, "DMAP.json");
        var before = "{\"url\":\"" + MapTilePatchService.OldStreetUrl + "\",\"attributions\":\"old\"}";
        File.WriteAllText(target, before);
        File.WriteAllText(Path.Combine(package, "layout.json"), "{\"content\":[]}");
        File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
        var backup = Path.Combine(f.Vm.DataStoragePath, "Backups", "Maps");
        var running = false;
        Action<string> checkpoint = point => { if (point.StartsWith("written:", StringComparison.Ordinal)) running = true; };
        try
        {
            typeof(MapTilePatchService).GetMethod("ApplyCore", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [f.WorkFolder, backup, (Func<bool>)(() => running), checkpoint, CancellationToken.None]);
        }
        catch (TargetInvocationException error) when (error.InnerException is IOException) { }
        Check(MapTilePatchService.HasPendingRecovery(backup), "Map fixture did not retain recovery");
        var evidence = Directory.EnumerateFiles(Path.Combine(backup, "Recovery"), "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
        _ = CompanionViewModel.ClearBackups(Path.Combine(f.Vm.DataStoragePath, "Backups"), null);
        Check(evidence.All(file => File.ReadAllBytes(file.Key).SequenceEqual(file.Value)), "Ordinary backup cleanup removed map recovery");
        var candidate = Path.Combine(Path.GetDirectoryName(f.SettingsPath)!, "map-data-move");
        var blocked = false;
        try { AwaitDataMove(f.Vm.ChangeDataStorageAsync(candidate)); } catch (IOException) { blocked = true; }
        Check(blocked && !Directory.Exists(candidate), "Data migration hid pending map recovery");
        typeof(CompanionViewModel).GetField("_soundSimulator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, (Func<bool>)(() => running));
        var exits = 0; f.Vm.ExitRequested += () => exits++;
        typeof(CompanionViewModel).GetMethod("RequestSoundAwareExit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
        AwaitDataMove(f.Vm.CheckSoundIntegrationAsync());
        Check(exits == 0, "Automatic exit abandoned map recovery while MSFS is running");
        running = false; AwaitDataMove(f.Vm.CheckSoundIntegrationAsync());
        Check(exits == 1 && File.ReadAllText(target) == before && !MapTilePatchService.HasPendingRecovery(backup), "Deferred map recovery did not restore before exit");
    }

    private static void CrewTypographyAndAudioTabGuidance()
    {
        using var f = new Fixture();
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        var window = new CompanionWindow(f.Vm);
        try
        {
            var output = (FrameworkElement)window.FindName("AudioOutputPanel");
            var sound = (Grid)window.FindName("AudioPage");
            sound.Visibility = Visibility.Visible;
            var view = f.Options(); view.SelectPage("Voices");
            foreach (var culture in f.Localization.SupportedCultures)
            {
                f.Localization.SetCulture(culture);
                sound.Measure(new Size(1200, 600)); sound.Arrange(new Rect(0, 0, 1200, 600)); sound.UpdateLayout(); Pump();
                var buttons = Descendants(sound).OfType<Button>().Where(button => ReferenceEquals(button.Command, f.Vm.SelectCrewProfileCommand)).ToArray();
                var languages = Descendants(sound).OfType<ComboBox>().Single(combo => combo.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path == "VoiceLanguages");
                Check(buttons.Length == 5 && buttons.All(button => button.FontSize == languages.FontSize), "Crew button typography differs from adjacent choices in " + culture);
                var caption = Descendants(sound).OfType<TextBlock>().Single(text => text.Text == f.Vm.L["C.Crew.Caption"]);
                var voiceCaption = Descendants(sound).OfType<TextBlock>().Single(text => text.Text == f.Vm.L["C.Voice.Language"]);
                Check(caption.FontSize == voiceCaption.FontSize, "Crew caption size differs from adjacent captions");
                var manage = Descendants(sound).OfType<Button>().Single(button => ReferenceEquals(button.Command, f.Vm.OpenAudioOptionsCommand));
                var runs = ((TextBlock)manage.Content).Inlines.OfType<Run>().Where(run => run.Text.Trim().Length > 0).ToArray();
                Check(runs.Length == 2 && runs[0].FontSize == runs[1].FontSize, "Manage voices and Crew N use different sizes");
                foreach (var (tab, key) in new[] { ("TextPackTab", "C.Tab.VoicesInfo"), ("RadioTab", "C.Tab.RadioInfo"), ("PiperTab", "C.Tab.PiperInfo"), ("ProfileTab", "C.Tab.ProfilesInfo"), ("OutputTab", "C.Tab.OutputInfo") })
                {
                    ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName(tab);
                    view.Measure(new Size(1000, 800)); view.Arrange(new Rect(0, 0, 1000, 800)); view.UpdateLayout(); Pump();
                    Check(Descendants((DependencyObject)((TabItem)view.FindName(tab)).Content).OfType<TextBlock>().Any(text => text.Text == f.Vm.L[key] && text.Text.Length > 15),
                        "Audio tab has no explanation: " + tab + " / " + culture);
                }
                ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName("TextPackTab");
                view.UpdateLayout(); Pump();
                Check(Descendants((DependencyObject)((TabItem)view.FindName("TextPackTab")).Content).OfType<TextBlock>()
                    .Any(text => text.Text == f.Vm.L["C.Variants.Info"] && text.Text.Length > 15), "Response variants explanation is missing");
            }
            RadioControlContract(f, view);
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    private static void RadioControlContract(Fixture f, CompanionOptionsView view)
    {
        ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName("RadioTab");
        view.Measure(new Size(1000, 900)); view.Arrange(new Rect(0, 0, 1000, 900)); view.UpdateLayout(); Pump();
        var panel = (DependencyObject)((TabItem)view.FindName("RadioTab")).Content;
        var expected = new Dictionary<string, object>
        {
            ["RadioQuality"] = "Clean", ["RadioBeep"] = "Chirp", ["BeepLevel"] = 31,
            ["CrewRadioNoise"] = 23, ["RadioTail"] = false,
            ["ExtRadioQuality"] = "Rough", ["ExtRadioBeep"] = "Beep", ["ExtBeepLevel"] = 74,
            ["ExtRadioNoise"] = 81, ["ExtRadioTail"] = true, ["RadioNoise"] = 7
        };
        foreach (var (property, value) in expected)
        {
            var controls = Descendants(panel).OfType<Control>().Select(control => (Control: control,
                Property: control is ComboBox ? System.Windows.Controls.Primitives.Selector.SelectedItemProperty :
                    control is Slider ? System.Windows.Controls.Primitives.RangeBase.ValueProperty :
                    control is CheckBox ? System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty : null))
                .Where(item => item.Property is not null && item.Control.GetBindingExpression(item.Property)?.ParentBinding.Path.Path == property).ToArray();
            Check(controls.Length == 1, "Missing/duplicate independent radio editor: " + property);
            // A collapsed advanced section must not hide these basic transmission controls.
            for (DependencyObject? parent = controls[0].Control; parent is not null && parent != panel; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
                if (parent is FrameworkElement element) Check(element.Visibility == Visibility.Visible, "Radio editor is hidden: " + property);
            typeof(CompanionViewModel).GetProperty(property)!.SetValue(f.Vm, value); Pump();
            Check(controls[0].Control.GetValue(controls[0].Property!).ToString() == value.ToString(), "Radio binding routes to the wrong setting: " + property);
        }
        var payload = typeof(CompanionViewModel).GetMethod("Configuration", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(f.Vm, ["synthetic"]);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(payload);
        foreach (var (property, value) in expected)
            Check(json.GetProperty(property).ToString() == value.ToString(), "Worker payload lost independent radio setting: " + property);
    }
}
