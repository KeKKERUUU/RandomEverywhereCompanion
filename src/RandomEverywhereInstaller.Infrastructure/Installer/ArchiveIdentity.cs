using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>In-process approval of bytes, not a publisher signature. Review must surround
/// inspection; execution must read only the returned snapshot until staging has finished.</summary>
internal static class ArchiveIdentity
{
    private sealed record Approval(string Source, long Length, string Sha256, string Contract);
    private static readonly ConditionalWeakTable<object, Approval> Approvals = new();

    internal static ReviewLease Review(string sourcePath, CancellationToken cancellationToken = default) =>
        new(sourcePath, cancellationToken);

    internal sealed class ReviewLease : IDisposable
    {
        private readonly FileStream source;
        private readonly string digest;
        private readonly CancellationToken token;
        internal string SourcePath { get; }

        internal ReviewLease(string path, CancellationToken cancellationToken)
        {
            SourcePath = Path.GetFullPath(path);
            token = cancellationToken;
            source = OpenSource(SourcePath);
            try { digest = Hash(source, cancellationToken); source.Position = 0; }
            catch { source.Dispose(); throw; }
        }

        internal void Bind(PackageScanResult package) => BindCore(package, package.ArchivePath);
        internal void Bind(AndrewUpdateInspection update) => BindCore(update, update.SourcePath);

        private void BindCore(object result, string? path)
        {
            ObjectDisposedException.ThrowIf(!source.CanRead, this);
            if (path is null || !Path.GetFullPath(path).Equals(SourcePath, StringComparison.OrdinalIgnoreCase))
                throw Changed();
            // Recheck after inspection as well; no metadata-only approval or same-size shortcut.
            source.Position = 0;
            if (!Hash(source, token).Equals(digest, StringComparison.Ordinal)) throw Changed();
            Approvals.Add(result, new(SourcePath, source.Length, digest, Contract(result)));
        }

        public void Dispose() => source.Dispose();
    }

    internal static SnapshotLease Snapshot(PackageScanResult package, string snapshotDirectory,
        CancellationToken cancellationToken = default) => SnapshotCore(package, snapshotDirectory, cancellationToken);

    internal static SnapshotLease Snapshot(AndrewUpdateInspection update, string snapshotDirectory,
        CancellationToken cancellationToken = default) => SnapshotCore(update, snapshotDirectory, cancellationToken);

    private static SnapshotLease SnapshotCore(object result, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Approvals.TryGetValue(result, out var approved)) throw Changed();
        var frozen = Freeze(result);
        if (Contract(frozen) != approved.Contract) throw Changed();
        using var source = OpenSource(approved.Source);
        if (source.Length != approved.Length) throw Changed();
        // Never put a copy inside a caller-supplied archive or installation. The caller supplies
        // its managed app-data staging directory, and consumes the snapshot before any commit.
        directory = Path.GetFullPath(directory);
        CompanionStoragePaths.RejectLinks(directory);
        var ownedDirectory = CompanionStoragePaths.ManagedPath(directory, "input-" + Guid.NewGuid().ToString("N"));
        var path = CompanionStoragePaths.ManagedPath(ownedDirectory, Path.GetFileName(approved.Source));
        FileStream? output = null;
        var created = false;
        try
        {
            Directory.CreateDirectory(ownedDirectory);
            output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
                128 * 1024, FileOptions.SequentialScan);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            int count;
            while ((count = source.Read(buffer)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (count > approved.Length - total) throw Changed();
                output.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
                total += count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (total != approved.Length || Convert.ToHexString(hash.GetHashAndReset()) != approved.Sha256) throw Changed();
            output.Flush();
            output.Dispose();
            // Consumers reopen by pathname. Keep a READ-only handle so their ordinary
            // FileShare.Read opens are compatible; verify again after changing handles.
            output = OpenSource(path);
            if (output.Length != approved.Length || Hash(output, cancellationToken) != approved.Sha256) throw Changed();
            output.Position = 0;
            return new SnapshotLease(path, ownedDirectory, output, frozen);
        }
        catch
        {
            output?.Dispose();
            if (created) File.Delete(path);
            if (Directory.Exists(ownedDirectory)) Directory.Delete(ownedDirectory, recursive: false);
            throw;
        }
    }

    internal sealed class SnapshotLease : IDisposable
    {
        private readonly FileStream heldFile;
        private readonly string ownedDirectory;
        private bool disposed;
        internal string Path { get; }
        internal PackageScanResult? Package { get; }
        internal AndrewUpdateInspection? Update { get; }

        internal SnapshotLease(string path, string directory, FileStream file, object reviewed)
        {
            Path = path; ownedDirectory = directory; heldFile = file;
            // Do not carry a mutable caller-owned root list past the identity check.
            if (reviewed is PackageScanResult package)
                Package = (PackageScanResult)Freeze(package with { ArchivePath = path });
            else Update = ((AndrewUpdateInspection)reviewed) with { SourcePath = path };
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            heldFile.Dispose();
            File.Delete(Path);
            Directory.Delete(ownedDirectory, recursive: false);
        }
    }

    private static FileStream OpenSource(string path)
    {
        // Windows sharing prevents a second writer/deleter while inspection or copying runs.
        // The digest is still required: timestamps/length do not identify approved bytes.
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan);
    }

    private static string Hash(Stream stream, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        { cancellationToken.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
        cancellationToken.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Copy all caller-owned collections, including the definition's simulator set. Sorting
    // makes set order irrelevant to identity while the frozen set prevents later mutation.
    private static object Freeze(object result) => result is PackageScanResult package
        ? package with
        {
            Roots = Array.AsReadOnly(package.Roots.ToArray()),
            Definition = package.Definition with { Simulators = package.Definition.Simulators.Order().ToFrozenSet() }
        }
        : result;

    // Approval also binds mutable collections and all review DTO fields. A record clone
    // or manually assembled DTO is not approval and must go through real inspection again.
    private static string Contract(object result) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Freeze(result), result.GetType())));

    private static InstallerException Changed() => new("ARCHIVE-016",
        "The archive changed or was not reviewed. Scan and approve it again before installing.");
}
