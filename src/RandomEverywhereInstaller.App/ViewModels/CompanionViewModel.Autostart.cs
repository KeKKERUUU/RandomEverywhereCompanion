using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    public ObservableCollection<SimulatorStartupTarget> StartupTargets { get; } = [];
    private SimulatorStartupTarget? _startupTarget;
    private bool _startupEnabled;
    private string _startupError = "";
    public SimulatorStartupTarget? StartupTarget
    {
        get => _startupTarget;
        set { if (SetProperty(ref _startupTarget, value)) ReadStartupState(); }
    }
    public bool StartupOn => _startupEnabled;
    public string StartupAction => T(_startupEnabled ? "C.Startup.Disable" : "C.Startup.Enable");
    public string StartupStatus => _startupError.Length > 0 ? _startupError
        : StartupTarget is null ? T(StartupTargets.Count == 0 ? "C.Startup.NotFound" : "C.Startup.NoProfile") : T(_startupEnabled ? "C.Startup.On" : "C.Startup.Off");
    public ICommand ToggleStartupCommand { get; private set; } = null!;
    public ICommand BrowseStartupProfileCommand { get; private set; } = null!;
    public ICommand RefreshStartupProfilesCommand { get; private set; } = null!;
    private void InitializeAutostart()
    {
        ToggleStartupCommand = new AsyncRelayCommand(ToggleStartupAsync, () => !IsBusy && StartupTarget is not null && _startupError.Length == 0);
        BrowseStartupProfileCommand = new AsyncRelayCommand(() => ExecuteAsync(() =>
        {
            var picker = new OpenFileDialog { Filter = "MSFS profile (UserCfg.opt)|UserCfg.opt", Title = T("C.Startup.Browse"), InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) };
            if (picker.ShowDialog() == true) SelectStartupProfile(picker.FileName);
            return Task.CompletedTask;
        }), () => !IsBusy);
        RefreshStartupProfilesCommand = new RelayCommand(RefreshStartupTargets, () => !IsBusy);
    }
    internal void SelectStartupProfile(string file)
    {
        if (!Path.GetFileName(file).Equals("UserCfg.opt", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
            throw new IOException(T("C.Startup.NotFound"));
        var target = SimulatorAutostartService.ResolveProfile(SimulatorName + " — " + T("C.Startup.Manual"), Path.GetDirectoryName(Path.GetFullPath(file))!);
        _ = SimulatorAutostartService.IsEnabled(target); // Validate before saving; never edits EXE.xml.
        _settings.StartupProfileFolders ??= [];
        _settings.StartupProfileFolders[_settings.Simulator.ToString()] = target.Folder;
        _store.Save(_settings);
        RefreshStartupTargets();
        StartupTarget = StartupTargets.First(t => t.Folder.Equals(target.Folder, StringComparison.OrdinalIgnoreCase));
    }
    private void RefreshStartupTargets()
    {
        var previous = StartupTarget?.Folder;
        StartupTargets.Clear();
        // Both simulators are listed, so a PC with MSFS 2020 and 2024 can start the app with either one (or both: enable each profile).
        foreach (var simulator in new[] { _settings.Simulator, _settings.Simulator == RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020 ? RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024 : RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020 })
            foreach (var target in SimulatorAutostartService.Discover(simulator))
                if (!StartupTargets.Any(known => known.Folder.Equals(target.Folder, StringComparison.OrdinalIgnoreCase))) StartupTargets.Add(target);
        if (_settings.StartupProfileFolders is not null && _settings.StartupProfileFolders.TryGetValue(_settings.Simulator.ToString(), out var manual) &&
            !string.IsNullOrWhiteSpace(manual) && File.Exists(Path.Combine(manual, "UserCfg.opt")))
        {
            try
            {
                var target = SimulatorAutostartService.ResolveProfile(SimulatorName + " — " + T("C.Startup.Manual"), manual);
                if (!StartupTargets.Any(t => t.Folder.Equals(target.Folder, StringComparison.OrdinalIgnoreCase))) StartupTargets.Add(target);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { /* Invalid saved profiles can be selected again explicitly. */ }
        }
        StartupTarget = StartupTargets.FirstOrDefault(t => t.Folder == previous) ?? (StartupTargets.Count == 1 ? StartupTargets[0] : null);
        ReadStartupState();
    }
    private void ReadStartupState()
    {
        _startupError = ""; _startupEnabled = false;
        try { if (StartupTarget is not null) _startupEnabled = SimulatorAutostartService.IsEnabled(StartupTarget); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException) { _startupError = error.Message; }
        OnPropertiesChanged(nameof(StartupAction), nameof(StartupOn), nameof(StartupStatus));
        RefreshCommands();
    }
    private Task ToggleStartupAsync() => ExecuteAsync(() =>
    {
        var target = StartupTarget ?? throw new InvalidOperationException(T("C.Startup.NoProfile"));
        var enabled = !SimulatorAutostartService.IsEnabled(target);
        var executable = Environment.ProcessPath ?? throw new IOException("Application path unavailable.");
        if (!_dialogs.Confirm(T("C.Startup.Title"), T(enabled ? "C.Startup.EnableConfirm" : "C.Startup.DisableConfirm", target.FilePath, executable)))
            return Task.CompletedTask;
        string? backup;
        try { backup = SimulatorAutostartService.SetEnabled(target, executable, enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException)
        { throw new IOException(T("C.Startup.Failed", target.FilePath, error.Message), error); }
        ReadStartupState();
        Status = StartupStatus;
        Detail = backup ?? target.FilePath;
        return Task.CompletedTask;
    }, T("C.Startup.Title"));
}
