using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Storage;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.Services;

public sealed record RuntimeProgress(double Percent, string Message);

/// <summary>The runtime did not answer in time and was stopped. It is an IOException so every caller that already handles a lost runtime handles it, instead of ending the application.</summary>
public sealed class RuntimeTimeoutException(string message) : IOException(message);

/// <summary>Starts the embedded voice worker lazily and serializes IPC requests.</summary>
public sealed class CompanionRuntimeClient(string storagePath, string? backupPath = null, string? diagnosticRecoveryRoot = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _requests = new(1, 1); // the lane of every request that is not a speech one
    private Process? _process;
    private OwnedProcessGroup? _workerGroup;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private WorkerTranscriptReceiver? _diagnostics;
    private Guid _diagnosticPeer;
    internal static TimeSpan ReplyTimeout { get; set; } = TimeSpan.FromSeconds(60);
    private static readonly HashSet<string> LongCommands = new(StringComparer.Ordinal)
    {
        "speech-model-install", "install-voice", "profile-install", "import-pack", "catalog", "scan", "cache-purge", "cache-prune", "recorded-reload",
        "recorded-preview", "test", "test-voice", "test-actor", "variant-save", "configure", "start", "shutdown"
    };
    // Issue 149 C03: the requests are served one at a time, so a speech request that hangs also holds back the state poll that carries the log and the
    // mission snapshot. The quick speech commands therefore get a short deadline; the ones that record audio or download keep the ordinary one.
    internal static TimeSpan QuickReplyTimeout { get; set; } = TimeSpan.FromSeconds(15);
    private static readonly HashSet<string> QuickCommands = new(StringComparer.Ordinal)
    {
        "speech-state", "speech-ptt", "speech-binding", "speech-mic", "speech-capabilities", "speech-bridge-capabilities", "speech-mic-monitor"
    };
        // The speech requests that only read state are served by the main lane, so they never queue behind a recognizer that is starting.
    internal static bool IsSpeechLane(string command) => command.StartsWith("speech-", StringComparison.Ordinal) && !SpeechReads.Contains(command);
    internal static readonly HashSet<string> SpeechReads = new(StringComparer.Ordinal)
    {
        "speech-state", "speech-capabilities", "speech-bridge-capabilities", "speech-models", "speech-phrases", "speech-calibration-status", "speech-training-status"
    };
    internal static TimeSpan LimitFor(string command) => LongCommands.Contains(command) ? TimeSpan.FromMinutes(30) : QuickCommands.Contains(command) ? QuickReplyTimeout : ReplyTimeout;
    public bool IsStarted => _process is { HasExited: false } && _pipe?.IsConnected == true;

    // The speech requests and all the others are served by two lanes of the worker, each in order, so the host keeps one request at a time per lane
    // and matches every answer to its request by Id (issue 149 C03).
    private readonly SemaphoreSlim _speechLane = new(1, 1);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Pending> _pending = new();
    private int _nextId;
    private int _generation;

    private sealed class Pending(IProgress<RuntimeProgress>? progress, Action restartDeadline)
    {
        public readonly TaskCompletionSource<JsonElement> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(RuntimeProgress value) { progress?.Report(value); restartDeadline(); }
    }

    public async Task<JsonElement> RequestAsync(string command, object? payload = null, IProgress<RuntimeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var lane = IsSpeechLane(command) ? _speechLane : _requests;
        await lane.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Issue 149 C01: a request that never answers must not hold the window on a progress bar for half an hour. Ordinary commands have a short
        // deadline (restarted by every progress report); the ones that download, install or synthesize keep the long one.
        var limit = LimitFor(command);
        timeout.CancelAfter(limit);
        var generation = _generation;
        try
        {
            await EnsureStartedAsync(timeout.Token).ConfigureAwait(false);
            generation = _generation;
            var id = Interlocked.Increment(ref _nextId);
            var pending = new Pending(progress, () => { try { timeout.CancelAfter(limit); } catch (ObjectDisposedException) { } });
            _pending[id] = pending;
            try
            {
                var writer = _writer ?? throw new IOException("The voice runtime is not connected.");
                await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                try { await writer.WriteLineAsync(JsonSerializer.Serialize(new { Id = id, Command = command, Payload = payload }).AsMemory(), timeout.Token).ConfigureAwait(false); }
                finally { _writeLock.Release(); }
                using var registration = timeout.Token.Register(() => pending.Result.TrySetCanceled(timeout.Token));
                return await pending.Result.Task.ConfigureAwait(false);
            }
            finally { _pending.TryRemove(id, out _); }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            TerminateWorker(generation);
            throw new RuntimeTimeoutException($"The voice runtime did not answer \"{command}\" in {(int)limit.TotalSeconds} s and was stopped; the next request starts it again.");
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            TerminateWorker(generation);
            throw;
        }
        finally { lane.Release(); }
    }

    private async Task ReadAnswersAsync(StreamReader reader)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false) ?? throw new IOException("The voice runtime disconnected.");
                using var response = JsonDocument.Parse(line);
                var root = response.RootElement;
                if (!root.TryGetProperty("Id", out var idElement) || !_pending.TryGetValue(idElement.GetInt32(), out var pending)) continue;
                if (root.GetProperty("Type").GetString() == "progress")
                {
                    pending.Report(new RuntimeProgress(root.GetProperty("Percent").GetDouble(), root.GetProperty("Message").GetString() ?? string.Empty));
                    continue;
                }
                if (!root.GetProperty("Success").GetBoolean()) pending.Result.TrySetException(new InvalidOperationException(root.GetProperty("Error").GetString()));
                else pending.Result.TrySetResult(root.GetProperty("Data").Clone());
            }
        }
        catch (Exception exception) when (ReferenceEquals(_reader, reader))
        {
            var failure = exception as IOException ?? new IOException("The voice runtime connection failed.", exception);
            foreach (var pending in _pending.Values) pending.Result.TrySetException(failure);
        }
        catch (Exception) { }
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (IsStarted) return;
        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { if (!IsStarted) await StartWorkerAsync(cancellationToken).ConfigureAwait(false); }
        finally { _startLock.Release(); }
    }

    private async Task StartWorkerAsync(CancellationToken cancellationToken)
    {
        TerminateWorker();
        var executable = await StartupPhase.RunAsync("runtime/preparation", () =>
        {
            CompanionStoragePaths.PreflightDownloads(storagePath);
            return ExtractRuntime();
        }, cancellationToken).ConfigureAwait(false);
        var pipeName = "RECompanion-" + Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        info.Environment["RE_DIAGNOSTIC_TRANSPORT"] = "1";
        info.Environment["RE_ERROR_REPORT_ROOT"] = diagnosticRecoveryRoot is not null
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(diagnosticRecoveryRoot))!, "ErrorReports")
            : Path.Combine(storagePath, "DiagnosticErrorReports");
        info.ArgumentList.Add(pipeName);
        info.ArgumentList.Add(storagePath);
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(backupPath) || diagnosticRecoveryRoot is not null) info.ArgumentList.Add(backupPath ?? "");
        if (diagnosticRecoveryRoot is not null) info.ArgumentList.Add(diagnosticRecoveryRoot);
        _workerGroup = new OwnedProcessGroup();
        try
        {
            _process = Process.Start(info) ?? throw new IOException("The voice runtime could not start.");
            _diagnostics = new WorkerTranscriptReceiver(_process.StandardError, _process.StandardInput, "Worker/" + _process.Id);
            _diagnosticPeer = DiagnosticPeers.Add(_diagnostics.CaptureBoundaryAsync);
            _workerGroup.Add(_process);
        }
        catch { TerminateWorker(); throw; }
        _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await _pipe.ConnectAsync(20000, cancellationToken).ConfigureAwait(false);
        _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
        _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };
        _ = ReadAnswersAsync(_reader);
    }

    private string ExtractRuntime()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var installedManifest = assembly.GetManifestResourceStream("InstalledCompanionPayload.sha256");
        if (installedManifest is not null)
        {
            using var manifest = new StreamReader(installedManifest);
            return InstalledRuntimePayload.Resolve(AppContext.BaseDirectory, manifest);
        }
        const string prefix = "CompanionPayload.";
        var directory = CompanionStoragePaths.ManagedPath(storagePath, Path.Combine("Runtime", AppEdition.Version));
        Directory.CreateDirectory(directory);
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var fileName = name[prefix.Length..];
            if (Path.GetFileName(fileName) != fileName) throw new InvalidDataException("Invalid embedded runtime path.");
            var destination = CompanionStoragePaths.ManagedPath(directory, fileName);
            using var source = assembly.GetManifestResourceStream(name)!;
            var hash = SHA256.HashData(source);
            if (File.Exists(destination))
            {
                using var existing = File.OpenRead(destination);
                if (CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(existing))) continue;
            }
            source.Position = 0;
            var temporary = CompanionStoragePaths.ManagedPath(directory, fileName + ".new");
            using (var output = File.Create(temporary)) source.CopyTo(output);
            File.Move(temporary, destination, overwrite: true);
        }
        var result = Path.Combine(directory, "CompanionRuntime.exe");
        if (!File.Exists(result)) throw new FileNotFoundException("The embedded voice runtime is missing.", result);
        return result;
    }

    /// <summary>Issue 149 C02: the user gives up on a request that does not answer; the worker is stopped (a pending request fails) and the next request starts it again with the same settings.</summary>
    public void Abort() => TerminateWorker();

    /// <summary>Stops the worker the failed request was talking to; a request of an older worker never stops a newer one.</summary>
    private void TerminateWorker(int generation)
    {
        if (generation == _generation) TerminateWorker();
    }

    private void TerminateWorker()
    {
        Interlocked.Increment(ref _generation);
        foreach (var pending in _pending.Values) pending.Result.TrySetException(new IOException("The voice runtime was stopped."));
        var diagnostics = _diagnostics; _diagnostics = null;
        if (diagnostics is not null)
        {
            // Keep the exited worker's drain registered until EOF; old worker history stays in host RAM.
            var peer = _diagnosticPeer;
            _ = diagnostics.Completion.ContinueWith(task =>
            {
                DiagnosticPeers.Remove(peer);
                if (task.Exception is { } failure)
                {
                    DiagnosticPeers.Incomplete(failure);
                    RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(failure, "Worker/transport");
                }
            }, TaskScheduler.Default);
        }
        _workerGroup?.Dispose(); _workerGroup = null;
        _reader?.Dispose(); _writer?.Dispose(); _pipe?.Dispose();
        _reader = null; _writer = null; _pipe = null;
        if (_process is not null)
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            _process.Dispose(); _process = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (IsStarted)
        {
            try
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _ = await RequestAsync("shutdown", cancellationToken: cancellation.Token).ConfigureAwait(false);
                if (_process is not null) await _process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
                if (_diagnostics is not null) await _diagnostics.Completion.WaitAsync(cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
        }
        TerminateWorker(); _requests.Dispose(); _speechLane.Dispose(); _startLock.Dispose(); _writeLock.Dispose();
    }
}
