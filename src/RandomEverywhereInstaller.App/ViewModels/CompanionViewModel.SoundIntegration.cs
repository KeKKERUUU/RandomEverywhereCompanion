using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private SoundXmlIntegrationService? _soundService;
    private Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>> _soundRunner = null!;
    private Func<bool> _soundSimulator = null!;
    private readonly CancellationTokenSource _soundCancellation = new();
    private DispatcherTimer? _soundTimer;
    private Task? _soundTask;
    private DateTime _soundNextCheck;
    private DateTime _soundRecoveryRetryAt;   // a recovery that failed is not retried (and shown) every 5 s by the timer: two minutes, or a click on Retry
    private bool _soundExitPending, _soundAccepted, _soundDeclined;
    private string _soundNotice = "", _soundDetails = "", _soundLastSummary = "";
    public string SoundIntegrationNotice => _soundNotice.Length > 0 ? T(_soundNotice) : string.Empty;
    public string SoundIntegrationDetails => _soundDetails;
    // "Working" is progress, not a warning: it shows in the status line and the bar, never as the Notices button.
    public bool HasSoundIntegrationNotice => _soundNotice.Length > 0 && _soundNotice != WorkingNotice;
    private const string WorkingNotice = "C.SoundIntegration.Working";
    public ICommand RetrySoundIntegrationCommand { get; private set; } = null!;

    private void InitializeSoundIntegration(Func<string, string, CancellationToken, Task<SoundXmlIntegrationResult>>? runner, Func<bool>? simulatorRunning)
    {
        if (runner is null) { _soundService = new(); _soundRunner = (community, data, token) => _soundService.RunAsync(community, data, _soundAccepted, token); }
        else _soundRunner = runner;
        _soundSimulator = simulatorRunning ?? SoundXmlIntegrationService.IsSimulatorRunning;
        RetrySoundIntegrationCommand = new AsyncRelayCommand(() => CheckSoundIntegrationAsync(true), () => !IsBusy);
        _soundTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            async (_, _) => await CheckSoundIntegrationAsync(), Dispatcher.CurrentDispatcher);
        _soundTimer.Stop();
    }

    public bool UpdateAutoCheck
    {
        get => _settings.UpdateAutoCheck;
        set { if (value == _settings.UpdateAutoCheck) return; _settings.UpdateAutoCheck = value; _store.Save(_settings); OnPropertyChanged(nameof(UpdateAutoCheck)); }
    }

    public bool SoundAutoCheck
    {
        get => _settings.SoundAutoCheck;
        set { if (value == _settings.SoundAutoCheck) return; _settings.SoundAutoCheck = value; _store.Save(_settings); OnPropertyChanged(nameof(SoundAutoCheck)); }
    }

    private void RequestSoundAwareExit()
    {
        // Disabling future checks does not waive recovery of an interrupted operation.
        try
        {
            if (!_settings.SoundAutoCheck && !SoundXmlIntegrationService.HasPendingRecovery(DataStoragePath) &&
                !BasepackSoundUpdateService.HasPendingRecovery(DataStoragePath) && !HasPendingStorageTransactions()) { ExitRequested?.Invoke(); return; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _soundExitPending = true;
            SetSoundNotice("C.SoundIntegration.Pending", error.Message);
            return;
        }
        _soundExitPending = true;
        _soundNextCheck = DateTime.MinValue;
        _soundTimer?.Start();
        _ = CheckSoundIntegrationAsync(true);
    }

    /// <summary>The installer finished copying voice packs: offer the sound.xml entries now, while its window is still open.</summary>
    internal Task RunSoundIntegrationBeforeCompletionAsync(string communityPath)
        => Directory.Exists(communityPath) ? CheckSoundIntegrationAsync(true) : Task.CompletedTask;

    internal Task CheckSoundIntegrationAsync(bool force = false)
    {
        if (_disposed || IsBusy || _soundTask is { IsCompleted: false } || !Directory.Exists(CommunityPath)) return Task.CompletedTask;
        bool xmlRecovery, recovery;
        try
        {
            xmlRecovery = SoundXmlIntegrationService.HasPendingRecovery(DataStoragePath);
            recovery = BasepackSoundUpdateService.HasPendingRecovery(DataStoragePath) || xmlRecovery || HasPendingStorageTransactions();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { SetSoundNotice("C.SoundIntegration.Pending", error.Message); return Task.CompletedTask; }
        var recoveryDue = recovery && (force || _soundExitPending || DateTime.UtcNow >= _soundRecoveryRetryAt);
        if (!force && !recoveryDue && (!HasEntered || !_soundExitPending && (!_settings.SoundAutoCheck || DateTime.UtcNow < _soundNextCheck))) return Task.CompletedTask;
        if (!force && _soundSimulator())
        {
            if (recovery) SetSoundNotice("C.SoundIntegration.Deferred", _soundDetails);
            return Task.CompletedTask;
        }
        return _soundTask = RunSoundIntegrationAsync(force || _soundExitPending || recoveryDue,
            xmlRecovery || _settings.SoundAutoCheck || force && !_soundExitPending);
    }

    private async Task<bool> RecoverBasepackSoundsAsync(CancellationToken token)
    {
        if (!BasepackSoundUpdateService.HasPendingRecovery(DataStoragePath)) return true;
        if (_soundSimulator())
        {
            SetSoundNotice("C.SoundIntegration.Deferred", _soundDetails);
            return false;
        }
        await Task.Run(() => BasepackSoundUpdateService.RecoverPending(CommunityPath, DataStoragePath, _soundSimulator), token).ConfigureAwait(true);
        if (!BasepackSoundUpdateService.HasPendingRecovery(DataStoragePath)) return true;
        SetSoundNotice("C.SoundIntegration.Pending", _soundDetails);
        return false;
    }

    private bool HasPendingStorageTransactions() => _engine.HasPendingTransactionsFor(CommunityPath) ||
        MapTilePatchService.HasPendingRecovery(Path.Combine(DataStoragePath, "Backups", "Maps")) ||
        RandomEverywhereInstaller.Infrastructure.WorldData.WorldDataService.HasPendingRecovery(Path.Combine(StoragePath, "WorldData"));

    private async Task<bool> RecoverStorageTransactionsAsync(CancellationToken token)
    {
        if (!HasPendingStorageTransactions()) return true;
        if (_soundSimulator()) { SetSoundNotice("C.SoundIntegration.Deferred", _soundDetails); return false; }
        await Task.Run(() =>
        {
            if (_engine.HasPendingTransactionsFor(CommunityPath)) _engine.RecoverPendingPackages(CommunityPath);
            if (MapTilePatchService.HasPendingRecovery(Path.Combine(DataStoragePath, "Backups", "Maps")))
                MapTilePatchService.RecoverPending(CommunityPath, Path.Combine(DataStoragePath, "Backups", "Maps"), _soundSimulator);
            if (RandomEverywhereInstaller.Infrastructure.WorldData.WorldDataService.HasPendingRecovery(Path.Combine(StoragePath, "WorldData")))
                WorldService.RecoverPending(CommunityPath);
        }, token).ConfigureAwait(true);
        return !HasPendingStorageTransactions();
    }

    private async Task RunSoundIntegrationAsync(bool visible, bool runXml)
    {
        // Optional periodic scans are silent reads. Mandatory recovery, Retry and exit checks
        // show progress and hold the application busy while recovering or changing files.
        var busy = visible;
        var exitAfterwards = false; // issue 121: the exit is requested after the busy state is released, or the window refuses to close
        if (visible)
        {
            IsBusy = true; _soundDeclined = false; SetSoundNotice(WorkingNotice, "");
            Status = T(WorkingNotice); StatusColor = "#72BEFF";
        }
        try
        {
            if (!await RecoverStorageTransactionsAsync(_soundCancellation.Token).ConfigureAwait(true)) return;
            if (!await RecoverBasepackSoundsAsync(_soundCancellation.Token).ConfigureAwait(true)) return;
            var result = runXml
                ? await _soundRunner(CommunityPath, DataStoragePath, _soundCancellation.Token).ConfigureAwait(true)
                : new SoundXmlIntegrationResult(SoundXmlIntegrationState.Ready, 0, 0, []);
            // The XML is only touched after the user agreed; declining leaves a notice with a button to decide later, and the periodic check does not ask again.
            if (result.State == SoundXmlIntegrationState.Offered && !_disposed && !_soundDeclined && (busy || !IsBusy))
            {
                if (_dialogs.Confirm(T("C.SoundIntegration.Title"), T("C.SoundIntegration.Ask")))
                {
                    if (!busy) { IsBusy = true; busy = true; }
                    _soundAccepted = true;
                    try { result = await _soundRunner(CommunityPath, DataStoragePath, _soundCancellation.Token).ConfigureAwait(true); }
                    finally { _soundAccepted = false; }
                }
                else _soundDeclined = true;
            }
            if (_disposed) return;
            _soundNextCheck = DateTime.UtcNow.AddMinutes(2);
            var detail = string.Join(Environment.NewLine, result.Messages);
            if (result.BackupDirectory is not null) detail += Environment.NewLine + result.BackupDirectory;
            SetSoundNotice(result.State is SoundXmlIntegrationState.Ready or SoundXmlIntegrationState.Applied ? "" :
                result.State switch { SoundXmlIntegrationState.Deferred => "C.SoundIntegration.Deferred", SoundXmlIntegrationState.Offered => "C.SoundIntegration.Offer", _ => "C.SoundIntegration.Pending" }, detail);
            if (result.State == SoundXmlIntegrationState.Applied)
            {
                _soundLastSummary = detail;
                // Folder paths stay out of the first message; "Show paths" opens them in a second one, where they can be copied.
                var lines = _soundLastSummary.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                var pathLines = lines.Where(line => line.Contains(":\\", StringComparison.Ordinal)).ToArray();
                var plain = string.Join(Environment.NewLine, lines.Except(pathLines));
                var message = T("C.SoundIntegration.Done") + (plain.Length > 0 ? Environment.NewLine + Environment.NewLine + plain : string.Empty);
                if (pathLines.Length == 0) _dialogs.ShowInformation(T("C.SoundIntegration.Title"), message);
                else if (!_dialogs.Confirm(T("C.SoundIntegration.Title"), message, T("C.Pool.Ok"), T("C.Wizard.ShowPaths")))
                    _dialogs.ShowInformation(T("C.SoundIntegration.Title"), string.Join(Environment.NewLine, pathLines));
            }
            if (_soundExitPending && !result.BlocksAutomaticExit && result.State != SoundXmlIntegrationState.Deferred && !_soundSimulator() &&
                !BasepackSoundUpdateService.HasPendingRecovery(DataStoragePath) && !HasPendingStorageTransactions())
            {
                _soundExitPending = false;
                exitAfterwards = true;
            }
        }
        catch (OperationCanceledException) when (_soundCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            _soundNextCheck = DateTime.UtcNow.AddMinutes(2);
            _soundRecoveryRetryAt = DateTime.UtcNow.AddMinutes(2);
            SetSoundNotice("C.SoundIntegration.Pending", error.ToString());
        }
        finally
        {
            if (busy) IsBusy = false;
            if (Status == T(WorkingNotice)) { Status = T("C.Status.Done"); StatusColor = "#38D985"; }
        }
        if (exitAfterwards && !_disposed)
        {
            ExitRequested?.Invoke();
            // A close refused because work is running again must not lose the exit the user asked for.
            if (IsBusy && !_disposed) _soundExitPending = true;
        }
    }

    private void SetSoundNotice(string notice, string details)
    {
        if (_soundNotice == notice && _soundDetails == details) return;
        _soundNotice = notice; _soundDetails = details;
        OnPropertiesChanged(nameof(SoundIntegrationNotice), nameof(SoundIntegrationDetails), nameof(HasSoundIntegrationNotice));
        RaiseNoticesChanged();
    }
}
