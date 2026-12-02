using System.Reflection;
using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void CrewPresetTranslatedLayout()
    {
        using var f = new Fixture();
        ApplyPackSnapshot(f.Vm, [Pack("EN", 16)], "", "EN");
        f.Vm.ApplyCrewPresetList(JsonSerializer.SerializeToElement(new { Presets = new[] { new { Name = "Alpine rescue crew", Language = "DE", MatchesCurrent = true } } }));
        var view = f.Options(); view.SelectPage("Voices");
        view.Measure(new Size(1000, 650)); view.Arrange(new Rect(0, 0, 1000, 650)); view.UpdateLayout(); Pump();
        var expander = Descendants(view).OfType<Expander>().Single(e => Equals(e.Header, f.Vm.L["C.CrewPreset.Title"]));
        expander.IsExpanded = true;
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            f.Localization.SetCulture(culture);
            f.Vm.Actors.Clear();
            for (var actor = 1; actor <= 12; actor++) f.Vm.Actors.Add(new ActorVoiceViewModel(actor, "Role " + actor));
            view.Measure(new Size(1000, 650)); view.Arrange(new Rect(0, 0, 1000, 650)); view.UpdateLayout(); Pump();
            var dispatcher = f.Vm.Actors.Single(row => row.Actor == 8);
            // The queued-voice message goes to the fixed status line: a per-row line would shift the rows below it.
            Check(!VisualDescendants((ScrollViewer)view.FindName("ActorVoicesList")).OfType<TextBlock>().Any(t => ReferenceEquals(t.DataContext, dispatcher)
                && BoundPath(t, TextBlock.TextProperty) == nameof(dispatcher.PreviewStatus)), "A per-row preview line would move the voice rows in " + culture);
            var texts = Descendants(expander).OfType<TextBlock>().Select(t => t.Text).ToArray();
            Check(texts.Any(t => t == f.Vm.CrewPresetStatus), "Preset status did not change language in " + culture);
            Check(!texts.Any(t => t.Contains("NamedCrewChoice", StringComparison.Ordinal)), "Preset selector displays an internal type name in " + culture);
            var buttons = Descendants(expander).OfType<Button>().Where(b => ReferenceEquals(b.Command, f.Vm.CrewPresetCommand)).ToArray();
            Check(buttons.Length == 6, "Preset action missing in " + culture);
            foreach (var button in buttons)
            {
                var point = button.TranslatePoint(new Point(), view);
                Check(button.ActualWidth > 0 && point.X >= 0 && point.X + button.ActualWidth <= 1001 && point.Y + button.ActualHeight <= 650,
                    "Preset action is outside the viewport in " + culture);
            }
            Check(((ScrollViewer)view.FindName("ActorVoicesList")).ActualHeight >= 120, "Preset controls leave no space for actors in " + culture);
            var folder = Environment.GetEnvironmentVariable("RE_CREW_SHOTS");
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
                var bitmap = new RenderTargetBitmap(1000, 650, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(folder, culture + ".png")); encoder.Save(output);
            }
        }
    }

    private static void CrewPresetUiConfirmation()
    {
        var dialogs = new RejectingDialogs { AllowInformation = true };
        using var f = new Fixture(dialogs: dialogs);
        f.Vm.ApplyCrewPresetList(JsonSerializer.SerializeToElement(new { Presets = new[] { new { Name = "UK crew", Language = "EN", MatchesCurrent = true } } }));
        Check(f.Vm.CrewPreset?.Name == "UK crew" && f.Vm.CrewPresetStatus == f.Vm.L["C.CrewPreset.Matches"], "Matching crew was not selected or labeled.");
        f.Vm.CrewPresetCommand.Execute("delete"); Pump();
        Check(dialogs.Confirmations == 1 && f.Vm.CrewPresets.Count == 1, "Rejected deletion changed the preset list.");
        f.Vm.CrewPresetCommand.Execute("save"); Pump();
        Check(dialogs.Confirmations == 2, "Replacing an existing preset did not ask for confirmation.");
        Check(typeof(CompanionViewModel).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm) is null,
            "Rejected preset operation started a runtime.");
        f.Vm.HeadsetDevice = new CompanionChoice("fixture-device", "Changed device");
        Check(f.Vm.HasPendingAudioEdits && f.Vm.CrewPresetStatus == f.Vm.L["C.CrewPreset.Unsaved"], "Preset status concealed unsaved audio edits.");
        f.Vm.CrewPresetCommand.Execute("save"); Pump();
        Check(dialogs.InformationCount == 1 && dialogs.Confirmations == 2, "Unsaved preset capture was not blocked before persistence.");
        SetState(f.Vm, "IsRunning", true);
        var selectedBeforeLoad = f.Vm.CrewPreset;
        var deviceBeforeLoad = f.Vm.HeadsetDevice;
        f.Vm.CrewPresetCommand.Execute("load"); Pump();
        Check(dialogs.Confirmations == 3 && f.Vm.HasPendingAudioEdits && f.Vm.IsRunning,
            "Declined preset load must preserve pending edits and active session state");
        Check(ReferenceEquals(f.Vm.CrewPreset, selectedBeforeLoad) && ReferenceEquals(f.Vm.HeadsetDevice, deviceBeforeLoad) &&
            typeof(CompanionViewModel).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm) is null,
            "Declined preset load changed crew/device or initialized a worker");
        SetState(f.Vm, "IsRunning", false);
        f.Vm.CrewPresetName = "Draft new name";
        f.Vm.ApplyCrewPresetList(JsonSerializer.SerializeToElement(new { Presets = new[] { new { Name = "UK crew", Language = "EN", MatchesCurrent = true } } }));
        Check(f.Vm.CrewPresetName == "Draft new name" && f.Vm.HasPendingAudioEdits, "Library refresh discarded draft input.");
        var rejected = false;
        try { f.Vm.ApplyCrewPresetList(JsonSerializer.SerializeToElement(new { Presets = new[] { new { Name = "broken" } } })); }
        catch (KeyNotFoundException) { rejected = true; }
        Check(rejected && f.Vm.CrewPresets.Count == 1 && f.Vm.CrewPresets[0].Name == "UK crew" && f.Vm.CrewPresetName == "Draft new name",
            "Malformed library response discarded the previously displayed presets or draft.");
    }
}
