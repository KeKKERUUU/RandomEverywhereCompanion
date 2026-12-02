using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

// Contextual details stay in the shell; no second window or unrelated tab strip.
public partial class CompanionOptionsView : UserControl
{
    private CompanionViewModel ViewModel => (CompanionViewModel)DataContext;
    private string _page = "General";
    public CompanionOptionsView()
    {
        InitializeComponent();
        Unloaded += (_, _) => { _deviceTimer.Stop(); if (DataContext is CompanionViewModel model) model.StopCatalogPreview(); };
        Loaded += (_, _) => _deviceTimer.Start();
        _deviceTimer.Tick += async (_, _) =>
        {
            // a microphone connected while the voice page is open shows up in its list (not while the list is open, or the page is hidden)
            if (DataContext is not CompanionViewModel model || !SpeechMicBox.IsVisible || SpeechMicBox.IsDropDownOpen) return;
            await model.RefreshMicrophonesAsync();
        };
        SpeechMicBox.DropDownOpened += async (_, _) => { if (DataContext is CompanionViewModel model) await model.RefreshMicrophonesAsync(); };
    }
    private readonly System.Windows.Threading.DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    public void SelectPage(string page)
    {
        if (DataContext is CompanionViewModel model) model.StopCatalogPreview();
        _page = page;
        foreach (var panel in OptionsPages.Children.OfType<FrameworkElement>()) panel.Visibility = Visibility.Collapsed;
        FrameworkElement selected = page switch
        {
            "Audio" or "Voices" => ViewModel.IsRecordedMode ? RecordedOptions : SyntheticOptions,
            "Tools" => MaintenanceOptions,
            "Diagnostics" => DiagnosticsOptions,
            "Recovery" => RecoveryOptions,
            "MissionUpdate" => MissionUpdateOptions,
            "WorldData" => WorldDataOptions,
            "Speech" => SpeechOptions,
            _ => GeneralOptions
        };
        selected.Visibility = Visibility.Visible;
        DetailsTitle.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(
            page is "Audio" or "Voices" ? "L[C.Flow.AudioOptions]" :
            page == "Tools" ? "L[C.Nav.Tools]" :
            page == "Diagnostics" ? "L[C.Recorded.Diagnostics]" :
            page == "Recovery" ? "L[C.Recovery.Title]" :
            page == "WorldData" ? "L[C.World.Title]" :
            page == "MissionUpdate" ? "L[C.MissionUpdate.Title]" :
            page == "Speech" ? "L[C.Speech.Title]" :
            "L[C.Nav.Settings]"));
        AudioFooter.Visibility = page is "Audio" or "Voices" ? Visibility.Visible : Visibility.Collapsed;
        UpdateAudioLayout();
    }
    private void AudioTabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(args.Source, SyntheticTabs))
        {
            if (DataContext is CompanionViewModel model) model.StopCatalogPreview();
            UpdateAudioLayout();
        }
    }
    private void UpdateAudioLayout()
    {
        if (OptionsLayout is null || DataContext is not CompanionViewModel model) return;
        // Every tab fills the window; a tab that does not fit scrolls inside itself.
        OptionsContentRow.Height = new GridLength(1, GridUnitType.Star);
        OptionsLayout.VerticalAlignment = VerticalAlignment.Stretch;
        OptionsLayout.MaxWidth = double.PositiveInfinity;
        OptionsLayout.HorizontalAlignment = HorizontalAlignment.Stretch;
    }
    // A log or snapshot is dragged out as a copy (to Discord, a folder); the original never moves.
    private System.Windows.Point _dragStart;
    private void LogRowDown(object sender, System.Windows.Input.MouseButtonEventArgs args) => _dragStart = args.GetPosition(null);
    private bool DragStarted(System.Windows.Input.MouseEventArgs args)
    {
        if (args.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return false;
        var moved = args.GetPosition(null) - _dragStart;
        return Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance;
    }
    private void LogRowMove(object sender, System.Windows.Input.MouseEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: DragFileRow row } source && DragStarted(args)) DragOut(source, row);
    }
    private void AppLogMove(object sender, System.Windows.Input.MouseEventArgs args)
    {
        if (sender is not FrameworkElement source || !DragStarted(args)) return;
        // Dragging saves the log first (no earlier save needed), then offers the saved file.
        if (!ViewModel.AutoSaveDiagnostics(true)) ViewModel.RefreshWorkFileViews();
        if (ViewModel.LogFiles.LastOrDefault() is { } row) DragOut(source, row);
    }
    private void AllLogsMove(object sender, System.Windows.Input.MouseEventArgs args)
    {
        if (sender is not FrameworkElement source || !DragStarted(args)) return;
        var copies = ViewModel.PrepareAllDragFiles();
        if (copies.Length > 0) DragDrop.DoDragDrop(source, new DataObject(DataFormats.FileDrop, copies), DragDropEffects.Copy);
        else ViewModel.ShowDragFailure();
    }
    private void DragOut(DependencyObject source, DragFileRow row)
    {
        var copy = ViewModel.PrepareDragFile(row);
        if (copy is null) { ViewModel.ShowDragFailure(); return; }
        DragDrop.DoDragDrop(source, new DataObject(DataFormats.FileDrop, new[] { copy }), DragDropEffects.Copy);
    }
    private void CatalogSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DataContext is CompanionViewModel model && sender is ListBox list) model.SetCatalogSelection(list.SelectedItems.OfType<CompanionChoice>());
    }
    private void CloseOptions(object sender, RoutedEventArgs args)
    {
        ViewModel.ReturnFromOptions();
    }
    private void ShowDiagnostics(object sender, RoutedEventArgs args) => ViewModel.OpenOptionsPage("Diagnostics");
    // Drops the unsaved changes of the tab on screen only; the other tabs keep theirs.
    private void DiscardTab(object sender, RoutedEventArgs args)
    {
        var tab = RecordedOptions.Visibility == Visibility.Visible ? "Recorded"
            : SyntheticOptions.Visibility != Visibility.Visible ? "All"
            : SyntheticTabs.SelectedItem == OutputTab ? "Output"
            : SyntheticTabs.SelectedItem == RadioTab ? "Radio"
            : SyntheticTabs.SelectedItem == TextPackTab ? "Voices" : "All";
        ViewModel.DiscardAudioEdits(tab);
    }
    // Hold to talk: the recognizer listens while the button is held, as it does for the push-to-talk key.
    private bool _holding;
    private void HoldDown(object sender, System.Windows.Input.MouseButtonEventArgs args) { _holding = true; HoldToTalkButton.CaptureMouse(); ViewModel.HoldToTalk(true); }
    private void HoldUp(object sender, System.Windows.Input.MouseButtonEventArgs args) { Release(); HoldToTalkButton.ReleaseMouseCapture(); }
    private void HoldLost(object sender, System.Windows.Input.MouseEventArgs args) => Release();
    private void Release() { if (!_holding) return; _holding = false; ViewModel.HoldToTalk(false); }
    private static string[] DroppedFiles(DragEventArgs args) => args.Data.GetData(DataFormats.FileDrop) as string[] ?? [];

    private void UpdateArchiveDragOver(object sender, DragEventArgs args)
    {
        var paths = DroppedFiles(args);
        args.Effects = paths.Length is > 0 and <= 128 && paths.All(p => Directory.Exists(p) || new[] { ".zip", ".rar", ".7z" }.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
            ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void UpdateArchiveDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        var paths = DroppedFiles(args);
        if (paths.Length is > 0 and <= 128) await ViewModel.AcceptUpdateArchivesAsync(paths);
    }

    private void RecordedDragOver(object sender, DragEventArgs args)
    {
        var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
        args.Effects = ViewModel.CanEditAudio && ViewModel.IsRecordedMode && paths is { Length: > 0 and <= 128 } &&
            paths.All(p => Path.GetExtension(p).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            ? DragDropEffects.Link : DragDropEffects.None;
        args.Handled = true;
    }
    private async void RecordedDrop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        if (args.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length is > 0 and <= 128 &&
            paths.All(p => Path.GetExtension(p).Equals(".xml", StringComparison.OrdinalIgnoreCase)))
            await ViewModel.RegisterRecordedPathsAsync(paths);
    }
}
