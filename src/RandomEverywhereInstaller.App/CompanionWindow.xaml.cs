using System.ComponentModel;
using System.Windows;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Localization;

namespace RandomEverywhereInstaller.App;

public partial class CompanionWindow : Window
{
    private CompanionViewModel? _viewModel;
    private Task? _initialization;
    internal bool IsClosed { get; private set; }
    private readonly WindowCloseCoordinator _closeCoordinator;
    private MainWindowViewModel? _installer;
    private TaskCompletionSource? _installerCompletion;
    private bool _fatalExit;
    private bool _exiting;
    /// <summary>Raised when the X hid the window in the notification area (the shell tells the user where it went).</summary>
    public event Action? HiddenToTray;

    internal async Task PrepareFatalExitAsync()
    {
        _fatalExit = true;
        IsEnabled = false;
        _installer?.RequestCancellation();
        if (_viewModel is null) return;
        _viewModel.RequestFatalCancellation();
        // Let cancellable file operations finish rollback before disposing their services.
        while (_installer is { IsBusy: true } || _viewModel.IsBusy) await Task.Delay(100);
        await _viewModel.DisposeAsync();
    }

    public async Task ShowInstallerAsync(MainWindowViewModel installer)
    {
        if (_installer is not null) throw new InvalidOperationException("An installer session is already open.");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _installerCompletion = completion;
        void Finish(object? sender, EventArgs args) => completion.TrySetResult();
        _installer = installer;
        installer.ExitRequested += Finish;
        InstallerHost.Content = new InstallerView { DataContext = installer };
        CompanionBody.Visibility = Visibility.Collapsed;
        SimulatorConnectionBar.Visibility = Visibility.Collapsed;
        // The embedded workflow owns progress; do not display a stale second status bar.
        ShellStatusBar.Visibility = Visibility.Collapsed;
        ShellStatusRow.Height = new GridLength(0);
        InstallerHost.Visibility = Visibility.Visible;
        try { await completion.Task; }
        finally
        {
            installer.ExitRequested -= Finish;
            InstallerHost.Content = null;
            InstallerHost.Visibility = Visibility.Collapsed;
            CompanionBody.Visibility = Visibility.Visible;
            SimulatorConnectionBar.ClearValue(VisibilityProperty);
            ShellStatusBar.Visibility = Visibility.Visible;
            ShellStatusRow.Height = GridLength.Auto;
            _installer = null;
            _installerCompletion = null;
        }
    }
    public CompanionWindow(CompanionViewModel viewModel) : this()
    {
        AttachViewModel(viewModel);
    }
    internal CompanionWindow(ILocalizationService localization) : this()
    {
        DataContext = new StartupShell(new LocalizedText(localization));
    }
    private sealed record StartupShell(LocalizedText L)
    {
        public string Section { get; } = "Loading";
        public bool IsInitializing { get; } = true;
        public bool IsBusy { get; } = true;
    }
    private CompanionWindow()
    {
        _closeCoordinator = new WindowCloseCoordinator(Dispatcher,
            () => _viewModel?.DisposeAsync().AsTask() ?? Task.CompletedTask, Close,
            error => System.Diagnostics.Trace.TraceError("Companion shutdown: {0}", error));
        InitializeComponent();
        // The buttons stay at the right edge: beside the status when the bar is wide, on a row of their own (still right) when it is narrow.
        SimulatorConnectionBar.SizeChanged += (_, _) =>
        {
            var narrow = SimulatorConnectionBar.ActualWidth < 900;
            System.Windows.Controls.DockPanel.SetDock(ConnectionButtons, narrow ? System.Windows.Controls.Dock.Bottom : System.Windows.Controls.Dock.Right);
            ConnectionButtons.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            ConnectionButtons.Margin = narrow ? new Thickness(0, 2, 0, 0) : new Thickness(12, 0, 0, 0);
        };
        SourceInitialized += (_, _) =>
        {
            WindowWorkArea.Attach(this);
        };
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1180, area.Width); Height = Math.Min(760, area.Height);
        var minimum = WindowWorkArea.MinimumSize(area.Size);
        MinWidth = minimum.Width; MinHeight = minimum.Height;
        Loaded += async (_, _) => { if (_viewModel is not null) await InitializeViewModelAsync(); };
        Closing += CloseSafely;
        Closed += (_, _) => { IsClosed = true; _installer?.Dispose(); _installerCompletion?.TrySetResult(); };
    }
    internal void AttachViewModel(CompanionViewModel viewModel)
    {
        if (_viewModel is not null || IsClosed) throw new InvalidOperationException("The startup shell cannot be attached twice or after closure.");
        _viewModel = viewModel; DataContext = viewModel;
        viewModel.OptionsRequested += page => InlineOptions.SelectPage(page);
        viewModel.RefreshHintRequested += () => new RefreshHintWindow(viewModel) { Owner = this }.ShowDialog();
    }
    internal Task InitializeViewModelAsync() => _viewModel is null ? Task.CompletedTask : _initialization ??= _viewModel.InitializeAsync();
    internal void EnableInstalledChangelog(CompanionViewModel companion, bool fromSimulator, TrayIconService tray, string buildKey)
    {
        companion.EstablishChangelogBaseline(buildKey);
        var scheduled = false;
        void Schedule()
        {
            if (scheduled || IsClosed || !IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
            scheduled = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
            {
                scheduled = false;
                if (IsClosed || !IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
                tray.Restored -= Schedule;
                Activated -= Opened;
                PreviewMouseDown -= Interacted;
                PreviewKeyDown -= Interacted;
                companion.OfferInstalledChangelog(buildKey);
            }));
        }
        void Opened(object? sender, EventArgs args) => Schedule();
        void Interacted(object? sender, System.Windows.Input.InputEventArgs args) => Schedule();
        tray.Restored += Schedule;
        if (!fromSimulator) Activated += Opened;
        PreviewMouseDown += Interacted;
        PreviewKeyDown += Interacted;
        if (!fromSimulator || tray.WasRestored) Schedule();
    }

    private void OpenLanguages(object sender, RoutedEventArgs args) => LanguagePopup.IsOpen = true;
    private void LanguagePicked(object sender, System.Windows.Controls.SelectionChangedEventArgs args)
    {
        if (LanguagePopup.IsOpen && args.AddedItems.Count > 0) LanguagePopup.IsOpen = false;
    }
    private void Minimize(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs args) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    // The X hides the program in the notification area when the tray icon and its option are on; Exit really closes it.
    private void CloseWindow(object sender, RoutedEventArgs args) => Close();
    private void ExitClick(object sender, RoutedEventArgs args) => ExitApplication();
    public void ExitApplication() { _exiting = true; Close(); }
    public void CloseAfterUpdate()
    {
        _exiting = true;
        IsEnabled = false;
        _closeCoordinator.Request();
    }
    private void CloseSafely(object? sender, CancelEventArgs args)
    {
        if (_fatalExit) return;
        if (_closeCoordinator.CanClose) return;
        args.Cancel = true;
        if (_viewModel is null) { _closeCoordinator.Request(); return; }
        if (_viewModel.IsInitializing)
        {
            _viewModel.CancelInitialization(); IsEnabled = false; _closeCoordinator.Request(); return;
        }
        if (!_exiting && _installer is not { IsBusy: true } && !_viewModel.IsBusy && _viewModel.HidesOnClose && _viewModel.HasEntered)
        {
            ShowInTaskbar = false; Hide(); HiddenToTray?.Invoke();
            return;
        }
        if (_installer is { IsBusy: true }) { _installer.RequestCancellation(); return; }
        if (_viewModel.IsBusy) { _exiting = false; return; }
        if (!_viewModel.TryLeaveAudioEdits()) { _exiting = false; return; }
        IsEnabled = false;
        _closeCoordinator.Request();
    }
}
