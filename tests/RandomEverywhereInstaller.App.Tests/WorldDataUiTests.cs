using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RandomEverywhereInstaller.App;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void WorldDataEntry()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true, dialogs: dialogs);
        string? selected = null;
        f.Vm.OptionsRequested += page => selected = page;
        RunCommand(f.Vm.OpenWorldDataCommand);
        Check(selected == "WorldData" && f.Vm.WorldFields.Count == 11, "Tools did not reach the waypoint editor.");
        f.Vm.WorldFields.Single(x => x.Key == "name").Value = "Fixture hangar";
        f.Vm.WorldFields.Single(x => x.Key == "position").Value = "46.9, 7.5";
        Check(!f.Vm.SaveWorldCommand.CanExecute(null) && !f.Vm.SaveAndUpdateWorldCommand.CanExecute(null) && f.Vm.WorldMissingText.Length > 0, "An entry without point 1 could be saved.");
        var marshalFlag = f.Vm.WorldFields.Single(x => x.Key == "marshal_present");
        f.Vm.WorldFields.Single(x => x.Key == "wp1").Value = "46.9, 7.51";
        Check(f.Vm.SaveWorldCommand.CanExecute(null), "A complete entry could not be saved: " + f.Vm.WorldMissingText);
        marshalFlag.Checked = true;
        Check(!f.Vm.SaveWorldCommand.CanExecute(null), "A marshaller without its position could be saved.");
        marshalFlag.Checked = false;
        Check(f.Vm.SaveWorldCommand.CanExecute(null), "Removing the marshaller did not release the save.");
        Check(f.Vm.WorldTabs.Select(t => t.Id).Take(4).SequenceEqual(["hangar_wps", "hospitals_wps", "H_hospital", "airport"]), "The tabs are not in the requested order.");
        SaveWorldAndWait(f.Vm, () => f.Vm.WorldEntries.Count == 1);
        Check(f.Vm.WorldEntries.Count == 1, "Saving the form did not create a local entry: " + f.Vm.Detail);
        Check(Directory.GetFiles(f.WorkFolder).Length == 0, "Saving a form modified the mission work folder.");
        RunCommand(f.Vm.WriteWorldCommand);
        Check(dialogs.Confirmations == 1 && Directory.GetFiles(f.WorkFolder).Length == 0, "Rejected table write still changed the work folder.");
        RunCommand(f.Vm.SyncWorldCommand);
        Check(dialogs.Confirmations == 2 && Directory.GetFiles(f.WorkFolder).Length == 0, "Rejected download performed work.");
        f.Vm.WorldSelected = f.Vm.WorldEntries[0]; RunCommand(f.Vm.EditWorldCommand);
        f.Vm.WorldFields.Single(x => x.Key == "name").Value = "Edited fixture";
        f.Localization.SetCulture("de-DE");
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (f.Vm.IsBusy && wait.Elapsed < TimeSpan.FromSeconds(5)) { Pump(); Thread.Sleep(1); }
        Check(f.Vm.WorldFields.Single(x => x.Key == "name").Value == "Edited fixture", "Localization discarded pending world edits.");
        SaveWorldAndWait(f.Vm, () => f.Vm.WorldEntries.Count == 1 && f.Vm.WorldEntries[0].Label.Contains("Edited fixture"));
        Check(f.Vm.WorldEntries.Count == 1 && f.Vm.WorldEntries[0].Label.Contains("Edited fixture"), "Edit duplicated or lost the entry.");
    }

    /// <summary>A saved entry clears the form, so the Save command stays disabled afterwards: completion is the saved state, not CanExecute.</summary>
    private static void SaveWorldAndWait(RandomEverywhereInstaller.App.ViewModels.CompanionViewModel vm, Func<bool> saved)
    {
        Check(vm.SaveWorldCommand.CanExecute(null), "Save initially disabled: " + vm.WorldMissingText);
        vm.SaveWorldCommand.Execute(null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!(saved() && !vm.IsBusy) && clock.Elapsed < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(1); }
    }

    private static IEnumerable<DependencyObject> WorldVisuals(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in WorldVisuals(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void WorldRevisionConfiguration()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        var service = new RandomEverywhereInstaller.Infrastructure.WorldData.WorldDataService(Path.Combine(f.Vm.StoragePath, "WorldData"));
        service.SyncAsync(f.WorkFolder, false, CancellationToken.None).GetAwaiter().GetResult();
        var method = f.Vm.GetType().GetMethod("Configuration", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var mode in new[] { "recorded", "synthetic" })
        {
            using var config = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(method.Invoke(f.Vm, [mode])));
            Check(config.RootElement.GetProperty("WorldDataRevision").GetInt32() == 1, mode + " lost the shared waypoint revision");
            Check(config.RootElement.GetProperty("Mode").GetString() == mode, "World data changed the selected audio mode.");
        }
        File.WriteAllText(Path.Combine(f.Vm.StoragePath, "WorldData", "counter.json"), "corrupt");
        using var fallback = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(method.Invoke(f.Vm, ["recorded"])));
        Check(fallback.RootElement.GetProperty("WorldDataRevision").GetInt32() == 0 && !string.IsNullOrEmpty(f.Vm.WorldReport), "Damaged optional world state blocked audio or hid its warning.");
    }

    private static void MissionPageEntries()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        string? selected = null;
        f.Vm.OptionsRequested += page => selected = page;
        var window = new RandomEverywhereInstaller.App.CompanionWindow(f.Vm);
        try
        {
            var root = (FrameworkElement)window.Content;
            typeof(RandomEverywhereInstaller.App.ViewModels.CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Mission");
            root.Measure(new Size(1180, 760)); root.Arrange(new Rect(0, 0, 1180, 760)); root.UpdateLayout(); Pump();
            // The window is never shown, so IsVisible is false: walk up the tree for collapsed ancestors instead.
            static bool Shown(DependencyObject node) { for (var n = node; n is not null; n = VisualTreeHelper.GetParent(n)) if (n is UIElement { Visibility: not Visibility.Visible }) return false; return true; }
            var buttons = WorldVisuals(root).OfType<Button>().Where(Shown).ToArray();
            Check(buttons.Any(b => ReferenceEquals(b.Command, f.Vm.OpenMissionFolderCommand)), "The Mission page has no button for the mission folder");
            var world = buttons.SingleOrDefault(b => ReferenceEquals(b.Command, f.Vm.OpenWorldDataCommand));
            Check(world is not null, "The Mission page has no entry to hangars, hospitals and waypoints");
            Check(!WorldVisuals(root).OfType<TextBlock>().Any(text => Shown(text) && text.Text == f.Vm.CommunityPath), "The Mission page still shows the Community path");
            // The folder path is a tooltip, never printed on the page (owner rule 2026-10-31).
            Check(WorldVisuals(root).OfType<FrameworkElement>().Any(element => Shown(element) && Equals(element.ToolTip, f.Vm.MissionFolderDisplay)), "The Mission page does not offer the mission folder as a tooltip");
            Check(!WorldVisuals(root).OfType<TextBlock>().Any(text => Shown(text) && text.Text == f.Vm.MissionFolderDisplay), "The Mission page prints the mission folder instead of a tooltip");
            RunCommand(f.Vm.OpenWorldDataCommand);
            Check(selected == "WorldData", "The Mission page entry did not reach the world data editor");
        }
        finally { window.ExitApplication(); Pump(); }
    }

    private static void HospitalDatabaseTabNamesTheHospital()
    {
        // Issue 88 C02: the hospital (DB) tab asks for the hospital name and the pad name, never only a heliport name.
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        RunCommand(f.Vm.OpenWorldDataCommand);
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
        {
            f.Localization.SetCulture(culture); f.Vm.WorldKindId = "H_hospital";
            var name = f.Vm.WorldFields.Single(field => field.Key == "name").Label;
            var pad = f.Vm.WorldFields.Single(field => field.Key == "pad").Label;
            Check(name == f.Localization.GetText("C.World.Field.name.hospitaldb") && name != f.Localization.GetText("C.World.Field.name"), culture + ": the hospital name field has the generic label: " + name);
            Check(name != pad, culture + ": hospital and pad fields share one label: " + name);
            f.Vm.WorldKindId = "airport";
            Check(f.Vm.WorldFields.Single(field => field.Key == "name").Label == f.Localization.GetText("C.World.Field.name"), culture + ": the airport tab lost its generic name label");
        }
    }

    private static void WorldDataLayout()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        RunCommand(f.Vm.OpenWorldDataCommand);
        var view = new WorldDataView { DataContext = f.Vm };
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
        foreach (var kind in f.Vm.WorldKinds.Select(k => k.Id).ToArray())
        {
            f.Localization.SetCulture(culture); f.Vm.WorldKindId = kind;
            // The page scrolls, so it is measured tall: nothing may spill sideways or overlap, whatever the language.
            view.Measure(new Size(1000, 1500)); view.Arrange(new Rect(0, 0, 1000, 1500)); view.UpdateLayout(); Pump();
            // Children of a collapsed block keep their last size, so only controls with every ancestor visible count.
            static bool Shown(DependencyObject node) { for (var n = node; n is not null && n is not Window; n = VisualTreeHelper.GetParent(n)) if (n is UIElement { Visibility: not Visibility.Visible }) return false; return true; }
            var controls = WorldVisuals(view).OfType<Control>().Where(c => c.ActualHeight > 0 && Shown(c) && c is TextBox or ComboBox or Button or CheckBox).ToArray();
            foreach (var c in controls)
            {
                var p = c.TranslatePoint(new Point(), view);
                Check(p.X >= -1 && p.Y >= -1 && p.X + c.ActualWidth <= 1001 && p.Y + c.ActualHeight <= 1501,
                    culture + " " + kind + " clips " + c.GetType().Name + " at " + p + " / " + c.RenderSize);
            }
            var fields = controls.OfType<TextBox>().ToArray();
            Check(fields.Length > 0 && fields.All(c => c.ActualHeight >= 29), culture + " inputs are missing or vertically clipped");
            var save = controls.OfType<Button>().Single(b => b.Command == f.Vm.SaveWorldCommand);
            // Issue 88 C01: Cancel is on the line of the tabs, at the right, and always in view.
            var tabs = (TabControl)view.FindName("KindTabs");
            var cancel = (Button)view.FindName("WorldCancelButton");
            var tabsTop = tabs.TranslatePoint(new Point(), view).Y; var cancelPoint = cancel.TranslatePoint(new Point(), view);
            Check(cancelPoint.Y >= tabsTop - 1 && cancelPoint.Y < tabsTop + 40 && cancelPoint.X > tabs.TranslatePoint(new Point(), view).X, culture + " " + kind + " Cancel is not on the line of the tabs: " + cancelPoint + " tabs " + tabsTop);
            Check(cancelPoint.Y + cancel.ActualHeight <= save.TranslatePoint(new Point(), view).Y, culture + " " + kind + " Cancel overlaps the form");
            var saveTop = save.TranslatePoint(new Point(), view).Y;
            Check(fields.All(c => c.TranslatePoint(new Point(), view).Y + c.ActualHeight <= saveTop), culture + " " + kind + " fields overlap Save at " + saveTop + " marshal=" + f.Vm.HasWorldMarshal + " fields=" + f.Vm.WorldFields.Count + ": " + string.Join(" | ", fields.Select(c => c.TranslatePoint(new Point(), view).Y + "+" + c.ActualHeight + " " + (c.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path))));
            if (culture == "de-DE" && kind == "hangar_wps" && Environment.GetEnvironmentVariable("RE_WORLD_SCREENSHOT") is { Length: > 0 } screenshot)
            {
                var bitmap = new RenderTargetBitmap(1000, 1500, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);
                using var output = File.Create(screenshot); encoder.Save(output);
            }
        }
    }
}
