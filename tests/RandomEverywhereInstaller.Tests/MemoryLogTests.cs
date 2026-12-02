using RandomEverywhereInstaller.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Installer;
using System.Text.Json;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private sealed class ThrowingDiagnosticDetails(Func<object?> read)
    {
        public object? Value => read();
    }

    private sealed class CountedDiagnosticDetails : IEnumerable<int>
    {
        internal int Produced { get; private set; }
        public IEnumerator<int> GetEnumerator()
        {
            for (var i = 0; i < 100000; i++) { Produced++; yield return i; }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void DiagnosticDetailsCannotInterruptOperations()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var log = new InstallerLog(Path.Combine(root, "diagnostics"));
            foreach (var error in new Exception[] { new IOException("read failure"), new UnauthorizedAccessException("denied"),
                new ArgumentException("getter failed"), new OperationCanceledException("diagnostic-only cancellation"), new InvalidOperationException("getter state") })
            {
                log.Info("DETAILS", "kept-operational-message", new ThrowingDiagnosticDetails(() => throw error));
                True(log.Text.Contains("kept-operational-message", StringComparison.Ordinal) && log.Text.Contains("diagnostic details unavailable", StringComparison.Ordinal),
                    "Failed diagnostic details lost the operation message.");
            }
            log.Info("NEXT", "logging still usable");
            True(log.Text.Contains("logging still usable", StringComparison.Ordinal), "Diagnostic failure disabled later logging.");
            Equal(0, Directory.GetFileSystemEntries(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void DiagnosticDetailsAreBoundedBeforeSerialization()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var log = new InstallerLog(Path.Combine(root, "diagnostics"));
            var normal = InstallerDiagnosticDetails.Format(new { Code = "safe", Value = 42, Note = "voce è 😀" });
            True(normal.StartsWith(" Data=", StringComparison.Ordinal), "Healthy details were suppressed.");
            using (var json = JsonDocument.Parse(normal[6..]))
            {
                Equal(42, json.RootElement.GetProperty("Value").GetInt32());
                Equal("voce è 😀", json.RootElement.GetProperty("Note").GetString());
            }
            var sequence = new CountedDiagnosticDetails();
            log.Warning("LARGE", "bounded sequence", new { Values = sequence });
            True(sequence.Produced < 5000, "Logging enumerated the complete oversized detail payload: " + sequence.Produced);
            var large = new string('x', 2_000_000);
            log.Info("WARM", "same type metadata", new { Value = "small" });
            var before = GC.GetAllocatedBytesForCurrentThread();
            log.Info("LARGE", "bounded string", new { Value = large });
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            True(allocated < 512 * 1024, "Bounded logging allocated a complete oversized serialization: " + allocated);
            object nested = "end";
            for (var i = 0; i < 100; i++) nested = new { Next = nested };
            log.Info("DEPTH", "bounded nesting", nested);
            True(log.Text.Contains("diagnostic details unavailable", StringComparison.Ordinal), "Deep diagnostic graph did not use a safe fallback.");
            Console.WriteLine("MEASURE diagnostic details: enumerated=" + sequence.Produced + "; huge-string allocated bytes=" + allocated);
            True(log.Text.Contains("bounded sequence", StringComparison.Ordinal) && log.Text.Contains("bounded string", StringComparison.Ordinal), "Budget fallback lost the message.");
            True(log.Text.Length <= 262144, "Diagnostic buffer exceeded its character budget.");
            Equal(0, Directory.GetFileSystemEntries(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void MemoryLogsAreBoundedAndNeverCreateFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var buffer = new BoundedLogBuffer(100, 8192, 512);
            Parallel.For(0, 100000, index => buffer.Append(index + "\a\0\u001b " + new string('x', 600)));
            var tail = buffer.Snapshot();
            True(tail.Length <= 100 && buffer.ToString().Length <= 8192, "Concurrent log tail is not bounded.");
            True(tail.All(line => !line.Contains('\a') && !line.Contains('\0') && !line.Contains('\u001b') && line.Length <= 512), "Unsafe controls or unbounded messages remain.");
            buffer.Append("last-entry");
            Equal("last-entry", buffer.Snapshot()[^1]);
            buffer.Append(new string('z', 2_000_000));
            True(buffer.Snapshot()[^1].EndsWith("[truncated]", StringComparison.Ordinal), "Huge entry did not declare truncation.");
            var log = new InstallerLog(Path.Combine(root, "diagnostics"));
            for (var i = 0; i < 2000; i++) log.Info("FIXTURE", "message " + i);
            True(log.Text.Contains("message 1999", StringComparison.Ordinal), "Installer diagnostic tail was lost.");
            False(Directory.Exists(log.DirectoryPath), "Logging created an export directory automatically.");
            Equal(0, Directory.GetFileSystemEntries(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }
}
