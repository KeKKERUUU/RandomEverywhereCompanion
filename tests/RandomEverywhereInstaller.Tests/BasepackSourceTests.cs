using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunBasepackSourceTests()
    {
        RunBasepackResumeTests();
        Run("Complete Basepack tree preserves every path and rejects unsafe entries", CompleteBasepackTreeContract);
        Run("Basepack updates fourteen models XML and duplicate filenames with existing casing", CompleteBasepackUpdate);
        Run("Complete Basepack rollback restores XML and removes owned new directories", CompleteBasepackRollback);
        Run("Complete Basepack blocks simulator writes", CompleteBasepackSimulatorGuard);
        RunWindows("First Basepack installation uses a verified repository archive", CompleteBasepackFirstInstall);
        RunWindows("Basepack archive cancellation and hash failures preserve data and retry", CompleteBasepackDownloadFailure);
        Run("Missing Basepack and legacy sources return a nonfatal state", CompleteBasepackNoSource);
        Run("Complete Basepack crash recovery replays nested paths and directory ownership", CompleteBasepackCrashRecovery);
        RunWindows("Complete Basepack can compare and back up EFS source files", CompleteBasepackEfs, "Requires Windows EFS; runs in Windows CI.");
        RunWindows("Running simulator permits only cumulative mission writes, not package installs", MissionOnlySimulatorBoundary);
    }

    private sealed class CompleteBasepackFixture : IDisposable
    {
        internal string Root { get; }
        private readonly bool _ownsRoot;
        internal string Community => Path.Combine(Root, "Community");
        internal string Package => Path.Combine(Community, MissionSoundCheck.PackFolder);
        internal string Data => Path.Combine(Root, "data");
        internal string Backups => Path.Combine(Data, "Backups", "Sounds");
        internal string Commit { get; } = new('b', 40);
        internal Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        internal List<string> Requested { get; } = [];
        internal HttpClient Client { get; }
        internal BasepackSoundUpdateService Service { get; }
        internal bool Running, EmptySource, Tamper;
        internal Action<string>? RequestedFile;
        internal string XmlPath { get; } = "Simobjects/Airplanes/hpg-airbus-h145-ems/Sound/sound.xml";
        internal CompleteBasepackFixture(bool installed = true, bool expanded = false, string? existingRoot = null)
        {
            Root = existingRoot ?? CreateTemporaryDirectory(); _ownsRoot = existingRoot is null;
            Directory.CreateDirectory(Community);
            if (installed) Directory.CreateDirectory(Package);
            Files["manifest.json"] = "{\"package_version\":\"0.997\",\"title\":\"Random and Everywhere\",\"total_package_size\":\"0\"}"u8.ToArray();
            Files["README.md"] = "authored source notice"u8.ToArray();
            for (var index = 0; index < 14; index++)
            {
                var model = index == 0 ? "hpg-airbus-h145-ems" : "object-" + index;
                var folder = index == 0 ? "Sound" : index >= 12 ? "soundai" : "Soundai";
                var prefix = "Simobjects/Airplanes/" + model + "/" + folder + "/";
                Files[prefix + "same.wav"] = Encoding.UTF8.GetBytes("distinct model audio " + index);
                Files[prefix + (index == 0 ? "sound.xml" : "soundai.xml")] = Encoding.UTF8.GetBytes(index == 0
                    ? "<Sounds>" + string.Join("", Enumerable.Range(1, 7).Select(n => "<Sound LocalVar=\"CRYANDREW" + n + "\" FileName=\"AND.crash." + n + ".wav\"/>")) + "</Sounds>"
                    : "<Sounds><Sound FileName=\"same.wav\"/></Sounds>");
            }
            for (var index = 1; index <= 7; index++) Files["Simobjects/Airplanes/hpg-airbus-h145-ems/Sound/AND.crash." + index + ".wav"] = Encoding.UTF8.GetBytes("crash " + index);
            for (var index = 0; expanded && Files.Count < 323; index++) Files["Simobjects/Airplanes/hpg-airbus-h145-ems/Sound/extra-" + index + ".wav"] = Encoding.UTF8.GetBytes("extra " + index);
            Client = new(new StubHandler(url =>
            {
                Requested.Add(url);
                if (url == "https://commit60.test/") return JsonSerializer.SerializeToUtf8Bytes(new { sha = Commit });
                if (url == "https://tree60.test/" + Commit) return Encoding.UTF8.GetBytes(Tree());
                var prefix = "https://raw60.test/" + Commit + "/basepack/";
                if (!url.StartsWith(prefix, StringComparison.Ordinal)) return null;
                var relative = Uri.UnescapeDataString(url[prefix.Length..]); RequestedFile?.Invoke(relative);
                return Files.TryGetValue(relative, out var bytes) ? Tamper ? "wrong source bytes"u8.ToArray() : bytes : null;
            }));
            Service = new(Client, "https://tree60.test/{commit}", "https://raw60.test/", "https://commit60.test/") { SimulatorRunning = () => Running };
        }
        internal string Tree() => JsonSerializer.Serialize(new { sha = Commit, truncated = false,
            tree = EmptySource ? [] : Files.Select(pair => new { path = "basepack/" + pair.Key, type = "blob", mode = "100644", size = pair.Value.Length, sha = GitBlob(pair.Value) }).ToArray() });
        internal string Local(string path) => Path.Combine(Package, path.Replace('/', Path.DirectorySeparatorChar));
        internal void Put(string path, byte[] bytes) { var target = Local(path); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, bytes); }
        internal BasepackSoundPlan Plan() => Service.PlanAsync(Community, CancellationToken.None).GetAwaiter().GetResult();
        internal BasepackSoundResult Apply(BasepackSoundPlan plan, IProgress<InstallerProgress>? progress = null, CancellationToken token = default)
            => Service.ApplyAsync(Community, plan, Backups, Data, true, progress, token).GetAwaiter().GetResult();
        public void Dispose() { Client.Dispose(); if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private static void CompleteBasepackTreeContract()
    {
        using var f = new CompleteBasepackFixture(expanded: true);
        var parsed = BasepackSoundUpdateService.ParseTree(f.Tree()); Equal(323, parsed.Files.Count);
        Equal(14, parsed.Files.Count(file => file.Name.EndsWith("/same.wav", StringComparison.Ordinal)));
        True(parsed.Files.All(file => file.SourcePath == "basepack/" + file.Name), "Raw source casing was not retained");
        foreach (var (path, mode, type) in new[] { ("basepack/../outside.wav", "100644", "blob"), ("basepack//absolute.wav", "100644", "blob"),
            ("basepack/C:/outside.wav", "100644", "blob"), ("basepack/CON.xml", "100644", "blob"),
            ("basepack/symlink.wav", "120000", "blob"), ("basepack/submodule", "160000", "commit"), ("basepack/hpgmission/mission.json", "100644", "blob") })
        {
            var tree = JsonSerializer.Serialize(new { tree = new[] { new { path, mode, type, size = 1, sha = new string('a', 40) } } });
            var blocked = false; try { BasepackSoundUpdateService.ParseTree(tree); } catch (InvalidDataException) { blocked = true; }
            True(blocked, "Unsafe Basepack entry accepted: " + path);
        }
        var budget = JsonSerializer.Serialize(new { tree = Enumerable.Range(0, 323).Select(index => new { path = "basepack/f" + index + ".wav", type = "blob", mode = "100644", size = 766000, sha = new string('a', 40) }) });
        Equal(323, BasepackSoundUpdateService.ParseTree(budget).Files.Count);
    }

    private static void CompleteBasepackUpdate()
    {
        using var f = new CompleteBasepackFixture();
        var oldXml = "<Sounds>original user XML</Sounds>"u8.ToArray();
        f.Put(f.XmlPath.Replace("Simobjects/", "SimObjects/", StringComparison.Ordinal), oldXml);
        f.Put("personal.wav", "do not touch"u8.ToArray());
        var plan = f.Plan(); Equal(f.Files.Count - 1, plan.Missing.Count); Equal(1, plan.Changed.Count);
        var progress = new List<double>(); var result = f.Apply(plan, progress: new SynchronousInstallerProgress(value => progress.Add(value.OverallPercent)));
        Equal(f.Files.Count - 1, result.Added); Equal(1, result.Replaced); True(File.Exists(result.BackupPath!), "XML was not backed up");
        using (var zip = ZipFile.OpenRead(result.BackupPath!))
        { var entry = zip.GetEntry(f.XmlPath)!; using var input = entry.Open(); using var copy = new MemoryStream(); input.CopyTo(copy); True(copy.ToArray().SequenceEqual(oldXml), "XML backup bytes changed"); }
        foreach (var (relative, bytes) in f.Files)
        {
            // The existing destination deliberately uses SimObjects, while the
            // source uses Simobjects. Read the preserved destination spelling on
            // case-sensitive development hosts as well as Windows.
            var installed = relative.Replace("Simobjects/", "SimObjects/", StringComparison.Ordinal);
            True(File.ReadAllBytes(f.Local(installed)).SequenceEqual(bytes), "Installed wrong bytes: " + relative);
        }
        Equal("do not touch", File.ReadAllText(f.Local("personal.wav")));
        True(Directory.EnumerateDirectories(f.Package).Any(path => Path.GetFileName(path) == "SimObjects"), "Existing folder casing was replaced");
        True(InstallerEngine.TryValidateGeneratedLayout(f.Local("layout.json"), out var reason), reason);
        Equal(0, f.Plan().Count); Equal(100d, progress.Last());
    }

    private static void CompleteBasepackRollback()
    {
        using var f = new CompleteBasepackFixture(); f.Put(f.XmlPath, "<Sounds>original</Sounds>"u8.ToArray());
        var original = Directory.GetFiles(f.Package, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
        var dirs = Directory.GetDirectories(f.Package, "*", SearchOption.AllDirectories).Order().ToArray();
        var plan = f.Plan(); f.Service.Checkpoint = point => { if (point == "layout") throw new IOException("fixture post-layout failure"); };
        var failed = false; try { f.Apply(plan); } catch (IOException) { failed = true; }
        True(failed, "Injected failure ignored");
        True(original.Keys.Order().SequenceEqual(Directory.GetFiles(f.Package, "*", SearchOption.AllDirectories).Order()), "Rollback left installed files");
        foreach (var (path, bytes) in original) True(bytes.SequenceEqual(File.ReadAllBytes(path)), "Rollback changed XML");
        True(dirs.SequenceEqual(Directory.GetDirectories(f.Package, "*", SearchOption.AllDirectories).Order()), "Rollback left owned model directories");
        False(BasepackSoundUpdateService.HasPendingRecovery(f.Data), "Rollback did not finish");
    }

    private static void CompleteBasepackSimulatorGuard()
    {
        using var f = new CompleteBasepackFixture(); var plan = f.Plan(); f.Running = true;
        var blocked = false; try { f.Apply(plan); } catch (InstallerException error) when (error.Code == "SIM-004") { blocked = true; }
        True(blocked && !Directory.EnumerateFileSystemEntries(f.Package).Any(), "Simulator guard permitted Basepack mutation");
    }

    private static void CompleteBasepackFirstInstall()
    {
        // The ordinary integration case retains all 14 models, repeated basenames,
        // XML, manifest/README and seven crash WAVs. Bulk copies add IO volume,
        // not new content classes; the full 323-file install remains in --stress.
        // CompleteBasepackTreeContract always checks 323 entries and their budget.
        using var f = new CompleteBasepackFixture(installed: false, expanded: TestRun.Stress);
        Equal(TestRun.Stress ? 323 : 37, f.Files.Count);
        var json = Path.Combine(f.Root, "everywhere_all.json"); File.WriteAllText(json, "{\"id\":\"HEMSRandE\",\"title\":\"HEMS RANDOM AND EVERYWHERE MISSIONS 0.997 169.82\"}");
        var archive = Path.Combine(f.Root, "HPG-H145-Andrew-Mission-Pack.zip"); var progress = new List<double>();
        True(f.Service.DownloadPackageAsync(json, archive, new SynchronousInstallerProgress(value => progress.Add(value.OverallPercent)), CancellationToken.None).GetAwaiter().GetResult(), "Complete source not downloaded");
        Equal(100d, progress.Last()); False(Directory.Exists(f.Package), "Download wrote Community before approval");
        using (var zip = ZipFile.OpenRead(archive)) Equal(f.Files.Count + 2, zip.Entries.Count);
        using var engine = new InstallerEngine("RE-Basepack60") { DataStorageRoot = f.Data };
        Directory.CreateDirectory(Path.Combine(f.Community, "hpg-airbus-h145", "html_ui", "HPGH145-Data"));
        var scans = engine.ScanPackagesAsync([archive], SimulatorType.Msfs2024, new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult();
        var primary = scans.Single(item => item.Definition.Id == "ANDREW_MISSION_PACK"); True(primary.CanInstall, primary.Detail ?? "Repository archive not installable");
        var result = engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [primary], AllowMissingRequired: true), new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult();
        True(result.Success && !result.RolledBack, string.Join("; ", result.Warnings));
        foreach (var file in f.Files.Keys.Where(path => path != "manifest.json")) True(File.ReadAllBytes(f.Local(file)).SequenceEqual(f.Files[file]), "Fresh installation lost: " + file);
        True(InstallerEngine.TryValidateGeneratedLayout(f.Local("layout.json"), out var reason), reason);
        True(f.Requested.All(url => !url.Contains("flightsim.to", StringComparison.Ordinal)), "Fresh Basepack used fs.to");
    }

    private static void CompleteBasepackDownloadFailure()
    {
        using var f = new CompleteBasepackFixture(installed: false);
        var json = Path.Combine(f.Root, "mission.json"); File.WriteAllText(json, "{}"); var archive = Path.Combine(f.Root, "out.zip");
        using var cancellation = new CancellationTokenSource(); f.RequestedFile = _ => cancellation.Cancel();
        var cancelled = false; try { f.Service.DownloadPackageAsync(json, archive, null, cancellation.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
        True(cancelled && !File.Exists(archive) && !File.Exists(archive + ".partial") && !Directory.Exists(f.Package), "Cancellation left partial or installed data");
        f.RequestedFile = null; f.Tamper = true;
        var rejected = false; try { f.Service.DownloadPackageAsync(json, archive, null, CancellationToken.None).GetAwaiter().GetResult(); } catch (InvalidDataException) { rejected = true; }
        True(rejected && !File.Exists(archive) && !File.Exists(archive + ".partial"), "Hash failure published a package");
        f.Tamper = false; True(f.Service.DownloadPackageAsync(json, archive, null, CancellationToken.None).GetAwaiter().GetResult(), "Cancelled download could not retry");
        var original = File.ReadAllBytes(archive); rejected = false;
        try { f.Service.DownloadPackageAsync(json, archive, null, CancellationToken.None).GetAwaiter().GetResult(); } catch (IOException) { rejected = true; }
        True(rejected && original.SequenceEqual(File.ReadAllBytes(archive)), "A pre-existing archive was overwritten");
        var cache = RandomEverywhereInstaller.Infrastructure.Updates.MissionDownloadCache.Create(f.Community, 1, f.Data);
        var foreign = cache.PackageArchivePath; File.WriteAllText(foreign, "not generated by this cache"); cache.Dispose();
        Equal("not generated by this cache", File.ReadAllText(foreign));
    }

    private static void CompleteBasepackNoSource()
    {
        using var f = new CompleteBasepackFixture { EmptySource = true };
        var plan = f.Plan(); False(plan.SourceAvailable, "Missing source reported as up to date"); Equal(0, plan.Count);
    }

    private static int BasepackSourceCrashChild(string root, string checkpoint)
    {
        if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(root, "basepack-source.fixture"))) return 3;
        using var f = new CompleteBasepackFixture(existingRoot: root);
        f.Service.Checkpoint = point => { if (point == checkpoint) { Console.WriteLine("BASEPACK-READY"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); } };
        f.Apply(f.Plan()); return 4;
    }

    private static void CompleteBasepackCrashRecovery()
    {
        foreach (var point in new[] { "sound:4", "layout" })
        {
            using var f = new CompleteBasepackFixture(); f.Put(f.XmlPath, "<Sounds>retain original</Sounds>"u8.ToArray());
            File.WriteAllText(Path.Combine(f.Root, "basepack-source.fixture"), "owned process test");
            var original = File.ReadAllBytes(f.Local(f.XmlPath));
            var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
            info.ArgumentList.Add(typeof(Program).Assembly.Location); info.ArgumentList.Add("--basepack-source-crash"); info.ArgumentList.Add(f.Root); info.ArgumentList.Add(point);
            using (var child = System.Diagnostics.Process.Start(info)!)
            {
                try
                {
                    var ready = child.StandardOutput.ReadLineAsync();
                    True(ready.Wait(TimeSpan.FromSeconds(30)) && ready.Result == "BASEPACK-READY", "Nested Basepack child never reached " + point);
                    child.Kill(true); True(child.WaitForExit(10000), "Owned Basepack child did not terminate");
                }
                finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(10000); } }
            }
            True(BasepackSoundUpdateService.HasPendingRecovery(f.Data), "Terminated update had no durable recovery");
            Equal(1, BasepackSoundUpdateService.RecoverPending(f.Community, f.Data, () => false));
            True(original.SequenceEqual(File.ReadAllBytes(f.Local(f.XmlPath))), "Restarted recovery lost XML bytes");
            Equal(1, Directory.GetFiles(f.Package, "*", SearchOption.AllDirectories).Length);
            Equal(0, BasepackSoundUpdateService.RecoverPending(f.Community, f.Data, () => false));
        }
    }

    private static void CompleteBasepackEfs()
    {
        if (OperatingSystem.IsWindows()) CompleteBasepackEfsWindows();
        else throw new TestRun.UnavailableException("Requires Windows EFS.");
    }

    private static void MissionOnlySimulatorBoundary()
    {
        using var f = new CompleteBasepackFixture();
        f.Put("manifest.json", f.Files["manifest.json"]); f.Put("layout.json", "{\"content\":[]}"u8.ToArray());
        const string relative = "hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json";
        f.Put(relative, Encoding.UTF8.GetBytes(CreateAndrewJson("1", "2", "original")));
        Directory.CreateDirectory(Path.Combine(f.Community, "hpg-airbus-h145", "html_ui", "HPGH145-System"));
        var incoming = Path.Combine(f.Root, "incoming.json"); File.WriteAllText(incoming, CreateAndrewJson("1", "3", "new mission"));
        using var engine = new InstallerEngine("RE-Mission60") { DataStorageRoot = f.Data, SimulatorRunning = () => true };
        var inspection = engine.InspectAndrewUpdate(incoming);
        var result = engine.InstallAndrewUpdateAsync(new(f.Community, inspection), new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult();
        True(result.Success && !result.RolledBack, "Cumulative mission update still blocks on the simulator");
        True(File.ReadAllBytes(incoming).SequenceEqual(File.ReadAllBytes(f.Local(relative))), "Mission bytes were not updated");
        File.WriteAllText(incoming, CreateAndrewJson("1", "4", "locked retry"));
        var next = engine.InspectAndrewUpdate(incoming); var before = File.ReadAllBytes(f.Local(relative));
        var retryable = false;
        using (var locked = new FileStream(f.Local(relative), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { engine.InstallAndrewUpdateAsync(new(f.Community, next), new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InstallerException error) when (error.Code == "ANDREW-005") { retryable = true; }
        }
        True(retryable && before.SequenceEqual(File.ReadAllBytes(f.Local(relative))), "Locked mission was overwritten or reported as SIM-004");
        True(engine.InstallAndrewUpdateAsync(new(f.Community, next), new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult().Success,
            "Locked mission could not retry after the lock cleared");
        File.WriteAllText(incoming, CreateAndrewJson("1", "5", "scope rejection")); next = engine.InspectAndrewUpdate(incoming);
        before = File.ReadAllBytes(f.Local(relative)); var rejectedExtra = false;
        try
        {
            engine.InstallAndrewUpdateAsync(new(f.Community, next), new SynchronousInstallerProgress(value =>
            {
                if (value.Phase != "Merge") return;
                var stage = Directory.GetDirectories(engine.SessionDirectory, "Staging", SearchOption.AllDirectories).Single();
                File.WriteAllText(Path.Combine(stage, MissionSoundCheck.PackFolder, "unplanned.wav"), "not an approved mission write");
            }), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (InstallerException error) when (error.Code == "ANDREW-005") { rejectedExtra = true; }
        True(rejectedExtra && !File.Exists(f.Local("unplanned.wav")) && before.SequenceEqual(File.ReadAllBytes(f.Local(relative))),
            "Mission-only mode authorized an unrelated file or lost the previous JSON");
        var blocked = false;
        try { engine.InstallAsync(new(SimulatorType.Msfs2024, f.Community, [], AllowMissingRequired: true), new SynchronousInstallerProgress(_ => { }), CancellationToken.None).GetAwaiter().GetResult(); }
        catch (InstallerException error) when (error.Code == "SIM-004") { blocked = true; }
        True(blocked, "Package installation lost the simulator guard");
        var backup = Path.Combine(f.Data, "scope-test");
        var transaction = new InstallTransaction(f.Community, backup, new InstallerLog("RE-Scope60"), dataRoot: f.Data) { AllowedFile = _ => false };
        blocked = false;
        try { transaction.CaptureFile(f.Local(relative)); } catch (IOException) { blocked = true; }
        True(blocked, "Mission-only file scope was not enforced before capture/write");
        transaction.Rollback();
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CompleteBasepackEfsWindows()
    {
        using var f = new CompleteBasepackFixture(); var original = "<Sounds>encrypted original</Sounds>"u8.ToArray(); f.Put(f.XmlPath, original);
        try { File.Encrypt(f.Local(f.XmlPath)); }
        catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        { throw new TestRun.UnavailableException("EFS is unavailable on this test volume: " + error.GetType().Name); }
        True(File.GetAttributes(f.Local(f.XmlPath)).HasFlag(FileAttributes.Encrypted), "EFS fixture is not encrypted");
        var plan = f.Plan(); True(plan.Changed.Any(file => file.Name == f.XmlPath), "Encrypted XML was not compared");
        var result = f.Apply(plan);
        using var zip = ZipFile.OpenRead(result.BackupPath!); using var input = zip.GetEntry(f.XmlPath)!.Open(); using var copy = new MemoryStream(); input.CopyTo(copy);
        True(copy.ToArray().SequenceEqual(original), "Encrypted original was not backed up as readable bytes");
        Console.WriteLine("INFO EFS Basepack compare/update/backup exercised on encrypted file.");
    }
}
