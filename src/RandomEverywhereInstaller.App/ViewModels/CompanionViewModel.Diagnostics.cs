using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private string? _savedDiagnosticPath;
    private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromMinutes(1);
    private readonly object _logSaveGate = new();
    private DateTime _lastLogSaveUtc = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _logSaveTimer;
    private readonly System.Windows.Threading.Dispatcher _logDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private Action? _errorListener;
    public ICommand SaveLogCommand { get; private set; } = null!;

    // One file per session (rule of 2026-11-22): a new start never overwrites the log of the previous run. The last LogFilesKept are kept.
    private static readonly string SessionStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
    internal const int LogFilesKept = 20;
    private LogSpill? _runtimeSpill, _appSpill;
    private static CompanionViewModel? _current;
    internal string DefaultLogPath => Path.Combine(GetDataDirectory("Logs"), "RandomEverywhereCompanion-" + SessionStamp + ".log");

    /// <summary>Crash path: saves the log of the running session at once, without the dispatcher.</summary>
    internal static void SaveLogForFatalExit() { try { _current?.AutoSaveDiagnostics(true, refreshViews: false); } catch (Exception) { } }

    private void PruneOldLogs()
    {
        try
        {
            var logs = new DirectoryInfo(Path.GetDirectoryName(DefaultLogPath)!);
            if (!logs.Exists) return;
            foreach (var old in logs.GetFiles("RandomEverywhereCompanion-*.log").OrderByDescending(file => file.Name).Skip(LogFilesKept - 1)) { try { old.Delete(); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void InitializeLogAutoSave()
    {
        SaveLogCommand = new RelayCommand(() =>
        {
            var ok = AutoSaveDiagnostics(true) && _savedDiagnosticPath is not null;
            Status = ok ? T("C.Diagnostics.Saved", _savedDiagnosticPath!) : T("C.Diagnostics.SaveFailed");
            StatusColor = ok ? "#38D985" : "#F01B3B";
        });
        _current = this;
        PruneOldLogs();
        _runtimeSpill = new LogSpill(DefaultLogPath + ".runtime.part");
        _appSpill = new LogSpill(DefaultLogPath + ".app.part");
        _runtimeArchive.Spill = lines => _runtimeSpill?.Append(lines);
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Spill = lines => _appSpill?.Append(lines);
        _errorListener = () => _logDispatcher.BeginInvoke(new Action(SaveLogAfterError));
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ErrorRecorded += _errorListener;
    }

    private void StopLogAutoSave()
    {
        if (_errorListener is not null) RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ErrorRecorded -= _errorListener;
        _errorListener = null; _logSaveTimer?.Stop();
        _runtimeArchive.Spill = null;
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Spill = null;
        if (ReferenceEquals(_current, this)) _current = null;
    }

    // After an error the log is saved; a series of errors waits at least a minute between two saves, and the last one is saved when the minute is over.
    private void SaveLogAfterError()
    {
        if (_disposed) return;
        TimeSpan wait;
        lock (_logSaveGate) wait = ErrorLogInterval - (DateTime.UtcNow - _lastLogSaveUtc);
        if (wait <= TimeSpan.Zero) { AutoSaveDiagnostics(false); return; }
        if (_logSaveTimer is { IsEnabled: true }) return;
        _logSaveTimer ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, _logDispatcher);
        _logSaveTimer.Interval = wait + TimeSpan.FromMilliseconds(250);
        _logSaveTimer.Tick -= LogSaveTick; _logSaveTimer.Tick += LogSaveTick;
        _logSaveTimer.Start();
    }
    private void LogSaveTick(object? sender, EventArgs args) { _logSaveTimer?.Stop(); if (!_disposed) AutoSaveDiagnostics(false); }

    /// <summary>Writes the application log to its file (the one chosen by the user, or the default in the data folder) without asking.
    /// Forced saves (button, drag, closing) always write; the others respect the one-minute gap.</summary>
    internal bool AutoSaveDiagnostics(bool force, bool refreshViews = true)
    {
        string path;
        lock (_logSaveGate)
        {
            if (!force && DateTime.UtcNow - _lastLogSaveUtc < ErrorLogInterval) return false;
            // The automatic log has its own file; a copy the user exported to a place of their choosing is never overwritten behind their back.
            // Issue 120: preparing the data folder is part of the same recoverable boundary as writing the file (a vanished disk must not end the application).
            try
            {
                path = DefaultLogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!DiagnosticLogExport.SaveSnapshot(path, BuildDiagnosticContent(), DiagnosticLogExport.MaximumAutoSavedCharacters)) return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
            _lastLogSaveUtc = DateTime.UtcNow;
        }
        _savedDiagnosticPath = Path.GetFullPath(path); // this session only: the remembered export in the settings is untouched
        if (refreshViews && !_disposed && _logDispatcher.CheckAccess()) RefreshWorkFileViews();
        return true;
    }

    private const string MovedNote = "[the lines above were moved from memory to this file when the memory was full]";

    private static string WithEarlierPart(string earlier, string current) =>
        earlier.Length == 0 ? current : earlier + Environment.NewLine + MovedNote + Environment.NewLine + current;

    private string BuildDiagnosticContent() =>
        $"{AppEdition.ProductName} {Version}{Environment.NewLine}{AudioModeName}{Environment.NewLine}" +
        "[Runtime / discovery]" + Environment.NewLine + WithEarlierPart(_runtimeSpill?.ReadAll() ?? "", SavedRuntimeContent) + Environment.NewLine +
        "[Application / installer]" + Environment.NewLine + WithEarlierPart(_appSpill?.ReadAll() ?? "", SessionDiagnostics.Snapshot());

    /// <summary>After the final save at closing the spill files are no longer needed.</summary>
    private void DeleteLogSpills() { _runtimeSpill?.Delete(); _appSpill?.Delete(); }

    /// <summary>Dragging the application log works even when the user never saved it: a fresh copy is written in the temporary folder and offered, without remembering it as the saved log.</summary>
    internal string? CreateAppLogDragCopy()
    {
        try
        {
            var copy = Path.Combine(GetDataDirectory("Temp"), "RandomEverywhereCompanion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".log");
            return DiagnosticLogExport.SaveSnapshot(copy, BuildDiagnosticContent()) ? copy : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal bool SaveDiagnosticsTo(string? path)
    {
        var content = BuildDiagnosticContent();
        if (!DiagnosticLogExport.SaveSnapshot(path, content)) return false;
        _savedDiagnosticPath = Path.GetFullPath(path!);
        RefreshWorkFileViews();
        Status = T("C.Diagnostics.Saved", _savedDiagnosticPath);
        // Persist only the link after a successful explicit export. Never reopen
        // the snapshot for logging or recreate it when it is missing at startup.
        var previous = _settings.SavedDiagnosticLogPath;
        _settings.SavedDiagnosticLogPath = _savedDiagnosticPath;
        try { _store.Save(_settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _settings.SavedDiagnosticLogPath = previous;
            throw new IOException($"The diagnostic log was saved to '{_savedDiagnosticPath}', but its location could not be remembered for the next session: {error.Message}", error);
        }
        return true;
    }

    /// <summary>The whole session of the runtime log (memory only, 2 MB, about eight hours of normal flight): the short tail the worker sends with every snapshot is
    /// appended here by message number, so a saved log covers the flight and not just its last four minutes.</summary>
    private readonly BoundedLogBuffer _runtimeArchive = new(20000, RuntimeArchiveCharacters, 4096);
    internal const int RuntimeArchiveCharacters = 2 * 1024 * 1024;
    private long _archiveSeq = -1;
    private readonly object _archiveGate = new();

    internal void ArchiveRuntimeLog(IReadOnlyList<string> messages, long lastSeq)
    {
        if (lastSeq < 0 || messages.Count == 0) return;
        lock (_archiveGate)
        {
            var first = lastSeq - messages.Count + 1;
            var skip = 0;
            if (_archiveSeq >= 0 && lastSeq == _archiveSeq) return;
            if (_archiveSeq >= 0 && lastSeq < _archiveSeq) _runtimeArchive.Append("[the runtime was restarted: message numbering starts again]");
            else if (_archiveSeq >= 0)
            {
                if (first > _archiveSeq + 1) _runtimeArchive.Append($"[{first - _archiveSeq - 1} messages were produced between two snapshots and are not in this log]");
                else skip = (int)(_archiveSeq + 1 - first);
            }
            for (var i = skip; i < messages.Count; i++) _runtimeArchive.Append(messages[i]);
            _archiveSeq = lastSeq;
        }
    }

    internal string RuntimeArchiveText { get { lock (_archiveGate) return _runtimeArchive.ToString(); } }

    private string SavedRuntimeContent
    {
        get
        {
            var archive = RuntimeArchiveText;
            if (archive.Length == 0) return RawDiagnosticContent;
            return string.Join(Environment.NewLine + Environment.NewLine,
                new[] { RecordedDiagnostics.Length > 0 ? "[WARN] " + BoundedLogBuffer.Sanitize(RecordedDiagnostics, 32768) : string.Empty, archive }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }
    }

    internal void ApplyRuntimeLog(IEnumerable<string> messages)
    {
        var buffer = new BoundedLogBuffer(150, 65536, 4096);
        foreach (var message in messages.TakeLast(150)) buffer.Append(message);
        var text = buffer.ToString();
        if (string.Equals(RuntimeLog, text, StringComparison.Ordinal)) return;
        RuntimeLog = text;
        OnPropertiesChanged(nameof(RuntimeLog), nameof(DiagnosticText));
    }
}
