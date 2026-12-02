using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Services;

internal sealed class WorkerTranscriptReceiver
{
    private readonly StreamWriter input;
    private readonly object sendSync = new();
    private Task sending = Task.CompletedTask;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> barriers = new();
    internal Task Completion { get; }
    internal WorkerTranscriptReceiver(StreamReader output, StreamWriter input, string source)
    {
        this.input = input;
        Completion = ReadAsync(output, source);
    }
    private async Task ReadAsync(StreamReader output, string source)
    {
        var received = false;
        try
        {
            while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var parts = line.Split('|', 5);
                if (parts.Length == 2 && parts[0] == "B")
                { if (barriers.TryRemove(parts[1], out var barrier)) barrier.TrySetResult(); }
                else if (parts.Length == 5 && parts[0] == "L")
                {
                    var bytes = Convert.FromBase64String(parts[4]);
                    if (bytes.Length != int.Parse(parts[3], CultureInfo.InvariantCulture)) throw new InvalidDataException("Incomplete worker diagnostic frame.");
                    SessionDiagnostics.Record(source, Encoding.UTF8.GetString(bytes), parts[2] == "1",
                        new DateTime(long.Parse(parts[1], CultureInfo.InvariantCulture), DateTimeKind.Utc));
                    received = true;
                }
                else throw new InvalidDataException("Invalid worker diagnostic frame.");
            }
            if (!received) throw new IOException("Worker diagnostic transport ended before any history was received.");
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or FormatException or ArgumentException or OverflowException)
        { throw new IOException("Worker diagnostic history could not be received completely.", error); }
        finally
        {
            foreach (var pair in barriers) pair.Value.TrySetException(new IOException("Worker diagnostic transport closed before its barrier."));
        }
    }
    internal async Task CaptureBoundaryAsync()
    {
        if (Completion.IsCompleted) { await Completion.ConfigureAwait(false); return; }
        var id = Guid.NewGuid().ToString("N");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        barriers[id] = done;
        try
        {
            Task sent;
            lock (sendSync) { sending = SendAfterAsync(sending, id); sent = sending; }
            await sent.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        finally { barriers.TryRemove(id, out _); }
    }
    private async Task SendAfterAsync(Task previous, string id)
    {
        await previous.ConfigureAwait(false);
        await input.WriteLineAsync(id).ConfigureAwait(false);
        await input.FlushAsync().ConfigureAwait(false);
    }
}
