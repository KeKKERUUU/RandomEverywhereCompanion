using System;
using System.Collections.Generic;
using System.Text;

namespace RandomEverywhereInstaller.Diagnostics
{
    /// <summary>Thread-safe diagnostic tail. It has no filesystem, UI or audio dependency.</summary>
#nullable disable
    public sealed class BoundedLogBuffer
    {
        private readonly object sync = new object();
        private readonly Queue<string> entries = new Queue<string>();
        private readonly int entryLimit, characterLimit, messageLimit;
        private int characters;
        private volatile Action<string[]> spill;
        /// <summary>When set, a full buffer moves its oldest quarter to this callback (the application writes it to the session log file) instead of discarding it.</summary>
        public Action<string[]> Spill { get { return spill; } set { spill = value; } }

        public BoundedLogBuffer(int entryLimit = 1000, int characterLimit = 262144, int messageLimit = 4096)
        {
#if NETFRAMEWORK
            if (entryLimit < 1) throw new ArgumentOutOfRangeException(nameof(entryLimit));
            if (characterLimit < 32) throw new ArgumentOutOfRangeException(nameof(characterLimit));
            if (messageLimit < 16) throw new ArgumentOutOfRangeException(nameof(messageLimit));
#else
            ArgumentOutOfRangeException.ThrowIfLessThan(entryLimit, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(characterLimit, 32);
            ArgumentOutOfRangeException.ThrowIfLessThan(messageLimit, 16);
#endif
            this.entryLimit = entryLimit;
            this.characterLimit = characterLimit;
            this.messageLimit = Math.Min(messageLimit, characterLimit - Environment.NewLine.Length);
        }

        public static string Sanitize(string text, int limit = 4096)
        {
#if NETFRAMEWORK
            if (limit < 16) throw new ArgumentOutOfRangeException(nameof(limit));
#else
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 16);
#endif
            text = text ?? string.Empty;
            var count = Math.Min(text.Length, limit);
            var result = new StringBuilder(count);
            for (var i = 0; i < count; i++)
            {
                var c = text[i];
                if (!char.IsControl(c) || c == '\r' || c == '\n' || c == '\t') result.Append(c);
            }
            if (text.Length > count)
            {
                const string marker = " [truncated]";
                if (result.Length > limit - marker.Length) result.Length = limit - marker.Length;
                if (result.Length > 0 && char.IsHighSurrogate(result[result.Length - 1])) result.Length--;
                result.Append(marker);
            }
            return result.ToString();
        }

        public void Append(string text)
        {
            var safe = Sanitize(text, messageLimit);
            List<string> moved = null;
            var callback = spill;
            lock (sync)
            {
                entries.Enqueue(safe);
                characters += safe.Length + Environment.NewLine.Length;
                if (callback != null && (entries.Count > entryLimit || characters > characterLimit))
                {
                    moved = new List<string>();
                    while (entries.Count > 1 && (entries.Count > entryLimit * 3 / 4 || characters > characterLimit / 4 * 3))
                    {
                        var oldest = entries.Dequeue();
                        characters -= oldest.Length + Environment.NewLine.Length;
                        moved.Add(oldest);
                    }
                }
                while (entries.Count > entryLimit || characters > characterLimit)
                    characters -= entries.Dequeue().Length + Environment.NewLine.Length;
            }
            if (moved != null && moved.Count > 0) { try { callback(moved.ToArray()); } catch (Exception) { /* a full-memory dump never breaks the caller */ } }
        }

        public string[] Snapshot() { lock (sync) return entries.ToArray(); }
        public override string ToString() { return string.Join(Environment.NewLine, Snapshot()); }
    }

#nullable restore
    /// <summary>Host-process RAM diagnostics. Optional background recovery and explicit exports capture separate snapshots.</summary>
    public static partial class SessionDiagnostics
    {
        private static readonly BoundedLogBuffer Buffer = new BoundedLogBuffer();
        /// <summary>Raised after an error line is recorded (any thread); the application uses it to save its log.</summary>
        public static event Action? ErrorRecorded;
        public static void Write(string message, string source = "Host", bool error = false)
        {
            var isError = error || IsErrorMessage(message);
            Record(source, message, isError);
            Buffer.Append(DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + " " + message);
            if (isError) { try { ErrorRecorded?.Invoke(); } catch (Exception) { /* a log listener never breaks the caller */ } }
        }
        public static string Snapshot() { return Buffer.ToString(); }
        /// <summary>Receives the oldest lines of the host log when its memory is full (the application appends them to the session log file).</summary>
        public static Action<string[]>? Spill { set { Buffer.Spill = value; } }
        private static bool IsErrorMessage(string message)
        {
#if NETFRAMEWORK
            return message.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0;
#else
            return message.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase);
#endif
        }
    }
}
