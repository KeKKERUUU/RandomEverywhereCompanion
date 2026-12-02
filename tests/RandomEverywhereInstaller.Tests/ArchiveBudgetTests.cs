using System.IO.Compression;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void ArchiveActualOutputBudgets()
    {
        static void Copy(ArchiveExtractionBudget budget, int actual, long declared, Stream output, CancellationToken token = default) =>
            budget.CopyAsync(new MemoryStream(new byte[actual]), output, declared, token).GetAwaiter().GetResult();
        static void Rejected(Action action)
        {
            try { action(); } catch (InstallerException) { return; }
            throw new InvalidOperationException("Unsafe extraction was accepted.");
        }
        // Negative control: the former uncounted copy accepts this underreported input.
        using var oldOutput = new MemoryStream(); new MemoryStream(new byte[20]).CopyTo(oldOutput); Equal(20L, oldOutput.Length);
        using var output = new MemoryStream();
        Rejected(() => Copy(new(3, 10, 20), 20, 3, output)); Equal(0L, output.Length);
        Rejected(() => Copy(new(3, 10, 20), 3, 20, output)); Equal(0L, output.Length);
        Rejected(() => Copy(new(3, 10, 20), 3, -1, output)); Equal(0L, output.Length);
        Rejected(() => Copy(new(3, 10, 20), 3, 5, output)); Equal(3L, output.Length); output.SetLength(0);
        var total = new ArchiveExtractionBudget(3, 10, 10); Copy(total, 6, 6, output);
        Rejected(() => Copy(total, 6, 6, output)); Equal(6L, output.Length); Equal(6L, total.Bytes);
        var count = new ArchiveExtractionBudget(2, 10, 30); count.DirectoryEntry(); Copy(count, 0, 0, output);
        Rejected(count.DirectoryEntry);
        var exact = new ArchiveExtractionBudget(1, 10, 10); output.SetLength(0); Copy(exact, 10, 10, output); Equal(10L, output.Length);
        output.SetLength(0);
        try { Copy(new(), 3, 3, output, new CancellationToken(true)); throw new InvalidOperationException("Cancellation ignored."); }
        catch (OperationCanceledException) { Equal(0L, output.Length); }
        // A RAR entry stream whose asynchronous read runs past the end of the entry (SharpCompress, "Pack vehicules FR v2.rar") must not corrupt the copy: only the synchronous read is used.
        output.SetLength(0); Copy2(new ArchiveExtractionBudget(), new AsyncOverreadStream(5000), 5000, output); Equal(5000L, output.Length);
        static void Copy2(ArchiveExtractionBudget budget, Stream input, long declared, Stream target) => budget.CopyAsync(input, target, declared, CancellationToken.None, "entry.dds").GetAwaiter().GetResult();
    }

    private sealed class AsyncOverreadStream(int size) : Stream
    {
        private int _position;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => size; public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var n = Math.Min(count, size - _position); _position += n; return n; }
        // The defective behaviour: bytes of "the next entry" keep coming after the end of this one.
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(buffer.Length);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void ArchiveExpandedDiskPreflight()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archive = Path.Combine(root, "compressible.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            using (var stream = zip.CreateEntry("payload.bin", CompressionLevel.SmallestSize).Open()) stream.Write(new byte[2 * 1024 * 1024]);
            Equal(2L * 1024 * 1024, ArchivePackageInspector.ExpandedBytes(archive));
            True(new FileInfo(archive).Length * 4 < ArchivePackageInspector.ExpandedBytes(archive), "Fixture does not expose compressed-times-four underestimate.");
            var budget = ArchiveExtractionBudget.DiskRequirement(10, 100, 50);
            Equal(160L + (64L + 128L) * 1024 * 1024, budget.Data); Equal(100L + 64 * 1024 * 1024, budget.Community);
            ExpectInstallerCode(() => ArchiveExtractionBudget.DiskRequirement(long.MaxValue, 1, 1), "PATH-008");
            ExpectInstallerCode(() => ArchiveExtractionBudget.DiskRequirement(1, -1, 1), "PATH-008");
            var community = Path.Combine(root, "Community"); Directory.CreateDirectory(community);
            var queries = new List<string>();
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "data"), AvailableSpace = drive => { queries.Add(drive); return budget.Data; } };
            ExpectInstallerCode(() => engine.EnsureArchiveDiskSpace(community, budget), "PATH-008");
            Equal(1, queries.Count); // Data + Community on the same volume must be added, not checked independently.
            True(!Directory.EnumerateFileSystemEntries(community).Any() && !Directory.Exists(engine.DataStorageRoot), "Space preflight mutated destinations.");
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ArchiveStageProgress(Action<InstallerProgress> report) : IProgress<InstallerProgress>
    {
        public void Report(InstallerProgress value) => report(value);
    }

    private static void ArchiveStagesBeforeAnyMerge()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Path.Combine(root, "Community"); var existing = Path.Combine(community, ArchiveKnownRoot("FR_VEHICLES"));
            Directory.CreateDirectory(existing); File.WriteAllText(Path.Combine(existing, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(existing, "layout.json"), "{}"); File.WriteAllText(Path.Combine(existing, "payload.txt"), "old");
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "data") };
            var packages = new List<PackageScanResult>();
            foreach (var (id, name) in new[] { ("FR_VEHICLES", "Pack vehicles FR first"), ("30WEST_HEMS", "30west HEMS objects second") })
            {
                var path = Path.Combine(root, name + ".zip");
                var entries = CatalogArchiveFixture(id);
                entries[ArchiveKnownRoot(id) + "/payload.txt"] = "new";
                CreateZip(path, entries);
                packages.Add(ScanCatalogFixture(engine, path, id));
            }
            using var cancel = new CancellationTokenSource();
            var reachedSecond = false; var untouchedBeforeFailure = false;
            var progress = new ArchiveStageProgress(value =>
            {
                if (value.Phase != "Extraction" || value.Current != 1) return;
                reachedSecond = true; untouchedBeforeFailure = File.ReadAllText(Path.Combine(existing, "payload.txt")) == "old";
                cancel.Cancel();
            });
            try { engine.InstallAsync(new(SimulatorType.Msfs2020, community, packages, true), progress, cancel.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Expected cancelled staging."); }
            catch (OperationCanceledException) { }
            True(reachedSecond && untouchedBeforeFailure, "First package was merged before later archive staging completed.");
            Equal("old", File.ReadAllText(Path.Combine(existing, "payload.txt")));
            True(!Directory.Exists(Path.Combine(community, ArchiveKnownRoot("30WEST_HEMS"))), "Cancelled staging created a destination package.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CombinedArchiveAndCumulativeBudget()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Path.Combine(root, "Community"); Directory.CreateDirectory(community);
            var cumulative = Path.Combine(root, "cumulative.zip");
            var json = CreateAndrewJson("0.997", "169.99", "") + new string(' ', 2 * 1024 * 1024);
            using (var archive = ZipFile.Open(cumulative, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("everywhere_all.json", CompressionLevel.SmallestSize).Open())) writer.Write(json);
            var packagePath = Path.Combine(root, "Pack vehicles FR budget.zip");
            CreateZip(packagePath, CatalogArchiveFixture("FR_VEHICLES"));
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "data") };
            var package = ScanCatalogFixture(engine, packagePath, "FR_VEHICLES");
            var update = engine.InspectAndrewUpdate(cumulative);
            var one = engine.InstallationDiskRequirement(community, [package], null);
            var two = engine.InstallationDiskRequirement(community, [], update);
            var both = engine.InstallationDiskRequirement(community, [package], update);
            True(two.Community >= 2 * 1024 * 1024 + 64L * 1024 * 1024, "Compressed cumulative entry was estimated from compressed size.");
            Equal(checked(one.Data + two.Data), both.Data); Equal(checked(one.Community + two.Community), both.Community);
            var perOperation = Math.Max(one.Data + one.Community, two.Data + two.Community);
            using var limited = new InstallerEngine { DataStorageRoot = engine.DataStorageRoot, AvailableSpace = _ => perOperation };
            limited.EnsureArchiveDiskSpace(community, one); limited.EnsureArchiveDiskSpace(community, two);
            ExpectInstallerCode(() => limited.EnsureArchiveDiskSpace(community, both), "PATH-008");
            ExpectInstallerCode(() => ArchiveExtractionBudget.Combine((long.MaxValue, 0), (1, 0)), "PATH-008");
            True(!Directory.EnumerateFileSystemEntries(community).Any(), "Combined preflight mutated Community.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void ExpectInstallerCode(Action action, string code)
    {
        try { action(); } catch (InstallerException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException("Expected installer failure: " + code);
    }
}
