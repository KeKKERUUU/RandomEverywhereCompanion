using System.Security.Cryptography;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunAppxInstallTests()
    {
        RunWindows("APPX preflight preserves connected packages and installs independent packages", AppxInstallSkipsConnectedPackages);
        RunWindows("APPX partial install rolls back byte-identically after a later failure", AppxInstallLateRollback);
        RunWindows("An unknown archive is recorded without a detected version (issue 145)", UnknownArchiveReceiptHasNoDetectedVersion);
        RunWindows("Non-APPX read failures are not silently skipped", AppxInstallRejectsOtherReadErrors);
        RunWindows("An entirely APPX-blocked selection is not reported as successful", AppxInstallAllBlocked);
        RunWindows("Installation reports preparation verification and commit phases before their work", InstallationPhaseSequence);
        RunWindows("Unrelated locked personal files do not block package preflight", AppxPreflightIgnoresUnrelatedFiles);
        RunWindows("Rollback reports its phase and survives a failing progress observer", InstallRollbackProgressCannotBlockRecovery);
        RunWindows("Mission update rollback reports its phase without letting observers block recovery", MissionRollbackProgressCannotBlockRecovery);
        RunWindows("APPX preflight includes cumulative mission targets and reports incomplete results", AppxCumulativeTargetPreflight);
        RunWindows("APPX cumulative blocks propagate across connected archive packages", AppxCumulativeConnectedPackages);
        RunWindows("Non-APPX cumulative preflight failures retain strict rollback", AppxCumulativeRejectsOtherReadErrors);
        RunWindows("Cancellation stops reading the current original during preflight", OriginalPreflightCancellationIsBounded);
        RunWindows("APPX failure after partial original read preserves the connected group", OriginalPreflightHandlesMidReadAppx);
    }

    private sealed class AppxInstallFixture : IDisposable
    {
        internal readonly string Root = CreateTemporaryDirectory();
        internal string Community => Path.Combine(Root, "Community");
        internal string Data => Path.Combine(Root, "Data");
        internal string Protected => Path.Combine(Community, "blocked", "cockpit.cfg");
        internal AppxInstallFixture()
        {
            foreach (var folder in new[] { "blocked", "connected", "good" })
            {
                Directory.CreateDirectory(Path.Combine(Community, folder));
                File.WriteAllText(Path.Combine(Community, folder, "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(Community, folder, "layout.json"), "{}");
                File.WriteAllText(Path.Combine(Community, folder, "data.txt"), "original-" + folder);
            }
            File.WriteAllText(Protected, "protected-original");
            File.WriteAllText(Path.Combine(Community, "blocked", "personal-notes.txt"), "user-owned");
        }
        internal PackageScanResult Package(string id, params string[] folders) => PackageWithMinimum(id, string.Empty, folders);
        internal PackageScanResult PackageWithMinimum(string id, string minimumVersion, params string[] folders)
        {
            var archive = Path.Combine(Root, id + ".zip");
            var entries = new Dictionary<string, string>();
            foreach (var folder in folders)
            {
                entries[folder + "/manifest.json"] = "{}";
                entries[folder + "/layout.json"] = "{}";
                entries[folder + "/data.txt"] = "incoming-" + id;
                entries[folder + "/new.txt"] = "new";
                if (folder == "blocked") entries[folder + "/cockpit.cfg"] = "incoming-cockpit";
            }
            CreateZip(archive, entries);
            var package = new PackageScanResult(new(id, id, false, 1, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, string.Empty, string.Empty, minimumVersion),
                PackageState.Found, archive, folders.Select(folder => new DetectedPackageRoot(folder, folder)).ToArray(), null);
            using var approval = ArchiveIdentity.Review(archive); approval.Bind(package);
            return package;
        }
        internal FileStream Read(string path)
        {
            if (path.Equals(Protected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("APPX fixture", unchecked((int)0x80070199));
            return File.OpenRead(path);
        }
        internal Dictionary<string, string> Snapshot(string? folder = null) => Directory.EnumerateFiles(folder is null ? Community : Path.Combine(Community, folder), "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Community, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), StringComparer.OrdinalIgnoreCase);
        internal void AssertSnapshot(Dictionary<string, string> expected, string? folder = null)
        {
            var actual = Snapshot(folder); Equal(expected.Count, actual.Count);
            foreach (var item in expected) Equal(item.Value, actual[item.Key]);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private static void AppxInstallSkipsConnectedPackages()
    {
        using var f = new AppxInstallFixture();
        var before = f.Snapshot("blocked"); var connected = f.Snapshot("connected");
        using var engine = new InstallerEngine { DataStorageRoot = f.Data, OpenPackageOriginal = f.Read };
        var packages = new[] { f.Package("both", "blocked", "connected"), f.Package("overlay", "connected"), f.Package("valid", "good") };
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, packages), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        False(result.Success, "A partial installation must not show full success.");
        Equal(1, result.InstalledPackages); Equal(1, result.UpdatedLayouts);
        True(result.Warnings.Any(w => w.Contains("blocked" ) && w.Contains("cockpit.cfg")), "Untouched APPX file was not named.");
        Equal("incoming-valid", File.ReadAllText(Path.Combine(f.Community, "good", "data.txt")));
        f.AssertSnapshot(before, "blocked"); f.AssertSnapshot(connected, "connected");
        var receipts = PackageInstallReceipts.Read(f.Data, f.Community);
        True(receipts.ContainsKey("valid") && !receipts.ContainsKey("both") && !receipts.ContainsKey("overlay"), "Skipped packages received false receipts.");
        True(engine.DiagnosticText.Contains("OriginalPreflight/SHA256") && engine.DiagnosticText.Contains("0x80070199"), "Exact failing operation/HResult was not retained.");
    }

    // Issue 145: the catalog minimum is a requirement; an archive that matches no known inventory is recorded without a detected version.
    private static void UnknownArchiveReceiptHasNoDetectedVersion()
    {
        using var f = new AppxInstallFixture();
        using var engine = new InstallerEngine { DataStorageRoot = f.Data, OpenPackageOriginal = f.Read };
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("blocked", "blocked"), f.PackageWithMinimum("valid", "2.0", "good")]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        True(result.InstalledPackages == 1, "145: the unknown archive was installed");
        var receipt = PackageInstallReceipts.Read(f.Data, f.Community)["valid"];
        True(receipt.Version.Length == 0 && receipt.Count > 0, "145 C01/C02: the file receipt is kept but the version stays unknown (was '" + receipt.Version + "')");
    }

    private static void AppxInstallLateRollback()
    {
        using var f = new AppxInstallFixture(); var before = f.Snapshot();
        using var engine = new InstallerEngine { DataStorageRoot = f.Data, OpenPackageOriginal = f.Read,
            TransactionCheckpoint = point => { if (point == "written:good/data.txt") throw new IOException("late fixture failure"); } };
        try
        {
            engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("blocked", "blocked"), f.Package("valid", "good")]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("Late failure was swallowed.");
        }
        catch (InstallerException error) when (error.Code == "INST-010") { }
        f.AssertSnapshot(before);
        Equal(0, PackageInstallReceipts.Read(f.Data, f.Community).Count);
        False(engine.HasPendingTransactions, "Successful rollback left a pending transaction.");
    }

    private static void AppxInstallRejectsOtherReadErrors()
    {
        using var f = new AppxInstallFixture(); var before = f.Snapshot();
        using var engine = new InstallerEngine { DataStorageRoot = f.Data,
            OpenPackageOriginal = path => path == f.Protected ? throw new IOException("sharing violation fixture", unchecked((int)0x80070020)) : File.OpenRead(path) };
        try
        {
            engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("blocked", "blocked"), f.Package("valid", "good")]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("An unrelated read failure was silently skipped.");
        }
        catch (InstallerException error) when (error.Code == "INST-010") { }
        f.AssertSnapshot(before);
    }

    private static void AppxInstallAllBlocked()
    {
        using var f = new AppxInstallFixture(); var before = f.Snapshot();
        using var engine = new InstallerEngine { DataStorageRoot = f.Data, OpenPackageOriginal = f.Read };
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("blocked", "blocked")]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
        False(result.Success, "No-op blocked installation was reported as successful."); Equal(0, result.InstalledPackages); Equal(0, result.UpdatedLayouts);
        f.AssertSnapshot(before); Equal(0, PackageInstallReceipts.Read(f.Data, f.Community).Count);
    }

    private const string AppxMissionFolder = "hpg-airbus-h145-z-andrew-mission-pack";
    private const string AppxMissionJson = "hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json";

    private static string AppxCumulativeSource(AppxInstallFixture f)
    {
        CreateAndrewTestCommunity(f.Root);
        File.WriteAllText(Path.Combine(f.Community, AppxMissionFolder, AppxMissionJson), CreateAndrewJson("0.99634", "1.1", "(BETA)"));
        var source = Path.Combine(f.Root, "everywhere_all.json");
        File.WriteAllText(source, CreateAndrewJson("0.99634", "1.2", "(BETA)"));
        return source;
    }

    private static void AppxCumulativeTargetPreflight()
    {
        foreach (var relative in new[] { AppxMissionJson, "layout.json", "manifest.json" })
        foreach (var independent in new[] { false, true })
        {
            using var f = new AppxInstallFixture(); var source = AppxCumulativeSource(f);
            var protectedPath = Path.GetFullPath(Path.Combine(f.Community, AppxMissionFolder, relative));
            var before = f.Snapshot(AppxMissionFolder); var inspected = false;
            using var engine = new InstallerEngine
            {
                DataStorageRoot = f.Data,
                OpenPackageOriginal = path =>
                {
                    if (!path.Equals(protectedPath, StringComparison.OrdinalIgnoreCase)) return File.OpenRead(path);
                    inspected = true; throw new IOException("APPX cumulative fixture", unchecked((int)0x80070199));
                },
                TransactionCheckpoint = point =>
                {
                    if (point.StartsWith("written:good/", StringComparison.Ordinal))
                        True(inspected, "Independent merge began before cumulative original preflight.");
                }
            };
            var packages = independent ? new[] { f.Package("valid", "good") } : Array.Empty<PackageScanResult>();
            var request = new InstallationRequest(SimulatorType.Msfs2024, f.Community, packages,
                CumulativeUpdate: engine.InspectAndrewUpdate(source));
            var result = engine.InstallAsync(request, new InstallPhaseCapture(), CancellationToken.None).GetAwaiter().GetResult();
            True(inspected, "The separately staged cumulative target was not inspected.");
            False(result.Success, "A blocked cumulative update was reported as complete.");
            False(result.RolledBack, "Independent packages should commit without touching a blocked mission.");
            Equal(independent ? 1 : 0, result.InstalledPackages);
            Equal(independent ? 1 : 0, result.UpdatedLayouts);
            f.AssertSnapshot(before, AppxMissionFolder);
            True(result.Warnings.Any(w => w.Contains(AppxMissionFolder, StringComparison.Ordinal) && w.Contains(Path.GetFileName(relative), StringComparison.Ordinal)), "Blocked cumulative file was not named.");
            True(result.Warnings.Any(w => w.Contains("Mission index refresh deferred", StringComparison.Ordinal)), "Partial operation refreshed the mission index.");
            var receipts = PackageInstallReceipts.Read(f.Data, f.Community);
            Equal(independent ? 1 : 0, receipts.Count);
            False(PackageIntegrityOverrides.Read(f.Data, f.Community).Keys.Any(key => key.StartsWith(AppxMissionFolder + "/", StringComparison.OrdinalIgnoreCase)), "Untouched cumulative files received new receipts.");
            False(engine.HasPendingTransactions, "Successful partial commit left pending recovery.");
            if (independent) Equal("incoming-valid", File.ReadAllText(Path.Combine(f.Community, "good", "data.txt")));

            // The same reviewed sources may be retried after the original becomes readable.
            using var retry = new InstallerEngine { DataStorageRoot = f.Data };
            var retried = retry.InstallAsync(request, new InstallPhaseCapture(), CancellationToken.None).GetAwaiter().GetResult();
            True(retried.Success, "Readable cumulative original could not be retried.");
            Equal(File.ReadAllText(source), File.ReadAllText(Path.Combine(f.Community, AppxMissionFolder, AppxMissionJson)));
        }
    }

    private static void AppxCumulativeConnectedPackages()
    {
        using var f = new AppxInstallFixture(); var source = AppxCumulativeSource(f);
        var target = Path.GetFullPath(Path.Combine(f.Community, AppxMissionFolder, AppxMissionJson));
        var before = f.Snapshot(AppxMissionFolder); var connected = f.Snapshot("connected"); var inspected = false;
        using var engine = new InstallerEngine
        {
            DataStorageRoot = f.Data,
            OpenPackageOriginal = path =>
            {
                if (!path.Equals(target, StringComparison.OrdinalIgnoreCase)) return File.OpenRead(path);
                inspected = true; throw new IOException("APPX cumulative fixture", unchecked((int)0x80070199));
            },
            TransactionCheckpoint = point =>
            {
                if (point.StartsWith("written:", StringComparison.Ordinal))
                    True(inspected, "Connected merge began before cumulative original preflight.");
            }
        };
        var packages = new[] { f.Package("joined", AppxMissionFolder, "connected"), f.Package("overlay", "connected"), f.Package("valid", "good") };
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, packages,
            CumulativeUpdate: engine.InspectAndrewUpdate(source)), new InstallPhaseCapture(), CancellationToken.None).GetAwaiter().GetResult();
        False(result.Success, "Connected cumulative block was reported as complete.");
        Equal(1, result.InstalledPackages); Equal(1, result.UpdatedLayouts);
        f.AssertSnapshot(before, AppxMissionFolder); f.AssertSnapshot(connected, "connected");
        Equal("incoming-valid", File.ReadAllText(Path.Combine(f.Community, "good", "data.txt")));
        var receipts = PackageInstallReceipts.Read(f.Data, f.Community);
        True(receipts.Count == 1 && receipts.ContainsKey("valid"), "Connected blocked archives received false receipts.");
        False(engine.HasPendingTransactions, "Connected partial commit left pending recovery.");
    }

    private static void AppxCumulativeRejectsOtherReadErrors()
    {
        using var f = new AppxInstallFixture(); var source = AppxCumulativeSource(f);
        var target = Path.GetFullPath(Path.Combine(f.Community, AppxMissionFolder, AppxMissionJson));
        var before = f.Snapshot();
        using var engine = new InstallerEngine
        {
            DataStorageRoot = f.Data,
            OpenPackageOriginal = path => path.Equals(target, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("cumulative sharing fixture", unchecked((int)0x80070020)) : File.OpenRead(path)
        };
        try
        {
            engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("valid", "good")],
                CumulativeUpdate: engine.InspectAndrewUpdate(source)), new InstallPhaseCapture(), CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("Non-APPX cumulative original failure was ignored.");
        }
        catch (InstallerException error) when (error.Code == "INST-010")
        { Equal(unchecked((int)0x80070020), error.InnerException!.HResult); }
        f.AssertSnapshot(before); Equal(0, PackageInstallReceipts.Read(f.Data, f.Community).Count);
        False(engine.HasPendingTransactions, "Preflight rejection left pending recovery.");
    }

    private sealed class PreflightReadProbe(Stream input, Action<int> afterRead) : Stream
    {
        internal int Reads { get; private set; }
        internal bool WasDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => input.Length;
        public override long Position { get => input.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        { var read = input.Read(buffer, offset, Math.Min(count, 1024)); afterRead(++Reads); return read; }
        public override int Read(Span<byte> buffer)
        { var read = input.Read(buffer[..Math.Min(buffer.Length, 1024)]); afterRead(++Reads); return read; }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        { if (disposing) { WasDisposed = true; input.Dispose(); } base.Dispose(disposing); }
    }

    private static void OriginalPreflightCancellationIsBounded()
    {
        using var f = new AppxInstallFixture(); File.WriteAllBytes(f.Protected, new byte[4 * 1024 * 1024]);
        var before = f.Snapshot(); using var cancelled = new CancellationTokenSource(); PreflightReadProbe? probe = null;
        using var engine = new InstallerEngine
        {
            DataStorageRoot = f.Data,
            OpenPackageOriginal = path => path.Equals(f.Protected, StringComparison.OrdinalIgnoreCase)
                ? probe = new(File.OpenRead(path), count => { if (count == 1) cancelled.Cancel(); }) : File.OpenRead(path)
        };
        try
        {
            engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("blocked", "blocked"), f.Package("valid", "good")]),
                new InstallPhaseCapture(), cancelled.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("Cancelled original inspection completed.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        True(probe is { Reads: <= 1, WasDisposed: true }, "Cancellation kept reading the current original: " + probe?.Reads);
        Console.WriteLine("MEASURE cancelled original reads=" + probe!.Reads + "; disposed=" + probe.WasDisposed);
        f.AssertSnapshot(before); Equal(0, PackageInstallReceipts.Read(f.Data, f.Community).Count);
        False(engine.HasPendingTransactions, "Cancelled read left pending recovery.");
    }

    private static void OriginalPreflightHandlesMidReadAppx()
    {
        using var f = new AppxInstallFixture(); File.WriteAllBytes(f.Protected, new byte[8192]);
        var before = f.Snapshot("blocked"); var connected = f.Snapshot("connected"); PreflightReadProbe? probe = null;
        using var engine = new InstallerEngine
        {
            DataStorageRoot = f.Data,
            OpenPackageOriginal = path => path.Equals(f.Protected, StringComparison.OrdinalIgnoreCase)
                ? probe = new(File.OpenRead(path), count => { if (count == 2) throw new IOException("mid-read APPX fixture", unchecked((int)0x80070199)); }) : File.OpenRead(path)
        };
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community,
            [f.Package("both", "blocked", "connected"), f.Package("overlay", "connected"), f.Package("valid", "good")]),
            new InstallPhaseCapture(), CancellationToken.None).GetAwaiter().GetResult();
        False(result.Success, "Mid-read APPX blockage was reported complete."); Equal(1, result.InstalledPackages);
        True(probe is { Reads: 2, WasDisposed: true }, "Failed original stream was retained or read past failure.");
        f.AssertSnapshot(before, "blocked"); f.AssertSnapshot(connected, "connected");
        Equal("incoming-valid", File.ReadAllText(Path.Combine(f.Community, "good", "data.txt")));
        var receipts = PackageInstallReceipts.Read(f.Data, f.Community);
        True(receipts.Count == 1 && receipts.ContainsKey("valid"), "Blocked group received false receipts.");
        True(engine.DiagnosticText.Contains("OriginalPreflight/SHA256", StringComparison.Ordinal) && engine.DiagnosticText.Contains("0x80070199", StringComparison.Ordinal), "Mid-read operation/path/HResult disappeared.");
        False(engine.HasPendingTransactions, "Partial install left pending recovery.");
    }

    private sealed class InstallPhaseCapture : IProgress<InstallerProgress>
    {
        internal readonly List<string> Phases = [];
        internal bool ThrowOnRollback { get; init; }
        public void Report(InstallerProgress value)
        {
            Phases.Add(value.Phase);
            if (ThrowOnRollback && value.Phase == "Rollback") throw new IOException("progress observer fixture failure");
        }
    }

    private static void InstallationPhaseSequence()
    {
        using var f = new AppxInstallFixture();
        Directory.CreateDirectory(Path.Combine(f.Community, "hpg-airbus-h145"));
        using var engine = new InstallerEngine { DataStorageRoot = f.Data };
        var progress = new InstallPhaseCapture();
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("valid", "good")]), progress, CancellationToken.None).GetAwaiter().GetResult();
        True(result.Success, "Unblocked package installation failed.");
        var last = -1;
        foreach (var phase in new[] { "Validation", "DiskSpace", "Staging", "Extraction", "Originals", "Merge", "Layouts", "MissionIndex", "Verification", "Commit", "Completed" })
        {
            var index = progress.Phases.IndexOf(phase);
            True(index > last, "Missing or unordered installation phase: " + phase); last = index;
        }
    }

    private static void AppxPreflightIgnoresUnrelatedFiles()
    {
        using var f = new AppxInstallFixture();
        Directory.CreateDirectory(Path.Combine(f.Community, "hpg-airbus-h145"));
        var notes = Path.Combine(f.Community, "good", "personal-notes.txt"); File.WriteAllText(notes, "keep exactly");
        using var engine = new InstallerEngine { DataStorageRoot = f.Data };
        using (var locked = new FileStream(notes, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("valid", "good")]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            True(result.Success, "Unrelated locked notes blocked an independent installation.");
        }
        Equal("keep exactly", File.ReadAllText(notes));
    }

    private static void InstallRollbackProgressCannotBlockRecovery()
    {
        foreach (var throwOnRollback in new[] { false, true })
        {
            using var f = new AppxInstallFixture(); var before = f.Snapshot();
            using var engine = new InstallerEngine { DataStorageRoot = f.Data,
                TransactionCheckpoint = point => { if (point == "written:good/data.txt") throw new IOException("late write fixture"); } };
            var progress = new InstallPhaseCapture { ThrowOnRollback = throwOnRollback };
            try
            {
                engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [f.Package("valid", "good")]), progress, CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("Late failure was swallowed.");
            }
            catch (InstallerException error) when (error.Code == "INST-010")
            { True(error.InnerException?.Message == "late write fixture", "Progress failure hid the original install error."); }
            True(progress.Phases.Contains("Rollback"), "Rollback was silent.");
            f.AssertSnapshot(before); False(engine.HasPendingTransactions, "Progress failure prevented recovery.");
        }
    }

    private static void MissionRollbackProgressCannotBlockRecovery()
    {
        const string folder = "hpg-airbus-h145-z-andrew-mission-pack";
        const string relative = "hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json";
        foreach (var stable in new[] { false, true })
        {
            using var f = new AppxInstallFixture(); CreateAndrewTestCommunity(f.Root);
            File.WriteAllText(Path.Combine(f.Community, folder, relative), CreateAndrewJson("0.99634", "1.1", "(BETA)"));
            var source = Path.Combine(f.Root, stable ? "stable.zip" : "everywhere_all.json");
            var incoming = CreateAndrewJson("0.99634", "1.2", "(BETA)");
            if (stable) CreateZip(source, new Dictionary<string, string>
            { [folder + "/manifest.json"] = "{}", [folder + "/layout.json"] = "{}", [folder + "/" + relative] = incoming });
            else File.WriteAllText(source, incoming);
            var before = f.Snapshot();
            using var engine = new InstallerEngine { DataStorageRoot = f.Data,
                TransactionCheckpoint = point => { if (point == "written:" + folder + "/" + relative) throw new IOException("late mission fixture"); } };
            var progress = new InstallPhaseCapture { ThrowOnRollback = true };
            var update = engine.InspectAndrewUpdate(source);
            try
            {
                engine.InstallAndrewUpdateAsync(new(f.Community, update), progress, CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("Mission failure was swallowed.");
            }
            catch (InstallerException error) when (error.Code == "ANDREW-005")
            { True(error.InnerException?.Message == "late mission fixture", "Progress failure hid the mission failure."); }
            True(progress.Phases.Contains("Rollback"), "Mission rollback was silent.");
            f.AssertSnapshot(before); False(engine.HasPendingTransactions, "Progress failure blocked mission recovery.");
        }
    }
}
