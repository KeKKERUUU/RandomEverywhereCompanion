using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Companion;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static readonly string[] BugModeProperties = ["IsRecordedMode", "IsSyntheticMode"];
    private static readonly string[] BugRadioTitles = ["C.Radio.Crew", "C.Radio.External", "C.Radio.Intercom"];
    private static void ContextualOptionsBack()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true, dialogs: dialogs);
        var view = f.Options(); f.Vm.OptionsRequested += view.SelectPage;
        void Back() => typeof(CompanionOptionsView).GetMethod("CloseOptions", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, [null, new RoutedEventArgs()]);
        string Page() => (string)typeof(CompanionOptionsView).GetField("_page", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        foreach (var origin in new[] { "Mission", "Audio", "Home" })
        {
            typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, origin);
            RunCommand(f.Vm.OpenWorldDataCommand);
            Back();
            Check(f.Vm.Section == origin, "World Back lost main origin " + origin + "; page=" + Page());
            typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, origin);
            RunCommand(f.Vm.OpenMaintenanceCommand); RunCommand(f.Vm.OpenWorldDataCommand);
            Back(); Check(f.Vm.Section == "Options" && Page() == "Tools", "World Back lost Maintenance origin");
            Back(); Check(f.Vm.Section == origin, "Maintenance Back lost " + origin);
            RunCommand(f.Vm.OpenOptionsCommand);
            typeof(CompanionOptionsView).GetMethod("ShowDiagnostics", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, [null, new RoutedEventArgs()]);
            RunCommand(f.Vm.OpenWorldDataCommand);
            Back(); Check(Page() == "Diagnostics", "Nested World Back lost Diagnostics origin");
            Back(); Check(Page() == "General", "Diagnostics Back lost Settings origin");
            Back(); Check(f.Vm.Section == origin, "Nested options lost main origin");
        }
        typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Audio");
        RunCommand(f.Vm.OpenOptionsCommand);
        f.Vm.HeadsetDevice = new CompanionChoice("unsaved-device", "Unsaved");
        Back();
        Check(f.Vm.IsOptionsPage && Page() == "General" && f.Vm.HasPendingAudioEdits && dialogs.Confirmations > 0,
            "Back discarded pending audio edits after a rejected confirmation");
        f.Vm.HeadsetDevice = null;
        typeof(CompanionViewModel).GetProperty("IsBusy")!.SetValue(f.Vm, true);
        Back(); Check(f.Vm.IsOptionsPage, "Back navigated during an active operation");
        typeof(CompanionViewModel).GetProperty("IsBusy")!.SetValue(f.Vm, false);
        Back(); Check(f.Vm.Section == "Audio", "Back lost caller after busy/edit guard released");
    }

    private static void SoundLevelRowAlignment()
    {
        using var f = new Fixture();
        var window = new CompanionWindow(f.Vm);
        try
        {
            var output = (FrameworkElement)window.FindName("AudioOutputPanel");
            var settings = (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
            foreach (var mode in new[] { CompanionAudioMode.Recorded, CompanionAudioMode.Synthetic })
            foreach (var culture in f.Localization.SupportedCultures)
            foreach (var width in new[] { 360d, 520d })
            {
                settings.AudioMode = mode;
                typeof(CompanionViewModel).GetMethod("OnPropertiesChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(f.Vm, [BugModeProperties]);
                f.Localization.SetCulture(culture);
                output.Measure(new Size(width, 600)); output.Arrange(new Rect(0, 0, width, output.DesiredSize.Height)); output.UpdateLayout(); Pump();
                bool Rendered(DependencyObject node)
                {
                    for (var parent = node; parent is not null && parent != output; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
                        if (parent is UIElement { Visibility: not Visibility.Visible }) return false;
                    return true;
                }
                var sliders = VisualDescendants(output).OfType<Slider>().Where(s => Rendered(s) && s.ActualHeight > 0).ToArray();
                Check(sliders.Length == 2, "Sound page must expose only master and alerts sliders in " + mode);
                Check(Math.Abs(sliders[0].TranslatePoint(new Point(), output).X - sliders[1].TranslatePoint(new Point(), output).X) < 1 &&
                    Math.Abs(sliders[0].ActualWidth - sliders[1].ActualWidth) < 1, "Sound slider edges differ: " + mode + "/" + culture);
                var parents = sliders.Select(s => System.Windows.Media.VisualTreeHelper.GetParent(s)).ToArray();
                Check(parents.All(p => p is Grid), "Sound sliders do not share the same row structure");
                sliders[0].SetCurrentValue(RangeBase.ValueProperty, 37d);
                sliders[1].SetCurrentValue(RangeBase.ValueProperty, 17d); Pump();
                Check((mode == CompanionAudioMode.Recorded ? f.Vm.RecordedVolume : f.Vm.SyntheticVolume) == 37 && f.Vm.DispatchAlertLevel == 17,
                    "Shared rows lost independent two-way master/dispatch bindings in " + mode);
            }
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    private static void RecordedPackViewport()
    {
        using var f = new Fixture();
        var settings = (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;
        settings.AudioMode = CompanionAudioMode.Recorded;
        for (var n = 0; n < 30; n++) f.Vm.RecordedPacks.Add(new CompanionChoice("fixture-" + n, "Recorded pack " + n + " — a longer localized name", "Fixture"));
        var view = f.Options(); view.SelectPage("Audio");
        var packs = Descendants(view).OfType<ListBox>().Single(b => b.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path == "RecordedPacks");
        var sounds = Descendants(view).OfType<ListBox>().Single(b => b.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path == "FilteredRecordedSounds");
        foreach (var culture in f.Localization.SupportedCultures)
        foreach (var size in new[] { new Size(1000, 520), new Size(1500, 800) })
        {
            f.Localization.SetCulture(culture); view.Measure(size); view.Arrange(new Rect(new Point(), size)); view.UpdateLayout(); Pump();
            Check(packs.ActualWidth >= 300 && packs.ActualHeight >= 120, "Recorded packs viewport is too small: " + packs.RenderSize);
            var scroll = VisualDescendants(packs).OfType<ScrollViewer>().First();
            scroll.ScrollToEnd(); Pump();
            for (var n = 13; n <= 16; n++)
            {
                packs.ScrollIntoView(packs.Items[n]); packs.UpdateLayout(); Pump();
                var item = (ListBoxItem)packs.ItemContainerGenerator.ContainerFromIndex(n)!;
                var presenter = VisualDescendants(scroll).OfType<ScrollContentPresenter>().First();
                var point = item.TranslatePoint(new Point(), presenter);
                Check(point.Y >= -1 && point.Y + item.ActualHeight <= presenter.ActualHeight + 1, "Middle pack is outside the clickable viewport: " + n);
                // Exercise WPF's actual item-selection provider without faking physical input
                // or opening a focusable window in the isolated harness.
                var peer = new System.Windows.Automation.Peers.ListBoxItemAutomationPeer(packs.Items[n], new System.Windows.Automation.Peers.ListBoxAutomationPeer(packs));
                ((System.Windows.Automation.Provider.ISelectionItemProvider)peer).Select();
                Pump();
                Check(packs.SelectedIndex == n && ReferenceEquals(f.Vm.RecordedPack, packs.Items[n]), "Middle pack selection did not reach its binding after scrolling: " + n);
            }
            var right = (Grid)System.Windows.Media.VisualTreeHelper.GetParent(sounds);
            Check(Math.Abs(sounds.ActualHeight - right.RowDefinitions[1].ActualHeight) < 1 && sounds.ActualWidth > size.Width * .45,
                "WAV list does not fill its available star row/right column: " + sounds.RenderSize);
            Check(sounds.TranslatePoint(new Point(0, sounds.ActualHeight), view).Y <= size.Height, "WAV list overflows the options viewport");
        }
        Check(packs.SelectionMode == SelectionMode.Single && ScrollViewer.GetCanContentScroll(packs) &&
            VirtualizingPanel.GetScrollUnit(packs) == ScrollUnit.Pixel, "Recorded packs lost standard single-selection/pixel scrolling");
        Check(packs.GetBindingExpression(UIElement.IsEnabledProperty)?.ParentBinding.Path.Path == "CanEditAudio",
            "Moving the pack list lost the edit/playback guard");
    }

    private static void OptionsSectionHierarchy()
    {
        using var f = new Fixture(); var view = f.Options();
        view.SelectPage("Voices"); ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName("RadioTab");
        view.Measure(new Size(1000, 700)); view.Arrange(new Rect(0, 0, 1000, 700)); view.UpdateLayout(); Pump();
        var titles = Descendants(view).OfType<TextBlock>().Where(t => BugRadioTitles.Any(key => t.Text == f.Vm.L[key])).ToArray();
        Check(titles.Length == 3 && titles.All(t => t.FontSize > 16 && t.FontWeight >= FontWeights.SemiBold), "Radio headings are smaller/lighter than their body text");
        Check(titles.All(t => ReferenceEquals(t.Style, view.FindResource("SectionTitle"))), "Options section headings do not share one style");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RandomEverywhereInstaller.slnx"))) directory = directory.Parent;
        Check(directory is not null, "UI source root is unavailable");
        var source = System.Xml.Linq.XDocument.Load(Path.Combine(directory!.FullName, "src/RandomEverywhereInstaller.App/CompanionOptionsView.xaml"));
        Check(!source.Descendants().Any(node => (string?)node.Attribute("Style") == "{StaticResource Caption}"), "An options section still uses the smaller field-caption style");
        var sections = source.Descendants().Where(node => (string?)node.Attribute("Style") == "{StaticResource SectionTitle}").ToArray();
        Check(sections.Length >= 12 && sections.All(node => node.Attribute("FontSize") is null && node.Attribute("FontWeight") is null), "Section styles drifted or are locally overridden: " + sections.Length);
        // The intercom hiss slider sat in a left-aligned DockPanel that shrinks to its content: the slider was a few pixels wide and looked stuck at 11%.
        var shrunk = source.Descendants().Where(node => node.Name.LocalName == "Slider" && node.Parent is { } row && row.Name.LocalName == "DockPanel" && (string?)row.Attribute("HorizontalAlignment") == "Left" && node.Attribute("Width") is null && node.Attribute("MinWidth") is null).ToArray();
        Check(shrunk.Length == 0, "A slider in a left-aligned DockPanel has no width of its own and collapses: " + shrunk.Length);
        foreach (var page in new[] { "General", "Tools", "MissionUpdate", "Speech", "Voices" })
        {
            view.SelectPage(page);
            foreach (var culture in f.Localization.SupportedCultures)
            {
                f.Localization.SetCulture(culture); view.Measure(new Size(1000, 700)); view.Arrange(new Rect(0, 0, 1000, 700)); view.UpdateLayout(); Pump();
                foreach (var title in Descendants(view).OfType<TextBlock>().Where(t => ReferenceEquals(t.Style, view.FindResource("SectionTitle"))))
                    Check(title.FontSize == 20 && title.FontWeight >= FontWeights.SemiBold, "Section title lost hierarchy in " + page + "/" + culture);
            }
        }
    }
}
