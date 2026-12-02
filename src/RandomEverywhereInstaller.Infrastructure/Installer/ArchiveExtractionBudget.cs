using System.Buffers;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Counts actual output, not only untrusted archive metadata. One budget spans one archive's staged roots.</summary>
internal sealed class ArchiveExtractionBudget(int maxEntries = 100_000, long maxEntryBytes = 8L * 1024 * 1024 * 1024, long maxTotalBytes = 50L * 1024 * 1024 * 1024)
{
    private int _entries;
    private long _bytes;
    internal long Bytes => _bytes;

    internal void DirectoryEntry() => BeginEntry(0);

    private void BeginEntry(long declaredBytes)
    {
        if (maxEntries < 1 || maxEntryBytes < 0 || maxTotalBytes < 0 || _entries >= maxEntries || declaredBytes < 0 || declaredBytes > maxEntryBytes)
            throw new InstallerException("ARCHIVE-012", "Archive entry/count exceeds the extraction budget.");
        _entries++;
    }

    internal async Task CopyAsync(Stream input, Stream output, long declaredBytes, CancellationToken token, string? name = null)
    {
        token.ThrowIfCancellationRequested(); BeginEntry(declaredBytes);
        const int bufferSize = 128 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize); long entryBytes = 0;
        try
        {
            while (true)
            {
                // Synchronous read on purpose: the asynchronous read of the RAR entry stream of SharpCompress ignores the end of the entry and returns the bytes of the next one
                // (found on "Pack vehicules FR v2.rar", 2026-10-31); the synchronous one stops where the entry stops. The token is checked before every block.
                token.ThrowIfCancellationRequested();
                var count = input.Read(buffer, 0, bufferSize);
                if (count == 0) break;
                // Subtraction-based checks cannot wrap when declarations or counters approach Int64.MaxValue.
                if (count > maxEntryBytes - entryBytes || count > maxTotalBytes - _bytes || count > declaredBytes - entryBytes)
                    throw new InstallerException("ARCHIVE-012", "Expanded archive output exceeds its declared size or extraction budget." +
                        (name is null ? string.Empty : $" File: {name}; declared {declaredBytes} bytes, read {entryBytes + count} (entry limit {maxEntryBytes}, archive so far {_bytes} of {maxTotalBytes})."));
                entryBytes += count; _bytes += count;
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (entryBytes != declaredBytes)
                throw new InstallerException("ARCHIVE-014", "Extracted archive entry size differs from its declared metadata.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static (long Data, long Community) DiskRequirement(long archiveBytes, long expandedBytes, long backupBytes)
    {
        if (archiveBytes < 0 || expandedBytes < 0 || backupBytes < 0) throw new InstallerException("PATH-008", "Invalid archive disk-space estimate.");
        try { return (checked(archiveBytes + expandedBytes + backupBytes + Recovery.DurableFileJournal.MaximumLogBytes + 64L * 1024 * 1024), checked(expandedBytes + 64L * 1024 * 1024)); }
        catch (OverflowException ex) { throw new InstallerException("PATH-008", "Archive disk-space estimate exceeds supported limits.", ex); }
    }

    internal static (long Data, long Community) Combine((long Data, long Community) left, (long Data, long Community) right)
    {
        try { return (checked(left.Data + right.Data), checked(left.Community + right.Community)); }
        catch (OverflowException ex) { throw new InstallerException("PATH-008", "Combined operation disk-space estimate exceeds supported limits.", ex); }
    }
}
