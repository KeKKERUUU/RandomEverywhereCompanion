using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Media;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static CompanionSettings StartupSettings(Fixture f) =>
        (CompanionSettings)typeof(CompanionViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Vm)!;

    private static void ConfigureStartup(Fixture f)
    {
        var settings = StartupSettings(f);
        settings.WelcomeShown = true; settings.SetupCompleted = true; settings.AutoConnect = false; settings.SoundAutoCheck = false;
        f.Vm.LegacySearchRoot = Path.GetDirectoryName(f.WorkFolder);
    }

    private static void Until(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(8)) { Pump(); Thread.Sleep(1); }
        Check(ready(), "Isolated startup condition timed out");
    }

    private static void StartupWorkerPhases()
    {
        foreach (var name in new[] { "settings-fixture", "cleanup-fixture" })
        {
            using var gate = new ManualResetEventSlim();
            var uiThread = Environment.CurrentManagedThreadId; var worker = 0;
            var pending = StartupPhase.RunAsync(name, () => { worker = Environment.CurrentManagedThreadId; gate.Wait(TimeSpan.FromSeconds(8)); return 17; });
            try
            {
                Until(() => worker != 0);
                var clicked = false; new Button().Dispatcher.BeginInvoke(() => clicked = true, DispatcherPriority.Input);
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 240) { Pump(); Thread.Sleep(1); }
                Check(worker != uiThread && clicked && !pending.IsCompleted, "Bootstrap I/O blocks input or is not awaited");
            }
            finally { gate.Set(); AwaitWizardTask(pending); }
            var line = SessionDiagnostics.Snapshot().Split('\n').Last(value => value.Contains("phase=" + name + ";", StringComparison.Ordinal));
            Check(line.Contains("ui=False", StringComparison.Ordinal) && line.Contains("outcome=completed", StringComparison.Ordinal), "Phase diagnostics lost thread/outcome: " + line);
            Console.WriteLine("MEASURE " + line.Trim());
        }
        try { StartupPhase.Measure<int>("failure-fixture", () => throw new IOException("fixture")); }
        catch (IOException) { }
        Check(SessionDiagnostics.Snapshot().Contains("phase=failure-fixture;", StringComparison.Ordinal) && SessionDiagnostics.Snapshot().Contains("outcome=failed", StringComparison.Ordinal), "Failed timing was discarded");
    }

    private static void StartupControlledMeasurements()
    {
        foreach (var packages in new[] { 0, 200 })
        for (var sample = 0; sample < 3; sample++)
        {
            using var f = new Fixture(savedCommunity: true, missionUpdates: new FakeMissionUpdates());
            ConfigureStartup(f);
            for (var i = 0; i < packages; i++)
            {
                var directory = Path.Combine(f.WorkFolder, "unrelated-" + i);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "manifest.json"), "{\"package_version\":\"1.0.0\"}");
            }
            if (packages > 0)
            {
                var known = Path.Combine(f.WorkFolder, "30west-hems-objects", "SimObjects", "Airplanes", "30West_Deer");
                Directory.CreateDirectory(known);
                File.WriteAllText(Path.Combine(known, "aircraft.cfg"), "[VERSION]");
                File.WriteAllText(Path.Combine(f.WorkFolder, "30west-hems-objects", "manifest.json"), "{\"package_version\":\"1.5.0\"}");
            }
            var marker = Guid.NewGuid().ToString("N");
            SessionDiagnostics.Write(marker);
            var clock = Stopwatch.StartNew();
            AwaitWizardTask(f.Vm.InitializeAsync());
            var elapsed = clock.Elapsed.TotalMilliseconds;
            Check(!f.Vm.IsInitializing && !f.Vm.IsVerifyingAddons, "Controlled startup did not reach readiness");
            var snapshot = SessionDiagnostics.Snapshot();
            var lines = snapshot[(snapshot.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]
                .Split('\n').Where(line => line.Contains("[PERF]", StringComparison.Ordinal)).ToArray();
            Check(lines.Any(line => line.Contains("phase=inventory/total;", StringComparison.Ordinal)), "Inventory timing missing");
            Check(!lines.Any(line => line.Contains("phase=runtime/", StringComparison.Ordinal)), "Startup unexpectedly prepared the lazy runtime");
            Console.WriteLine(FormattableString.Invariant($"BENCH startup packages={packages}; sample={sample}; total_ms={elapsed:F1}; runtime=not-requested; synthetic-delay=none"));
            foreach (var line in lines) Console.WriteLine("BENCH " + line.Trim());
        }
        using var runtimeFixture = new Fixture();
        var audio = runtimeFixture.Store.Load().AudioStoragePath;
        var client = new CompanionRuntimeClient(audio);
        try
        {
            var extract = typeof(CompanionRuntimeClient).GetMethod("ExtractRuntime", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (var sample = 0; sample < 3; sample++)
            {
                var pending = StartupPhase.RunAsync("runtime/preparation", () =>
                {
                    RandomEverywhereInstaller.Storage.CompanionStoragePaths.PreflightDownloads(audio);
                    return (string)extract.Invoke(client, null)!;
                });
                AwaitWizardTask(pending);
                Check(File.Exists(pending.Result) && !client.IsStarted, "Preparation started a worker or failed to materialize its payload");
                Console.WriteLine("BENCH runtime sample=" + sample + "; mode=" + (sample == 0 ? "extract" : "verified-reuse") + "; process=not-started");
                Console.WriteLine("BENCH " + SessionDiagnostics.Snapshot().Split('\n').Last(line => line.Contains("phase=runtime/preparation;", StringComparison.Ordinal)).Trim());
            }
        }
        finally { client.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void StartupInventoryRemainsResponsive()
    {
        foreach (var phase in new[] { "backups", "packages", "versions", "aircraft", "maps-sounds", "mission", "mission-version", "legacy" })
        {
            using var f = new Fixture(savedCommunity: true, missionUpdates: new FakeMissionUpdates()); ConfigureStartup(f);
            using var gate = new ManualResetEventSlim(); var worker = 0; var calls = 0;
            var uiThread = Environment.CurrentManagedThreadId;
            f.Vm.InitializationCheck = current =>
            {
                if (current != phase) return;
                calls++; worker = Environment.CurrentManagedThreadId;
                if (!gate.Wait(TimeSpan.FromSeconds(8))) throw new IOException("Fixture gate expired");
            };
            var window = new CompanionWindow(f.Vm);
            var pending = f.Vm.InitializeAsync();
            try
            {
                Check(ReferenceEquals(pending, f.Vm.InitializeAsync()), "Initialization was duplicated");
                Until(() => worker != 0); Pump();
                Check(f.Vm.IsInitializing && f.Vm.IsVerifyingAddons && !f.Vm.IsBusy && !f.Vm.ContinueCommand.CanExecute(null), "Startup readiness/command guards disappeared during " + phase);
                Check(((FrameworkElement)window.FindName("StartupPage")).Visibility != Visibility.Visible && f.Vm.Section != "Loading", "Returning user is held on the starting page during " + phase);
                var clicked = false; var button = new Button(); button.Click += (_, _) => clicked = true;
                Dispatcher.CurrentDispatcher.BeginInvoke(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), DispatcherPriority.Input);
                var timer = Stopwatch.StartNew(); while (timer.ElapsedMilliseconds < 240) { Pump(); Thread.Sleep(1); }
                Check(clicked && worker != uiThread && !pending.IsCompleted, "Dispatcher did not accept input during " + phase);
            }
            finally { gate.Set(); AwaitWizardTask(pending); window.CloseAfterUpdate(); Pump(); }
            Check(calls == 1 && !f.Vm.IsInitializing && !f.Vm.IsBusy && f.Vm.Section != "Loading", "Initialization did not finish exactly once");
            var label = phase == "backups" ? "startup/backup-consolidation" : phase == "legacy" ? "inventory/legacy-storage" : "inventory/" + phase;
            var line = SessionDiagnostics.Snapshot().Split('\n').Last(value => value.Contains("phase=" + label + ";", StringComparison.Ordinal));
            Check(line.Contains("ui=False", StringComparison.Ordinal), "Inventory returned to the UI thread: " + line);
            Console.WriteLine("MEASURE " + line.Trim());
        }
    }

    private static void StartupCancellationJoinsWork()
    {
        using var f = new Fixture(savedCommunity: true, missionUpdates: new FakeMissionUpdates()); ConfigureStartup(f);
        using var gate = new ManualResetEventSlim(); var entered = false;
        f.Vm.InitializationCheck = phase => { if (phase == "packages") { entered = true; gate.Wait(TimeSpan.FromSeconds(8)); } };
        var window = new CompanionWindow(f.Vm); var pending = f.Vm.InitializeAsync();
        try
        {
            Until(() => entered); window.ExitApplication(); Pump();
            Check(!window.IsClosed && !window.IsEnabled && f.Vm.IsDisposed && !pending.IsCompleted, "Close abandoned an active startup reader");
        }
        finally { gate.Set(); AwaitWizardTask(pending); Until(() => window.IsClosed); }
        Check(f.Vm.InstalledPackages.Count == 0 && !f.Vm.IsVerifyingAddons && !f.Vm.IsBusy, "Cancelled startup applied late inventory or entered the app");
    }

    private static void StartupFailureRemainsVisible()
    {
        using var f = new Fixture(savedCommunity: true, dialogs: new RejectingDialogs(), missionUpdates: new FakeMissionUpdates()); ConfigureStartup(f);
        f.Vm.InitializationCheck = phase => { if (phase == "aircraft") throw new IOException("fixture startup read failed"); };
        AwaitWizardTask(f.Vm.InitializeAsync());
        Check(!f.Vm.IsBusy && !f.Vm.IsInitializing && f.Vm.Section == "Community" && f.Vm.StatusColor == "#F01B3B", "Startup failure became Ready/Home");
        Check(f.Vm.Detail.Contains("fixture startup read failed", StringComparison.Ordinal), "Startup error detail disappeared");
    }

    private static void StartupBootstrapShell()
    {
        using var f = new Fixture(); var window = new CompanionWindow(f.Localization);
        try
        {
            Pump(); var page = (FrameworkElement)window.FindName("StartupPage");
            Check(page.Visibility == Visibility.Visible && Descendants(page).OfType<TextBlock>().Any(text => text.Text == f.Vm.L["C.Status.Starting"]), "Bootstrap has no Starting text before reading settings");
            Check(Descendants(page).OfType<ProgressBar>().Single().IsIndeterminate, "Bootstrap progress is not indeterminate");
        }
        finally { window.ExitApplication(); Pump(); }
        Check(window.IsClosed, "Unattached startup shell could not close");
    }

    private static void StartupDiscoveryIsIsolatedAndResponsive()
    {
        foreach (var welcomed in new[] { false, true })
        {
            using var f = new Fixture(missionUpdates: new FakeMissionUpdates()); ConfigureStartup(f);
            StartupSettings(f).WelcomeShown = welcomed;
            Directory.CreateDirectory(f.WorkFolder);
            using var gate = new ManualResetEventSlim(); var worker = 0;
            var uiThread = Environment.CurrentManagedThreadId;
            f.Vm.CommunityDiscovery = (_, token) =>
            {
                worker = Environment.CurrentManagedThreadId;
                gate.Wait(token); return Task.FromResult<string?>(f.WorkFolder);
            };
            var window = new CompanionWindow(f.Vm); var pending = f.Vm.InitializeAsync();
            try
            {
                Until(() => worker != 0); var timer = Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 240) { Pump(); Thread.Sleep(1); }
                Check(worker != uiThread && f.Vm.IsInitializing && f.Vm.IsVerifyingAddons && !pending.IsCompleted, "Profile discovery blocked input or dropped readiness");
                var indicator = (FrameworkElement)window.FindName(welcomed ? "StartupPage" : "DisclaimerStartupIndicator");
                Check(indicator.Visibility == Visibility.Visible, "First-run or returning startup has no visible indicator");
            }
            finally { gate.Set(); AwaitWizardTask(pending); window.CloseAfterUpdate(); Pump(); }
            Check(f.Store.Load().CommunityPath == f.WorkFolder && f.Vm.Section != "Loading", "Automatically detected Community was not saved or startup never routed");
        }
    }

    private static void RenderShell(FrameworkElement root, Size size)
    { root.Measure(size); root.Arrange(new Rect(new Point(), size)); root.UpdateLayout(); Pump(); }

    private static void Within(FrameworkElement element, FrameworkElement root, Size size, string context)
    {
        var origin = element.TranslatePoint(new Point(), root);
        Check(origin.Y >= -1 && origin.Y + element.ActualHeight <= size.Height + 1 && origin.X >= -1 && origin.X + element.ActualWidth <= size.Width + 1,
            context + " outside " + size + ": " + new Rect(origin, element.RenderSize));
    }

    private static void MinimumWindowLayouts()
    {
        using var f = new Fixture(savedCommunity: true); var window = new CompanionWindow(f.Vm);
        try
        {
            var root = (FrameworkElement)window.Content; var section = typeof(CompanionViewModel).GetProperty("Section")!;
            var options = (CompanionOptionsView)window.FindName("InlineOptions");
            typeof(CompanionViewModel).GetField("_optionsOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, "Audio");
            f.Vm.SyntheticVolume = 91; // Keep the real Save button visible in the action bar.
            foreach (var scale in new[] { 1d, 1.25, 1.5, 1.75 })
            foreach (var work in new[] { new Size(1920, 1040), new Size(1280, 680) })
            {
                var available = new Size(work.Width / scale, work.Height / scale);
                var size = WindowWorkArea.MinimumSize(available);
                VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                Check(size.Width <= available.Width && size.Height <= available.Height, "Minimum exceeds the current monitor work area");
                foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
                {
                    if (!f.Localization.SupportedCultures.Contains(culture)) continue;
                    // All locales and all DPIs retain the constrained work-area
                    // case. The larger area gets a representative locale in the
                    // ordinary run; --stress restores the full 40-way matrix.
                    if (!TestRun.Stress && work.Width == 1920 && culture != "en-US") continue;
                    f.Localization.SetCulture(culture);
                    foreach (var page in new[] { "Home", "Mission", "Audio", "Community", "Disclaimer", "Setup", "General", "Diagnostics", "Tools", "Voices", "Speech", "WorldData", "MissionUpdate" })
                    {
                        section.SetValue(f.Vm, page is "Home" or "Mission" or "Audio" or "Community" or "Disclaimer" or "Setup" ? page : "Options");
                        if (f.Vm.Section == "Options") options.SelectPage(page);
                        RenderShell(root, size);
                        var context = page + "/" + culture + "/" + scale + "/" + work;
                        Within((FrameworkElement)window.FindName("ShellStatusBar"), root, size, context + " status");
                        var bar = (FrameworkElement)window.FindName("SimulatorConnectionBar");
                        if (bar.Visibility == Visibility.Visible)
                        {
                            Within(bar, root, size, context + " connection");
                            foreach (var running in new[] { false, true })
                            {
                                typeof(CompanionViewModel).GetProperty("IsRunning")!.SetValue(f.Vm, running); RenderShell(root, size);
                                var action = (FrameworkElement)window.FindName(running ? "DisconnectSimulatorButton" : "ConnectSimulatorButton");
                                Within(action, root, size, context + " action");
                                var save = (FrameworkElement)window.FindName("SavePendingAudioButton");
                                if (save.Visibility == Visibility.Visible) Within(save, root, size, context + " save");
                            }
                            typeof(CompanionViewModel).GetProperty("IsRunning")!.SetValue(f.Vm, false);
                        }
                    }
                }
            }
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    private static void WindowWarningsRetainActionSpace()
    {
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            using var f = new Fixture(savedCommunity: true);
            f.Localization.SetCulture(culture);
            typeof(CompanionViewModel).GetField("_missionSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(f.Vm, f.Vm.L["C.Sounds.InvalidMapping"]);
            typeof(CompanionViewModel).GetMethod("SetSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Vm, ["C.SoundIntegration.Pending", "retained recovery details"]);
            typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Mission");
            f.Vm.SyntheticVolume = 91;
            var window = new CompanionWindow(f.Vm);
            try
            {
                var root = (FrameworkElement)window.Content;
                foreach (var scale in new[] { 1.25, 1.5, 1.75, 2d })
                foreach (var work in new[] { new Size(1280, 600), new Size(1024, 700) })
                foreach (var running in new[] { false, true })
                {
                    VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                    var size = WindowWorkArea.MinimumSize(new Size(work.Width / scale, work.Height / scale));
                    typeof(CompanionViewModel).GetProperty("IsRunning")!.SetValue(f.Vm, running);
                    RenderShell(root, size);
                    var context = culture + "/" + scale + "/" + work + "/running=" + running;
                    Check(f.Vm.HasMissionSoundNotice && f.Vm.HasSoundIntegrationNotice, "Both real warnings must be active.");
                    Within((FrameworkElement)window.FindName("ShellStatusBar"), root, size, context + " status");
                    Within((FrameworkElement)window.FindName("SimulatorConnectionBar"), root, size, context + " connection");
                    Within((FrameworkElement)window.FindName(running ? "DisconnectSimulatorButton" : "ConnectSimulatorButton"), root, size, context + " action");
                    var save = (FrameworkElement)window.FindName("SavePendingAudioButton");
                    Check(save.Visibility == Visibility.Visible, "Save action must be part of the warning layout regression.");
                    Within(save, root, size, context + " save");
                    var mission = (ScrollViewer)window.FindName("MissionActionsScroll");
                    Check(mission.ViewportHeight >= 36, context + " warnings consumed all reachable Mission content: " + mission.ViewportHeight +
                        "; connection=" + ((FrameworkElement)window.FindName("SimulatorConnectionBar")).ActualHeight +
                        "; status=" + ((FrameworkElement)window.FindName("ShellStatusBar")).ActualHeight +
                        "; body=" + ((FrameworkElement)window.FindName("CompanionBody")).ActualHeight);
                }
            }
            finally { window.CloseAfterUpdate(); Pump(); }
        }
    }

    private static void CompactWarningsRetainDetailsAndActions()
    {
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            using var f = new Fixture(savedCommunity: true); f.Localization.SetCulture(culture);
        Check(!f.Vm.HasAnyNotice && f.Vm.NoticesSummary == f.Vm.L["C.Notices.None"] && f.Vm.HomeToolsStatus.Length == 0, "Without warnings the page must say there are none.");
        typeof(CompanionViewModel).GetField("_missionSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(f.Vm, f.Vm.L["C.Sounds.InvalidMapping"]);
        typeof(CompanionViewModel).GetField("_missionSoundDetails", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(f.Vm, "original mission details");
        typeof(CompanionViewModel).GetMethod("SetSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Vm, ["C.SoundIntegration.Pending", "original recovery details"]);
            var window = new CompanionWindow(f.Vm);
            try
            {
                Pump();
                // Warnings are not a status-bar button any more: they live on the Tools page.
                Check(window.FindName("ShellWarningsButton") is null && window.FindName("ShellWarningsPopup") is null, "The status bar must not carry a warnings button or popup.");
                typeof(CompanionViewModel).GetMethod("RaiseNoticesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
                Check(f.Vm.HasAnyNotice && f.Vm.HasH145TabNotice && f.Vm.HasMissionTabNotice, "Each warning must mark its own tab.");
                Check(f.Vm.NoticesSummary == f.Vm.L["C.Notices.Some"] && f.Vm.HomeToolsStatus == f.Vm.L["C.Notices.Some"], "The Tools page and tile must say there are warnings.");
                typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Tools");
                var options = (CompanionOptionsView)window.FindName("InlineOptions");
                options.SelectPage("Tools");
                RenderShell((FrameworkElement)window.Content, new Size(1100, 700));
                // Each tab has two columns and its warnings sit in its own right column, only on the tab that has a dot.
                var tabs = (TabControl)options.FindName("MaintenanceTabs");
                Check(options.FindName("MaintenanceNotices") is null, "The warnings must not live in a separate window outside the tabs.");
                tabs.SelectedIndex = 0; RenderShell((FrameworkElement)window.Content, new Size(1100, 700));
                var column = (FrameworkElement)options.FindName("MaintenanceNoticesMission");
                Check(column is not null && ((FrameworkElement)options.FindName("MaintenanceOptions")).Visibility == Visibility.Visible && column.Visibility == Visibility.Visible, "The Mission tab warnings are missing from its right column.");
                var text = Descendants(column!).OfType<TextBlock>().ToArray();
                Check(text.Any(item => item.Text == f.Vm.L["C.Notices.Title"]), "The warnings column lacks its title.");
                Check(text.Any(item => item.Text == f.Vm.MissionSoundNotice && (string)item.ToolTip == "original mission details"), "Mission text/details were truncated or replaced.");
                Check(Descendants(column!).OfType<Button>().Any(item => ReferenceEquals(item.Command, f.Vm.RepairMissionSoundsCommand)), "Repair command was lost.");
                tabs.SelectedIndex = 1; RenderShell((FrameworkElement)window.Content, new Size(1100, 700));
                var h145 = (FrameworkElement)options.FindName("MaintenanceNoticesH145");
                Check(h145 is not null && h145.Visibility == Visibility.Visible, "The H145 tab warnings are missing from its right column.");
                Check(Descendants(h145!).OfType<TextBlock>().Any(item => item.Text == f.Vm.SoundIntegrationNotice && (string)item.ToolTip == "original recovery details"), "Recovery text/details were truncated or replaced.");
                Check(Descendants(h145!).OfType<Button>().Any(item => ReferenceEquals(item.Command, f.Vm.RetrySoundIntegrationCommand)), "Retry command was lost.");
                tabs.SelectedIndex = 0;
                // Fixed: the notices clear and the page says so again.
                typeof(CompanionViewModel).GetField("_missionSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Vm, "");
                typeof(CompanionViewModel).GetMethod("SetSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, ["", ""]);
                typeof(CompanionViewModel).GetMethod("RaiseNoticesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null);
                Check(!f.Vm.HasAnyNotice && f.Vm.NoticesSummary == f.Vm.L["C.Notices.None"], "Fixed warnings must leave 'no warnings'.");
            }
            finally { window.CloseAfterUpdate(); Pump(); }
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeLimits { public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendWindowMessage(nint hwnd, int message, nint wParam, nint lParam);

    private static void NativeTrackingMinimumIsEnforced()
    {
        using var f = new Fixture(); var window = new CompanionWindow(f.Localization);
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<NativeLimits>());
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            Marshal.StructureToPtr(new NativeLimits(), pointer, false);
            _ = SendWindowMessage(handle, 0x24, 0, pointer);
            var limits = Marshal.PtrToStructure<NativeLimits>(pointer);
            var dpi = VisualTreeHelper.GetDpi(window);
            Check(limits.MinTrackSize.X == (int)Math.Ceiling(window.MinWidth * dpi.DpiScaleX) &&
                limits.MinTrackSize.Y == (int)Math.Ceiling(window.MinHeight * dpi.DpiScaleY), "Native min/max hook discarded the WPF minimum tracking size");
            Check(limits.MinTrackSize.X > 0 && limits.MinTrackSize.Y > 0 && !window.IsVisible, "Tracking regression opened a visible window or permits zero-sized tracking");
            Check(SessionDiagnostics.Snapshot().Contains("[WINDOW] work_pixels=", StringComparison.Ordinal), "Current-monitor DPI/work-area measurements are missing");
        }
        finally { Marshal.FreeHGlobal(pointer); window.ExitApplication(); Pump(); }
    }

    private static void MissionActionsRemainReachable()
    {
        using var f = new Fixture(savedCommunity: true); var window = new CompanionWindow(f.Vm);
        try
        {
            typeof(CompanionViewModel).GetProperty("Section")!.SetValue(f.Vm, "Mission");
            var root = (FrameworkElement)window.Content;
            RenderShell(root, new Size(1280 / 1.75, 680 / 1.75));
            var scroll = (ScrollViewer)window.FindName("MissionActionsScroll");
            Check(scroll.ScrollableHeight > 0 && scroll.ViewportHeight > 0, "Long Mission actions have no bounded vertical scrollbar");
            scroll.ScrollToBottom(); Pump(); root.UpdateLayout();
            // Buttons inside the add-on list belong to that list, which scrolls by itself within its own bounded height.
            static bool InsideList(DependencyObject node) { for (var n = VisualTreeHelper.GetParent(node); n is not null; n = VisualTreeHelper.GetParent(n)) if (n is ListBox) return true; return false; }
            var viewport = VisualDescendants(scroll).OfType<ScrollContentPresenter>().First();
            // The commands sit at the top of the column and the add-on list ends it: both ends must be reachable.
            var list = Descendants(scroll).OfType<ListBox>().Last(box => box.Visibility == Visibility.Visible);
            Within(list, viewport, viewport.RenderSize, "Add-on list at the end of the Mission column");
            scroll.ScrollToTop(); Pump(); root.UpdateLayout();
            var first = Descendants(scroll).OfType<Button>().First(button => button.Visibility == Visibility.Visible && !InsideList(button));
            Within(first, viewport, viewport.RenderSize, "First Mission command");
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }

    private static void OptionsOverflowRemainsBounded()
    {
        using var f = new Fixture(); var view = f.Options();
        foreach (var page in new[] { "General", "Tools", "Diagnostics", "Speech", "WorldData", "MissionUpdate", "Voices" })
        {
            view.SelectPage(page); RenderShell(view, new Size(700, 240));
            var pages = (FrameworkElement)view.FindName("OptionsPages");
            var scroll = (ScrollViewer)pages.Parent;
            Check(scroll.ScrollableHeight > 0 && pages.ActualHeight >= 360 && double.IsFinite(pages.ActualHeight), "Options overflow has no bounded scroll: " + page);
            scroll.ScrollToBottom(); Pump();
            Check(scroll.VerticalOffset > 0, "Options cannot scroll to the bottom: " + page);
        }
        view.SelectPage("Voices"); var tabs = (TabControl)view.FindName("SyntheticTabs");
        tabs.SelectedItem = view.FindName("PiperTab"); RenderShell(view, new Size(700, 240));
        var catalog = Descendants(view).OfType<ListBox>().Single(box => box.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path == "FilteredCatalogVoices");
        Check(catalog.ActualHeight > 0 && catalog.ActualHeight < 360, "Piper catalog lost its finite viewport inside the overflow container: " + catalog.RenderSize);
    }
}
