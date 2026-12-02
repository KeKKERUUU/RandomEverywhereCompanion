using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed record RecoveredDiagnosticRow(RecoveredDiagnostic Snapshot, string Title);

public sealed partial class CompanionViewModel
{
    private DiagnosticRecovery? _diagnosticRecovery;
    private Task<RecoveredDiagnostic[]>? _recoveryRead;
    private DispatcherTimer? _recoveryStatusTimer;
    private bool _readingRecovery;
    private string _recoveryReadError = "";
    private string _workerRecoveryError = "";
    private RecoveredDiagnosticRow? _recoveredDiagnostic;
    public ObservableCollection<RecoveredDiagnosticRow> RecoveredDiagnostics { get; } = [];
    public bool HasDiagnosticRecovery => _diagnosticRecovery is not null;
    public string AutomaticErrorStatus => SessionDiagnostics.Transcript.LastError is { Length: > 0 } error
        ? T("C.ErrorReports.Failed", error, SessionDiagnostics.Transcript.LastPath)
        : SessionDiagnostics.Transcript.IsPending ? T("C.ErrorReports.Pending")
        : SessionDiagnostics.Transcript.LastPath is { Length: > 0 } path ? T(SessionDiagnostics.Transcript.LastPathIsFromEarlierSession ? "C.ErrorReports.Earlier" : "C.ErrorReports.Saved", path)
        : T("C.ErrorReports.Ready", DiagnosticTranscript.DefaultRoot);
    public string RecoveryPolicyText => T("C.Recovery.Policy", DiagnosticRecovery.CadenceSeconds, DiagnosticRecovery.MaximumSessionBytes / 1048576, DiagnosticRecovery.MaximumSessions);
    public string RecoveryStatus => _recoveryReadError.Length > 0 ? _recoveryReadError : _diagnosticRecovery?.LastError is { Length: > 0 } error ? T("C.Recovery.Error", error) :
        _workerRecoveryError.Length > 0 ? T("C.Recovery.Error", T("C.Recovery.Worker") + ": " + _workerRecoveryError) : T("C.Recovery.Ready");
    public RecoveredDiagnosticRow? SelectedRecoveredDiagnostic
    {
        get => _recoveredDiagnostic;
        set { if (SetProperty(ref _recoveredDiagnostic, value)) { OnPropertyChanged(nameof(RecoveredDiagnosticText)); RefreshCommands(); } }
    }
    public string RecoveredDiagnosticText => SelectedRecoveredDiagnostic is { Snapshot: { } record }
        ? record.Error.Length > 0 ? T("C.Recovery.Invalid") :
            $"[Recovered / {record.Source} / {record.SessionId:N} / {record.CapturedUtc.ToString("O", CultureInfo.InvariantCulture)}]\n{record.Text}"
        : T("C.Recovery.Select");
    public ICommand OpenRecoveredDiagnosticsCommand { get; private set; } = null!;
    public ICommand RefreshRecoveredDiagnosticsCommand { get; private set; } = null!;
    public ICommand ExportRecoveredDiagnosticsCommand { get; private set; } = null!;
    public ICommand DeleteRecoveredDiagnosticsCommand { get; private set; } = null!;

    private void InitializeDiagnosticRecovery()
    {
        OpenRecoveredDiagnosticsCommand = new AsyncRelayCommand(() => ShowOptionsAsync("Recovery"), () => !IsBusy && HasDiagnosticRecovery);
        RefreshRecoveredDiagnosticsCommand = new AsyncRelayCommand(RefreshRecoveredDiagnosticsAsync, () => HasDiagnosticRecovery && !_readingRecovery);
        ExportRecoveredDiagnosticsCommand = new RelayCommand(() => ExportRecoveredDiagnosticsTo(DiagnosticLogExport.ChooseDestination(T("C.Recovery.Export"))),
            () => SelectedRecoveredDiagnostic is { Snapshot.Error.Length: 0 });
        DeleteRecoveredDiagnosticsCommand = new AsyncRelayCommand(DeleteRecoveredDiagnosticsAsync, () => !_readingRecovery && SelectedRecoveredDiagnostic is not null);
    }

    internal void ApplyRecoveryStatus(string error)
    {
        if (_workerRecoveryError == error) return;
        _workerRecoveryError = error; OnPropertyChanged(nameof(RecoveryStatus));
    }

    internal void ConfigureDiagnosticRecovery(string root)
    {
        if (_diagnosticRecovery is not null) throw new InvalidOperationException("Diagnostic recovery is already configured.");
        _diagnosticRecovery = new DiagnosticRecovery(root, RandomEverywhereInstaller.Diagnostics.DiagnosticSource.Host, () =>
            "[Host]\n" + DiagnosticRecovery.Tail(SessionDiagnostics.Snapshot(), 30000) +
            "\n[Installer]\n" + DiagnosticRecovery.Tail(_engine.DiagnosticTextSnapshot, 30000));
        _recoveryStatusTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            (_, _) => { OnPropertyChanged(nameof(RecoveryStatus)); OnPropertyChanged(nameof(AutomaticErrorStatus)); }, Dispatcher.CurrentDispatcher);
        OnPropertiesChanged(nameof(HasDiagnosticRecovery), nameof(RecoveryStatus)); RefreshCommands();
        _ = DiscoverThenStartRecoveryAsync();
    }

    private async Task DiscoverThenStartRecoveryAsync()
    {
        await RefreshRecoveredDiagnosticsAsync().ConfigureAwait(true);
        if (!_disposed) _diagnosticRecovery?.Start();
    }

    internal async Task RefreshRecoveredDiagnosticsAsync()
    {
        if (_diagnosticRecovery is null || _readingRecovery || _disposed) return;
        _readingRecovery = true; RefreshCommands();
        try
        {
            var root = _diagnosticRecovery.Root;
            _recoveryRead = Task.Run(() => DiagnosticRecovery.ReadAll(root));
            var snapshots = await _recoveryRead.ConfigureAwait(true);
            if (_disposed) return;
            var selected = SelectedRecoveredDiagnostic?.Snapshot.SessionId;
            RecoveredDiagnostics.Clear();
            foreach (var snapshot in snapshots) RecoveredDiagnostics.Add(RecoveryRow(snapshot));
            SelectedRecoveredDiagnostic = RecoveredDiagnostics.FirstOrDefault(row => row.Snapshot.SessionId == selected) ?? RecoveredDiagnostics.FirstOrDefault();
            _recoveryReadError = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { if (!_disposed) _recoveryReadError = T("C.Recovery.Error", error.Message); }
        finally { _readingRecovery = false; if (!_disposed) { OnPropertyChanged(nameof(RecoveryStatus)); RefreshCommands(); } }
    }

    private RecoveredDiagnosticRow RecoveryRow(RecoveredDiagnostic record) => new(record,
        T("C.Recovery.Session", record.CapturedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            T(record.Source == RandomEverywhereInstaller.Diagnostics.DiagnosticSource.Host ? "C.Recovery.Host" : "C.Recovery.Worker"), record.SessionId.ToString("N")[..8]));

    private void RefreshRecoveryPresentation()
    {
        var selected = SelectedRecoveredDiagnostic?.Snapshot.SessionId;
        var snapshots = RecoveredDiagnostics.Select(row => row.Snapshot).ToArray(); RecoveredDiagnostics.Clear();
        foreach (var record in snapshots) RecoveredDiagnostics.Add(RecoveryRow(record));
        SelectedRecoveredDiagnostic = RecoveredDiagnostics.FirstOrDefault(row => row.Snapshot.SessionId == selected);
        OnPropertiesChanged(nameof(RecoveredDiagnosticText), nameof(RecoveryPolicyText), nameof(RecoveryStatus));
        OnPropertyChanged(nameof(AutomaticErrorStatus));
    }

    internal bool ExportRecoveredDiagnosticsTo(string? path) => SelectedRecoveredDiagnostic is { Snapshot.Error.Length: 0 }
        && DiagnosticLogExport.SaveSnapshot(path, RecoveredDiagnosticText);

    private async Task DeleteRecoveredDiagnosticsAsync()
    {
        if (_diagnosticRecovery is null || SelectedRecoveredDiagnostic is not { } row ||
            !_dialogs.Confirm(T("C.Recovery.Title"), T("C.Recovery.DeleteConfirm", row.Title))) return;
        var root = _diagnosticRecovery.Root; var id = row.Snapshot.SessionId;
        try
        {
            var deleted = await Task.Run(() => DiagnosticRecovery.Delete(root, id)).ConfigureAwait(true);
            if (_disposed) return;
            await RefreshRecoveredDiagnosticsAsync().ConfigureAwait(true);
            if (!deleted) { _recoveryReadError = T("C.Recovery.DeleteBlocked"); OnPropertyChanged(nameof(RecoveryStatus)); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _recoveryReadError = T("C.Recovery.Error", error.Message); OnPropertyChanged(nameof(RecoveryStatus)); }
    }
}
