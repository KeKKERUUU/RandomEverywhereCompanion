#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Diagnostics
{
    public sealed class TranscriptEntry
    {
        public long Sequence { get; }
        public DateTime Utc { get; }
        public string Source { get; }
        public string Text { get; }
        public bool IsError { get; }
        internal TranscriptEntry(long sequence, DateTime utc, string source, string text, bool error)
        { Sequence = sequence; Utc = utc; Source = source; Text = text; IsError = error; }
    }

    /// <summary>Full RAM history, separate from bounded presentation/recovery. Only errors request disk snapshots.</summary>
    public sealed class DiagnosticTranscript
    {
        private sealed class Node(TranscriptEntry entry)
        {
            internal readonly TranscriptEntry Entry = entry;
            internal Node? Next;
        }
        private readonly object sync = new object();
        private Node? first, last;
        private long sequence, requested, completed;
        private bool writing;
        private string? root;
        private Task writer = Task.CompletedTask;
        private string lastPath = "", lastError = "";
        private int lastFromEarlierSession;
        private readonly TaskCompletionSource<bool> finalizing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<string>? fault;
        public Guid SessionId { get; } = Guid.NewGuid();
        public DiagnosticSource Source { get; private set; } = DiagnosticSource.Host;
        public string LastPath => Volatile.Read(ref lastPath);
        /// <summary>True while the last report known is one found on disk from an earlier session, not written by this one.</summary>
        public bool LastPathIsFromEarlierSession => Volatile.Read(ref lastFromEarlierSession) == 1;
        public string LastError => Volatile.Read(ref lastError);
        public bool IsPending { get { lock (sync) return writing; } }
        public bool IsConfigured { get { lock (sync) return root != null; } }
        public long WriteCount { get; private set; }
        public Func<Task>? BeforeCaptureAsync { get; set; }
        // Transport observers only enqueue references. They must never perform IO.
        public Action<TranscriptEntry>? Observer { get; set; }
        public static string DefaultRoot => Path.Combine(CompanionStoragePaths.DefaultDataRoot, "ErrorReports");

        public DiagnosticTranscript(string? root = null, Action<string>? faultInjection = null)
        { this.root = root; fault = faultInjection; }

        public void Configure(string path, DiagnosticSource source = DiagnosticSource.Host)
        {
            if (source != DiagnosticSource.Host && source != DiagnosticSource.Worker) throw new ArgumentOutOfRangeException(nameof(source));
            lock (sync)
            {
                if (root != null && !string.Equals(root, path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Error capture is already configured.");
                root = path;
                Source = source;
                StartWriter();
            }
            _ = Task.Run(() =>
            {
                try
                {
                    var recent = Discover(path, source).LastOrDefault();
                    if (recent != null && Interlocked.CompareExchange(ref lastPath, recent, "") == "") Volatile.Write(ref lastFromEarlierSession, 1);
                }
                catch (Exception error) { Interlocked.CompareExchange(ref lastError, "Error report discovery: " + error.Message, ""); }
            });
        }

        public static string[] Discover(string path, DiagnosticSource? source = null)
        {
            path = CompanionStoragePaths.ValidateRoot(path);
            if (!Directory.Exists(path)) return Array.Empty<string>();
            var found = new List<string>();
            foreach (var file in Directory.EnumerateFiles(path, "*.log"))
            {
                var safe = CompanionStoragePaths.ManagedPath(path, Path.GetFileName(file));
                var digest = CompanionStoragePaths.ManagedPath(path, Path.GetFileName(file) + ".sha256");
                if (!File.Exists(digest) || new FileInfo(digest).Length != 64 || File.ReadAllText(digest) != Hash(safe)) continue;
                using (var input = File.OpenText(safe))
                {
                    if (input.ReadLine() != "RE_ERROR_TRANSCRIPT_V1" || !(input.ReadLine() ?? "").StartsWith("Session: ", StringComparison.Ordinal)) continue;
                    var scope = input.ReadLine();
                    if (source == null || scope == "Scope: " + source) found.Add(safe);
                }
            }
            return found.OrderBy(value => value, StringComparer.Ordinal).ToArray();
        }

        public void Append(string source, string text, bool error = false, DateTime? utc = null)
        {
            lock (sync)
            {
                var node = new Node(new TranscriptEntry(++sequence, utc ?? DateTime.UtcNow, source, text ?? "", error));
                if (last == null) first = node; else last.Next = node;
                last = node;
                try { Observer?.Invoke(node.Entry); }
                catch (Exception failure) { Volatile.Write(ref lastError, "Diagnostic transport: " + failure.Message); }
                if (error) { requested = sequence; StartWriter(); }
            }
        }

        public void AtBoundary(Action action) { lock (sync) action(); }
        public Task FlushAsync() { lock (sync) return writer; }
        public async Task FlushFinalAsync(int milliseconds = 500)
        {
            if (milliseconds < 1 || milliseconds > 500) throw new ArgumentOutOfRangeException(nameof(milliseconds));
            var pending = FlushAsync();
            if (!pending.IsCompleted) finalizing.TrySetResult(true);
            await Task.WhenAny(pending, Task.Delay(milliseconds)).ConfigureAwait(false);
        }

        private void StartWriter()
        {
            if (root == null || requested <= completed || writing) return;
            writing = true;
            writer = Task.Run(SaveRequestedAsync);
        }

        private async Task SaveRequestedAsync()
        {
            // Coalesce bursts without doing serialization or IO on a producer.
            await Task.Delay(25).ConfigureAwait(false);
            while (true)
            {
                string barrierError = "";
                try
                {
                    if (BeforeCaptureAsync != null)
                    {
                        var barrier = BeforeCaptureAsync();
                        await Task.WhenAny(barrier, finalizing.Task).ConfigureAwait(false);
                        if (!barrier.IsCompleted)
                        {
                            barrierError = "Worker history is still pending at shutdown; available history retained.";
                            _ = barrier.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                        }
                        else await barrier.ConfigureAwait(false);
                    }
                }
                catch (Exception error) { barrierError = "Worker transcript barrier failed: " + error.Message; }
                Node? start, end; long target; string destination;
                lock (sync) { start = first; end = last; target = requested; destination = root!; }
                try
                {
                    var path = Save(destination, start, end, barrierError);
                    Volatile.Write(ref lastPath, path);
                    Volatile.Write(ref lastFromEarlierSession, 0);
                    Volatile.Write(ref lastError, barrierError);
                    WriteCount++;
                }
                catch (Exception error)
                {
                    // Never log from this failure path; retain history for the next error/retry.
                    Volatile.Write(ref lastError, error.GetType().Name + ": " + error.Message);
                }
                lock (sync)
                {
                    completed = target;
                    if (requested <= completed) { writing = false; return; }
                }
            }
        }

        private string Save(string destination, Node? start, Node? end, string incomplete)
        {
            var directory = CompanionStoragePaths.ValidateRoot(destination);
            Directory.CreateDirectory(directory);
            var name = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + Source + "-" + SessionId.ToString("N") + "-" + Guid.NewGuid().ToString("N");
            var pending = CompanionStoragePaths.ManagedPath(directory, name + ".partial");
            var published = CompanionStoragePaths.ManagedPath(directory, name + ".log");
            // Unique names/CreateNew and no replacement preserve every earlier artifact/foreign file.
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var text = new StreamWriter(output, new UTF8Encoding(false), 65536, true))
            {
                text.WriteLine("RE_ERROR_TRANSCRIPT_V1");
                text.WriteLine("Session: " + SessionId.ToString("N"));
                text.WriteLine("Scope: " + Source);
                text.WriteLine("Through sequence: " + (end?.Entry.Sequence ?? 0).ToString(CultureInfo.InvariantCulture));
                text.WriteLine(incomplete.Length == 0 ? "Complete received session history" : "INCOMPLETE: " + incomplete);
                fault?.Invoke("BeforeWrite");
                for (var node = start; node != null; node = node.Next)
                {
                    var entry = node.Entry;
                    text.WriteLine("[" + entry.Sequence.ToString(CultureInfo.InvariantCulture) + "] " + entry.Utc.ToString("O", CultureInfo.InvariantCulture) + " [" + entry.Source + "]");
                    text.WriteLine(entry.Text);
                    if (ReferenceEquals(node, end)) break;
                }
                text.Flush(); fault?.Invoke("BeforeFlush"); output.Flush(true);
            }
            fault?.Invoke("BeforePublish");
            CompanionStoragePaths.RejectLinks(pending); CompanionStoragePaths.RejectLinks(published);
            // Verify the flushed file can be read completely before atomic publication.
            var digest = Hash(pending);
            var hashPath = CompanionStoragePaths.ManagedPath(directory, name + ".log.sha256");
            using (var checksum = new FileStream(hashPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.ASCII.GetBytes(digest); checksum.Write(bytes, 0, bytes.Length); checksum.Flush(true);
            }
            File.Move(pending, published);
            return published;
        }
        private static string Hash(string path)
        {
            using (var input = File.OpenRead(path)) using (var hash = SHA256.Create())
                return string.Concat(hash.ComputeHash(input).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }
    }

    public static partial class SessionDiagnostics
    {
        public static DiagnosticTranscript Transcript { get; } = new DiagnosticTranscript();
        public static void Record(string source, string text, bool error = false, DateTime? utc = null) =>
            Transcript.Append(source, text, error, utc);
        public static void ReportError(Exception error, string source = "Host") => Write("[ERROR] " + error, source, true);
        public static void EnableAutomaticErrors(string? root = null, DiagnosticSource source = DiagnosticSource.Host) => Transcript.Configure(root ?? DiagnosticTranscript.DefaultRoot, source);
    }
}
