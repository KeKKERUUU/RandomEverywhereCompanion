#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Diagnostics
{
    public enum DiagnosticSource { Host = 1, Worker = 2 }

    public sealed class RecoveredDiagnostic
    {
        public Guid SessionId { get; }
        public DiagnosticSource Source { get; }
        public DateTime StartedUtc { get; }
        public DateTime CapturedUtc { get; }
        public long Sequence { get; }
        public string Text { get; }
        public bool Active { get; }
        public string Error { get; }
        internal RecoveredDiagnostic(Guid id, DiagnosticSource source, DateTime started, DateTime captured, long sequence, string text, bool active, string error = "")
        { SessionId = id; Source = source; StartedUtc = started; CapturedUtc = captured; Sequence = sequence; Text = text; Active = active; Error = error; }
    }

    /// <summary>Opt-in managed recovery state; ordinary logging remains a filesystem-free RAM operation.</summary>
    public sealed class DiagnosticRecovery : IDisposable
    {
        public const int CadenceSeconds = 1;
        public const int MaximumSessions = 3;
        public const int MaximumSessionBytes = 1048576;
        public const int MaximumSlotBytes = 262144;
        public const int MaximumCharacters = 65536;
        private static readonly byte[] OwnerMagic = Encoding.ASCII.GetBytes("REOWNER1");
        private static readonly byte[] SlotMagic = Encoding.ASCII.GetBytes("RESTATE1");
        private static readonly byte[] CatalogMagic = Encoding.ASCII.GetBytes("RECATAL1");
        private static readonly string[] OwnedNames = { "owner.bin", "lease.bin", "a.bin", "b.bin", "pending.bin" };
        private readonly Func<string> capture;
        private readonly Func<DateTime> now;
        private readonly Action<string>? fault;
        private readonly DateTime started;
        private Timer? timer;
        private FileStream? lease;
        private int busy, disposed;
        private DateTime lastAttempt;
        private string lastText = "";
        private long sequence, writes;
        private string lastError = "";
        public string Root { get; }
        public Guid SessionId { get; } = Guid.NewGuid();
        public DiagnosticSource Source { get; }
        public string LastError => Volatile.Read(ref lastError);
        public long WriteCount => Interlocked.Read(ref writes);
        public static string DefaultRoot => Path.Combine(CompanionStoragePaths.DefaultDataRoot, "DiagnosticRecovery");

        public DiagnosticRecovery(string root, DiagnosticSource source, Func<string> capture, Func<DateTime>? clock = null, Action<string>? faultInjection = null)
        {
            if (source != DiagnosticSource.Host && source != DiagnosticSource.Worker) throw new ArgumentOutOfRangeException(nameof(source));
            Root = Path.GetFullPath(root); Source = source;
            this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
            now = clock ?? (() => DateTime.UtcNow); fault = faultInjection; started = now();
        }

        public void Start()
        {
#if NETFRAMEWORK
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(DiagnosticRecovery));
#else
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
#endif
            if (timer is not null) return;
            timer = new Timer(_ => Checkpoint(), null, TimeSpan.Zero, TimeSpan.FromSeconds(CadenceSeconds));
        }

        public bool Checkpoint(bool force = false)
        {
            if (Volatile.Read(ref disposed) != 0 || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;
            try
            {
                var time = now();
                if (!force && lastAttempt != default(DateTime) && time - lastAttempt < TimeSpan.FromSeconds(CadenceSeconds)) return false;
                lastAttempt = time;
                var text = Redact(Tail(capture(), MaximumCharacters));
                if (text == lastText && sequence > 0) return false;
                if (lease is null) Initialize();
                var folder = SessionPath(Root, SessionId);
                EnsureBudget(folder, MaximumSlotBytes);
                var pending = Safe(folder, "pending.bin");
                if (File.Exists(pending)) throw new IOException("Recovery staging is occupied; existing data was preserved.");
                var next = sequence + 1;
                var bytes = Encode(SessionId, time, next, text);
                try
                {
                    fault?.Invoke("BeforeWrite");
                    using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { output.Write(bytes, 0, bytes.Length); fault?.Invoke("BeforeFlush"); output.Flush(true); }
                    fault?.Invoke("AfterFlush");
                    var verified = ReadSlot(pending, SessionId, Source, started, false);
                    if (verified is null || verified.Sequence != next || verified.Text != text) throw new IOException("Recovery checkpoint verification failed.");
                    var target = Safe(folder, next % 2 == 0 ? "b.bin" : "a.bin");
                    if (File.Exists(target) && !HasSlotOwner(target, SessionId)) throw new IOException("Recovery target is not an owned checkpoint; it was preserved.");
                    fault?.Invoke("BeforePublish");
                    CompanionStoragePaths.RejectLinks(target);
                    if (File.Exists(target)) RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(pending, target, null);
                    else File.Move(pending, target);
                    sequence = next; lastText = text; Interlocked.Increment(ref writes);
                    Volatile.Write(ref lastError, "");
                    fault?.Invoke("AfterPublish");
                    return true;
                }
                finally
                {
                    if (File.Exists(pending) && HasSlotOwner(pending, SessionId)) File.Delete(pending);
                }
            }
            catch (Exception error)
            {
                // Never report through the logging callback: that would recurse.
                Volatile.Write(ref lastError, BoundedLogBuffer.Sanitize(error.GetType().Name + ": " + error.Message, 2048));
                return false;
            }
            finally
            {
                if (Volatile.Read(ref disposed) != 0) CloseLease();
                Volatile.Write(ref busy, 0);
            }
        }

        public async Task FlushFinalAsync(int timeoutMilliseconds = 500)
        {
            if (timeoutMilliseconds < 1 || timeoutMilliseconds > 500) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            if (Volatile.Read(ref disposed) != 0) return;
            try { timer?.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { return; }
            var task = Task.Run(async () =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref busy) != 0 && clock.ElapsedMilliseconds < timeoutMilliseconds)
                    await Task.Delay(5).ConfigureAwait(false);
                if (Volatile.Read(ref busy) == 0) Checkpoint(true);
            });
            await Task.WhenAny(task, Task.Delay(timeoutMilliseconds)).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            timer?.Dispose(); timer = null;
            if (Interlocked.CompareExchange(ref busy, 1, 0) == 0)
            { try { CloseLease(); } finally { Volatile.Write(ref busy, 0); } }
        }

        private void CloseLease() { lease?.Dispose(); lease = null; }

        public static string Tail(string? text, int characters)
        {
            text = text ?? "";
            var start = Math.Max(0, text.Length - characters);
            if (start < text.Length && char.IsLowSurrogate(text[start])) start++;
            return BoundedLogBuffer.Sanitize(text.Substring(start), characters);
        }

        private static string Redact(string text) => Tail(Regex.Replace(text,
            @"(?i)(\b(?:api[_-]?key|authorization|password|secret|access[_-]?token)\s*[:=]\s*)(?:bearer\s+)?[^\s;,\r\n]+",
            "$1[redacted]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), MaximumCharacters);

        private void Initialize()
        {
            var root = CompanionStoragePaths.ValidateRoot(Root);
            Directory.CreateDirectory(root);
            using (CatalogLock(root))
            {
                var directory = SessionPath(root, SessionId);
                if (Directory.Exists(directory))
                {
                    DiagnosticSource priorSource; DateTime priorStarted;
                    if (!ReadOwner(Safe(directory, "owner.bin"), SessionId, out priorSource, out priorStarted) || priorSource != Source || priorStarted != started)
                        throw new IOException("Recovery initialization is occupied; existing data was preserved.");
                    var leasePath = Safe(directory, "lease.bin");
                    if (File.Exists(leasePath))
                    {
                        if (!ReadOwner(leasePath, SessionId, out priorSource, out priorStarted)) throw new IOException("Recovery lease is incomplete; existing data was preserved.");
                        lease = new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    }
                    else
                    {
                        lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                        var priorOwner = OwnerBytes(SessionId, Source, started);
                        lease.Write(priorOwner, 0, priorOwner.Length); lease.Flush(true);
                    }
                    return;
                }
                // Discover all previous owned snapshots before any retention deletion.
                var previous = ReadAll(root, true);
                var folders = SessionFolders(root);
                while (folders.Length >= MaximumSessions)
                {
                    var oldest = previous.Where(item => !item.Active).OrderBy(item => item.StartedUtc).FirstOrDefault();
                    if (oldest is null || !DeleteCore(root, oldest.SessionId)) throw new IOException("Recovery retention is occupied by active or foreign data; no session was overwritten.");
                    previous = previous.Where(item => item.SessionId != oldest.SessionId).ToArray();
                    folders = SessionFolders(root);
                }
                Directory.CreateDirectory(directory);
                var owner = OwnerBytes(SessionId, Source, started);
                WriteNew(Safe(directory, "owner.bin"), owner);
                lease = new FileStream(Safe(directory, "lease.bin"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                lease.Write(owner, 0, owner.Length); lease.Flush(true);
            }
        }

        public static RecoveredDiagnostic[] ReadAll(string root, bool includeActive = false)
        {
            root = CompanionStoragePaths.ValidateRoot(root);
            if (!Directory.Exists(root)) return Array.Empty<RecoveredDiagnostic>();
            var snapshots = new List<RecoveredDiagnostic>();
            foreach (var folder in SessionFolders(root))
            {
                try
                {
                    var id = Guid.ParseExact(Path.GetFileName(folder), "N");
                    DiagnosticSource source; DateTime created;
                    if (!ReadOwner(Safe(folder, "owner.bin"), id, out source, out created)) continue;
                    var active = IsActive(folder);
                    if (active && !includeActive) continue;
                    var first = ReadSlot(Safe(folder, "a.bin"), id, source, created, active);
                    var second = ReadSlot(Safe(folder, "b.bin"), id, source, created, active);
                    snapshots.Add(first is not null && (second is null || first.Sequence >= second.Sequence) ? first : second ??
                        new RecoveredDiagnostic(id, source, created, created, 0, "", active, "No valid checkpoint is available; existing files were preserved."));
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException) { }
            }
            return snapshots.OrderByDescending(item => item.StartedUtc).Take(MaximumSessions).ToArray();
        }

        public static bool Delete(string root, Guid session)
        {
            root = CompanionStoragePaths.ValidateRoot(root);
            if (!Directory.Exists(root)) return true;
            using (CatalogLock(root)) return DeleteCore(root, session);
        }

        private static bool DeleteCore(string root, Guid session)
        {
            var folder = SessionPath(root, session);
            if (!Directory.Exists(folder)) return true;
            DiagnosticSource source; DateTime created;
            if (!ReadOwner(Safe(folder, "owner.bin"), session, out source, out created) || IsActive(folder)) return false;
            var files = Directory.GetFiles(folder);
            if (Directory.GetDirectories(folder).Length != 0 || files.Any(path => !OwnedNames.Contains(Path.GetFileName(path), StringComparer.Ordinal))) return false;
            foreach (var file in files)
            {
                CompanionStoragePaths.RejectLinks(file);
                var name = Path.GetFileName(file);
                if (name == "owner.bin" || name == "lease.bin")
                { DiagnosticSource role; DateTime time; if (!ReadOwner(file, session, out role, out time)) return false; }
                else if (!HasSlotOwner(file, session)) return false;
            }
            foreach (var file in files) File.Delete(file);
            Directory.Delete(folder);
            return true;
        }

        private static FileStream CatalogLock(string root)
        {
            var path = Safe(root, "catalog.bin");
            FileStream stream;
            try { stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (File.Exists(path))
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    var bytes = new byte[CatalogMagic.Length];
                    if (stream.Length != bytes.Length || stream.Read(bytes, 0, bytes.Length) != bytes.Length || !bytes.SequenceEqual(CatalogMagic))
                        throw new IOException("Recovery catalog is not owned; no data was changed.");
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }
            try { stream.Write(CatalogMagic, 0, CatalogMagic.Length); stream.Flush(true); return stream; }
            catch { stream.Dispose(); throw; }
        }

        private static string[] SessionFolders(string root) => Directory.EnumerateDirectories(root)
            .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _)).Take(MaximumSessions + 1).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        private static string SessionPath(string root, Guid id) => Safe(root, id.ToString("N", CultureInfo.InvariantCulture));
        private static string Safe(string root, string relative) => CompanionStoragePaths.ManagedPath(root, relative);
        private static void EnsureBudget(string folder, int planned)
        {
            long bytes = planned;
            if (Directory.GetDirectories(folder).Length != 0) throw new IOException("Foreign recovery subdirectories are preserved; checkpoint publication is blocked.");
            foreach (var file in Directory.GetFiles(folder))
            { CompanionStoragePaths.RejectLinks(file); bytes += new FileInfo(file).Length; }
            if (bytes > MaximumSessionBytes) throw new IOException("Recovery session byte budget exceeded; existing files were preserved.");
        }
        private static bool IsActive(string folder)
        {
            var path = Safe(folder, "lease.bin");
            if (!File.Exists(path)) return false;
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        private static void WriteNew(string path, byte[] bytes)
        { using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); } }
        private static byte[] OwnerBytes(Guid id, DiagnosticSource source, DateTime created)
        {
            using (var output = new MemoryStream())
            { using (var writer = new BinaryWriter(output, Encoding.UTF8, true)) { writer.Write(OwnerMagic); writer.Write(id.ToByteArray()); writer.Write(created.Ticks); writer.Write((byte)source); } return output.ToArray(); }
        }
        private static bool ReadOwner(string path, Guid id, out DiagnosticSource source, out DateTime created)
        {
            source = DiagnosticSource.Host; created = default(DateTime);
            try
            {
                CompanionStoragePaths.RejectLinks(path);
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(input))
                {
                    if (input.Length != 33 || !reader.ReadBytes(8).SequenceEqual(OwnerMagic) || new Guid(reader.ReadBytes(16)) != id) return false;
                    created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc); source = (DiagnosticSource)reader.ReadByte();
                    return source == DiagnosticSource.Host || source == DiagnosticSource.Worker;
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException) { return false; }
        }
        private static byte[] Encode(Guid id, DateTime time, long sequence, string text)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            using (var output = new MemoryStream())
            {
                using (var writer = new BinaryWriter(output, Encoding.UTF8, true))
                { writer.Write(SlotMagic); writer.Write(id.ToByteArray()); writer.Write(sequence); writer.Write(time.Ticks); writer.Write(payload.Length); writer.Write(payload); }
                var content = output.ToArray();
                var digest = Digest(content, content.Length); output.Write(digest, 0, digest.Length);
                if (output.Length > MaximumSlotBytes) throw new IOException("Recovery snapshot exceeds its byte limit.");
                return output.ToArray();
            }
        }
        private static bool HasSlotOwner(string path, Guid id)
        {
            try
            {
                CompanionStoragePaths.RejectLinks(path);
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(input))
                    return input.Length >= 24 && reader.ReadBytes(8).SequenceEqual(SlotMagic) && new Guid(reader.ReadBytes(16)) == id;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException) { return false; }
        }
        private static RecoveredDiagnostic? ReadSlot(string path, Guid id, DiagnosticSource source, DateTime created, bool active)
        {
            try
            {
                CompanionStoragePaths.RejectLinks(path);
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (input.Length < 76 || input.Length > MaximumSlotBytes) return null;
                    var bytes = new byte[(int)input.Length]; var read = 0;
                    while (read < bytes.Length) { var count = input.Read(bytes, read, bytes.Length - read); if (count == 0) return null; read += count; }
                    if (!Digest(bytes, bytes.Length - 32).SequenceEqual(bytes.Skip(bytes.Length - 32))) return null;
                    using (var content = new MemoryStream(bytes, 0, bytes.Length - 32, false))
                    using (var reader = new BinaryReader(content, new UTF8Encoding(false, true)))
                    {
                        if (!reader.ReadBytes(8).SequenceEqual(SlotMagic) || new Guid(reader.ReadBytes(16)) != id) return null;
                        var sequence = reader.ReadInt64(); var captured = new DateTime(reader.ReadInt64(), DateTimeKind.Utc); var length = reader.ReadInt32();
                        if (sequence < 1 || length < 0 || length != content.Length - content.Position) return null;
                        var text = new UTF8Encoding(false, true).GetString(reader.ReadBytes(length));
                        if (text.Length > MaximumCharacters) return null;
                        return new RecoveredDiagnostic(id, source, created, captured, sequence, text, active);
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException) { return null; }
        }
        private static byte[] Digest(byte[] bytes, int count)
        {
#if NETFRAMEWORK
            using (var hash = SHA256.Create()) return hash.ComputeHash(bytes, 0, count);
#else
            return SHA256.HashData(bytes.AsSpan(0, count));
#endif
        }
    }
}
