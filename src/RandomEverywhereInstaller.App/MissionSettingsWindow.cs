using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

/// <summary>
/// OFFLINE MISSION SETTINGS: every option of the settings page of the mission that writes a global, edited with the simulator closed.
/// Nothing is written until SAVE; Back offers to save; the options lock when the simulator starts while the page is open.
/// </summary>
public sealed class MissionSettingsWindow : Window
{
    private readonly MissionSettingsModel _model;
    private readonly Func<string, string> _text;
    private readonly Func<bool> _simulatorRunning;
    private readonly Func<IReadOnlyDictionary<string, JsonNode?>, string?> _save;
    private readonly Action<IReadOnlyDictionary<string, JsonNode?>> _exportFile;
    private readonly Func<JsonObject?> _importFile;
    private readonly List<Action> _refreshers = new();
    private readonly StackPanel _optionsHost = new();
    private readonly TextBlock _banner = new();
    private readonly Button _saveButton, _fileSaveButton, _fileLoadButton;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _locked, _closing;

    public MissionSettingsWindow(MissionSettingsModel model, Func<string, string> text, Func<bool> simulatorRunning,
        Func<IReadOnlyDictionary<string, JsonNode?>, string?> save, Action<IReadOnlyDictionary<string, JsonNode?>> exportFile, Func<JsonObject?> importFile)
    {
        _model = model; _text = text; _simulatorRunning = simulatorRunning; _save = save; _exportFile = exportFile; _importFile = importFile;
        Title = text("C.MSet.Title"); Width = 860; Height = 720; MinWidth = 640; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        Background = (Brush)FindResource("Brush.Window"); Foreground = (Brush)FindResource("Brush.Text");

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _banner.TextWrapping = TextWrapping.Wrap; _banner.Margin = new Thickness(0, 0, 0, 8); _banner.Style = (Style)FindResource("QuietText");
        Grid.SetRow(_banner, 1); root.Children.Add(_banner);

        BuildOptions();
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _optionsHost, Padding = new Thickness(0, 0, 8, 0) };
        Grid.SetRow(scroll, 2); root.Children.Add(scroll);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        _saveButton = MakeButton(text("C.MSet.Save"), "PrimaryButton", (_, _) => SaveNow());
        var back = MakeButton(text("C.MSet.Back"), "SecondaryButton", (_, _) => Close());
        _fileSaveButton = MakeButton(text("C.MSet.ToFile"), "SecondaryButton", (_, _) => _exportFile(_model.Snapshot()));
        _fileLoadButton = MakeButton(text("C.MSet.FromFile"), "SecondaryButton", (_, _) => LoadFromFile());
        DockPanel.SetDock(_saveButton, Dock.Right); DockPanel.SetDock(back, Dock.Right);
        footer.Children.Add(_saveButton); footer.Children.Add(back); footer.Children.Add(_fileSaveButton); footer.Children.Add(_fileLoadButton);
        Grid.SetRow(footer, 3); root.Children.Add(footer);
        Content = root;

        Closing += OnClosing;
        _watch.Tick += (_, _) => ApplyLock();
        Loaded += (_, _) => { ApplyLock(); _watch.Start(); };
        Closed += (_, _) => _watch.Stop();
    }

    private Button MakeButton(string content, string style, RoutedEventHandler click)
    {
        var button = new Button { Content = content, Style = (Style)FindResource(style), Margin = new Thickness(0, 0, 8, 0), MinWidth = 100 };
        button.Click += click; return button;
    }

    private void BuildOptions()
    {
        foreach (var section in _model.Sections)
        {
            var body = new StackPanel { Margin = new Thickness(4, 6, 0, 6) };
            foreach (var option in _model.Options.Where(o => o.Section == section)) body.Children.Add(BuildOption(option));
            var expander = new Expander { Header = new TextBlock { Text = _model.SectionText(section), FontWeight = FontWeights.SemiBold, FontSize = 16 }, Content = body, Margin = new Thickness(0, 0, 0, 6), IsExpanded = false };
            _optionsHost.Children.Add(new Border { Style = (Style)FindResource("Card"), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 0, 8), Child = expander });
        }
    }

    private StackPanel BuildOption(MissionSettingOption option)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
        // Same look as the titles of the other tabs: the title is bold and bigger, the explanation is the tooltip of the whole row.
        var label = new TextBlock { Text = _model.Text(option.LabelKey, option.Label), TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        var tooltip = _model.Text(option.TooltipKey, option.Tooltip);
        if (tooltip.Length > 0)
        {
            panel.ToolTip = tooltip; panel.Background = Brushes.Transparent;
            ToolTipService.SetShowDuration(panel, 60000); ToolTipService.SetInitialShowDelay(panel, 250);
        }
        panel.Children.Add(label);
        Action markChanged = () => label.Foreground = _model.Changes.ContainsKey(option.Global) ? (Brush)FindResource("Brush.Gold") : (Brush)FindResource("Brush.Text");
        UIElement editor;
        if (option.Kind == "choice")
        {
            var wrap = new WrapPanel();
            var buttons = new List<(RadioButton Button, MissionSettingChoice Choice)>();
            var outside = new TextBlock { FontSize = 12, Foreground = (Brush)FindResource("Brush.Gold"), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
            foreach (var choice in option.Choices)
            {
                var radio = new RadioButton { Content = _model.Text(choice.Key, choice.Title), GroupName = option.Global, FontSize = 14, Margin = new Thickness(0, 0, 18, 2), IsChecked = false };
                // A locked choice is shown (checked when the file holds it) but cannot be clicked: only the mission sets it.
                if (choice.Locked) { radio.IsEnabled = false; radio.Opacity = 1; radio.Foreground = (Brush)FindResource("Brush.Gold"); }
                else radio.Click += (_, _) => { _model.Set(option.Global, choice.Value); markChanged(); };
                wrap.Children.Add(radio); buttons.Add((radio, choice));
            }
            _refreshers.Add(() => { var now = _model.Current(option.Global)?.ToJsonString(); foreach (var (button, choice) in buttons) button.IsChecked = choice.Value?.ToJsonString() == now; markChanged();
                // Issue 153 C04: a value of the file that no button writes is shown and kept, not silently replaced.
                var odd = _model.IsOutsideChoices(option);
                outside.Visibility = odd ? Visibility.Visible : Visibility.Collapsed;
                if (odd) outside.Text = string.Format(CultureInfo.CurrentCulture, _text("C.MSet.OutsideList"), now);
            });
            wrap.Children.Add(outside);
            if (option.Choices.Any(c => c.Locked))
                wrap.Children.Add(new TextBlock { Text = _text("C.MSet.LockedChoiceNote"), FontSize = 12, Foreground = (Brush)FindResource("Brush.InfoLight"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            editor = wrap;
        }
        else if (option.Kind == "number")
        {
            // A slider like the one of the mission; beside it the value with the unit and the decimals (tofixed) of the mission.
            var slider = new Slider { Minimum = option.Min, Maximum = option.Max, SmallChange = 1, LargeChange = Math.Max(1, Math.Round((option.Max - option.Min) / 20)), TickFrequency = 1, IsSnapToTickEnabled = true, Width = 380, VerticalAlignment = VerticalAlignment.Center };
            var value = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Brush.InfoLight"), Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 };
            var updating = false;
            slider.ValueChanged += (_, _) =>
            {
                if (updating) return;
                _model.Set(option.Global, JsonValue.Create((long)Math.Round(slider.Value)));
                value.Text = _model.Describe(option); markChanged();
            };
            _refreshers.Add(() =>
            {
                updating = true;
                slider.Value = _model.Number(option.Global) ?? option.Min;
                updating = false;
                value.Text = _model.Describe(option); markChanged();
            });
            var row = new StackPanel { Orientation = Orientation.Horizontal }; row.Children.Add(slider); row.Children.Add(value);
            editor = row;
        }
        else
        {
            var box = new TextBox { Width = 260, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left };
            void Commit() { _model.Set(option.Global, string.IsNullOrEmpty(box.Text) ? null : JsonValue.Create(box.Text)); Show(); markChanged(); }
            void Show() => box.Text = _model.HasValue(option.Global) ? (_model.Current(option.Global) is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : string.Empty) : string.Empty;
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
            _refreshers.Add(() => { Show(); markChanged(); });
            editor = box;
        }
        panel.Children.Add(editor);
        foreach (var refresh in _refreshers.TakeLast(1)) refresh();
        return panel;
    }

    private void ApplyLock()
    {
        var running = _simulatorRunning();
        if (running != _locked || _banner.Text.Length == 0) { _locked = running; Update(); }
    }

    private void Update()
    {
        _optionsHost.IsEnabled = !_locked; _saveButton.IsEnabled = !_locked; _fileLoadButton.IsEnabled = !_locked;
        _banner.Text = _locked ? _text("C.MSet.Locked") : _text("C.MSet.Intro");
        _banner.Foreground = (Brush)FindResource(_locked ? "Brush.Error" : "Brush.TextMuted");
    }

    private void SaveNow()
    {
        if (_simulatorRunning()) { _locked = true; Update(); return; }
        var error = _save(_model.Changes);
        if (error is not null) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Error); return; }
        _model.MarkSaved(); foreach (var refresh in _refreshers) refresh();
        _banner.Text = _text("C.MSet.Saved"); _banner.Foreground = (Brush)FindResource("Brush.Success");
    }

    private void LoadFromFile()
    {
        var configuration = _importFile();
        if (configuration is null) return;
        var applied = _model.Load(configuration);
        foreach (var refresh in _refreshers) refresh();
        _banner.Text = string.Format(CultureInfo.CurrentCulture, _text("C.MSet.Loaded"), applied);
        _banner.Foreground = (Brush)FindResource("Brush.Gold");
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs args)
    {
        if (_closing || !_model.IsDirty) return;
        if (_locked) { if (MessageBox.Show(this, _text("C.MSet.DiscardLocked"), Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) args.Cancel = true; return; }
        var answer = MessageBox.Show(this, _text("C.MSet.SaveAsk"), Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) { args.Cancel = true; return; }
        if (answer == MessageBoxResult.Yes)
        {
            var error = _save(_model.Changes);
            if (error is not null) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Error); args.Cancel = true; return; }
            _model.MarkSaved();
        }
        _closing = true;
    }
}
