using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record DebugCleanupResult(int DeletedFiles, string? BackupPath);

/// <summary>What a cleanup of the mission work folder may remove; All overrides the others.</summary>
[Flags]
public enum WorkCleanup
{
    None = 0, Debug = 1, Presets = 2, Profiles = 4, Global = 8, All = 16
}

/// <summary>Deletes only recognized debug snapshots after a verified backup.</summary>
public static class CompanionWorkFolderService
{
    /// <summary>What the search for the work folder looked at: the folders found, the places searched, the ones that do not exist and the candidates that were refused (and why).</summary>
    public sealed record WorkFolderDiscovery(IReadOnlyList<string> Found, IReadOnlyList<string> Searched, IReadOnlyList<string> Missing, IReadOnlyList<string> Refused);

    /// <summary>The result of the last search in this run, for the message shown when no folder is found.</summary>
    public static WorkFolderDiscovery? LastDiscovery { get; private set; }

    public static IReadOnlyList<string> FindWorkFolders() => Discover().Found;

    /// <summary>Mission packages (hpg-*) the last search found whose work folder does not exist yet: the mission creates it the first time it runs in the simulator.</summary>
    public static IReadOnlyList<string> LastPackagesWithoutWork { get; private set; } = [];

    /// <summary>Which simulator a work folder belongs to, from the profile it lives in (Store package or roaming folder), or null when it cannot be told. MSFS 2024 keeps the MSFS2020 sub-folder for 2020-style packages, so the sub-folder name proves nothing.</summary>
    public static RandomEverywhereInstaller.Core.Models.SimulatorType? EditionOf(string workPath)
    {
        var full = workPath.Replace('/', '\\');
        if (full.Contains("\\Microsoft.Limitless", StringComparison.OrdinalIgnoreCase) || full.Contains("\\Microsoft Flight Simulator 2024\\", StringComparison.OrdinalIgnoreCase))
            return RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024;
        if (full.Contains("\\Microsoft.FlightSimulator_", StringComparison.OrdinalIgnoreCase) || full.Contains("\\Microsoft Flight Simulator\\", StringComparison.OrdinalIgnoreCase))
            return RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020;
        return null;
    }

    /// <summary>The work folder of the chosen simulator among the ones found, the most recently written first; null when none belongs to it.</summary>
    public static string? FirstFor(IEnumerable<string> folders, RandomEverywhereInstaller.Core.Models.SimulatorType simulator) =>
        folders.FirstOrDefault(folder => EditionOf(folder) == simulator);

    /// <summary>
    /// Looks for the mission work folders (…\WASM\&lt;simulator&gt;\hpg-*\work) of the Store editions (any Microsoft.FlightSimulator_* / Microsoft.Limitless_* package) and of the
    /// Steam/other editions under the roaming profile. Where the usual layout gives nothing the root is searched a few levels deeper, so an unusual nesting does not hide the folder.
    /// A candidate behind a junction or link is never used (cleanup must not follow links) but is reported, so the person can see why it was left out.
    /// </summary>
    public static WorkFolderDiscovery Discover() =>
        Discover(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static WorkFolderDiscovery Discover(string local, string roaming)
    {
        var roots = new List<string>
        {
            Path.Combine(local, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalState", "WASM"),
            Path.Combine(local, "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalState", "WASM"),
            Path.Combine(roaming, "Microsoft Flight Simulator", "WASM"),
            Path.Combine(roaming, "Microsoft Flight Simulator 2024", "WASM")
        };
        try
        {
            var packages = Path.Combine(local, "Packages");
            if (Directory.Exists(packages))
                foreach (var package in Directory.EnumerateDirectories(packages).Where(path => Path.GetFileName(path).StartsWith("Microsoft.FlightSimulator", StringComparison.OrdinalIgnoreCase) ||
                             Path.GetFileName(path).StartsWith("Microsoft.Limitless", StringComparison.OrdinalIgnoreCase)))
                    roots.Add(Path.Combine(package, "LocalState", "WASM"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        roots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var found = new List<string>();
        var refused = new List<string>();
        var anchors = new[] { local, roaming };
        var pending = new List<string>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            var before = found.Count;
            try
            {
                foreach (var simulator in Directory.EnumerateDirectories(root))
                foreach (var package in Directory.EnumerateDirectories(simulator, "hpg-*"))
                    Consider(Path.Combine(package, "work"), found, refused, anchors, pending);
                foreach (var package in Directory.EnumerateDirectories(root, "hpg-*"))
                    Consider(Path.Combine(package, "work"), found, refused, anchors, pending);
                if (found.Count == before)
                    foreach (var work in DeepWorkFolders(root, 5)) Consider(work, found, refused, anchors, pending);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        // The folder where the mission wrote its tables most recently comes first.
        var ordered = found.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(LastTableWrite).ToArray();
        var result = new WorkFolderDiscovery(ordered, roots.Where(Directory.Exists).ToArray(), roots.Where(path => !Directory.Exists(path)).ToArray(),
            refused.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        LastDiscovery = result;
        LastPackagesWithoutWork = pending.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ordered.Length == 0)
            Trace.TraceWarning("Mission work folder not found. Searched: {0}. Missing: {1}. Refused: {2}.", string.Join("; ", result.Searched), string.Join("; ", result.Missing), string.Join("; ", result.Refused));
        return result;
    }

    private static void Consider(string work, List<string> found, List<string> refused, string[] anchors, List<string> pending)
    {
        if (!Directory.Exists(work)) { pending.Add(Path.GetDirectoryName(work)!); return; }
        if (HasReparsePoint(work, anchors)) refused.Add(work); else found.Add(work);
    }

    /// <summary>Folders named "work" whose parent is an hpg-* package, up to the given depth below the root.</summary>
    private static IEnumerable<string> DeepWorkFolders(string root, int depth)
    {
        var pending = new Queue<(string Path, int Level)>();
        pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            var (current, level) = pending.Dequeue();
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(current).ToArray(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                if (Path.GetFileName(child).Equals("work", StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(current).StartsWith("hpg-", StringComparison.OrdinalIgnoreCase)) { yield return child; continue; }
                if (level + 1 < depth) pending.Enqueue((child, level + 1));
            }
        }
    }

    /// <summary>Why a folder cannot be used as the work folder, or null when it can.</summary>
    public static string? Reject(string path)
    {
        try { _ = Validate(path); return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return exception.Message; }
    }

    private static DateTime LastTableWrite(string work)
    {
        try
        {
            return new DirectoryInfo(work).EnumerateFiles("table_R&E_*").Select(file => file.LastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    public static IReadOnlyList<string> DebugFiles(string workPath)
    {
        var work = Validate(workPath);
        return Directory.EnumerateFiles(work).Where(path => IsDebugFile(Path.GetFileName(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0).ToArray();
    }

    public static bool IsDebugFile(string name) =>
        name.StartsWith("table_R&E_debug_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("table_R&E_osm_", StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith("table_R&E_", StringComparison.OrdinalIgnoreCase) && name.Contains("_test", StringComparison.OrdinalIgnoreCase));

    /// <summary>The settings presets of the mission: the saved option sets and the accident selections.</summary>
    public static bool IsPresetFile(string name) =>
        name.StartsWith("table_R&E_custom_settings_prst_", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("table_R&E_saved_custom_settings.json", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("table_R&E_enabled_accidents_", StringComparison.OrdinalIgnoreCase);

    /// <summary>The profiles: which settings belong to which aircraft.</summary>
    public static bool IsProfileFile(string name) =>
        name.StartsWith("table_R&E_", StringComparison.OrdinalIgnoreCase) && name.Contains("profile", StringComparison.OrdinalIgnoreCase);

    public static bool IsGlobalFile(string name) => name.Equals("global.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>The two files the mission writes when a debug snapshot is taken by hand or automatically.</summary>
    public const string ManualSnapshotName = "table_R&E_debug_manual_snapshots.json";
    public const string AutomaticSnapshotName = "table_R&E_debug_automatic_snapshots.json";
    public const string DispatchSnapshotName = "table_R&E_debug_dispatch_snapshots.json";
    public const string PreviousMissionSnapshotName = "table_R&E_debug_previous_mission_snapshots.json";

    public static string? SnapshotPath(string workPath, string name)
    {
        try { var path = Path.Combine(Validate(workPath), name); return File.Exists(path) ? path : null; }
        catch (IOException) { return null; }
    }

    /// <summary>A detected work folder: the simulator it belongs to, the aircraft package and when the mission last wrote there.</summary>
    public sealed record WorkFolderInfo(string Path, string Simulator, string Package, DateTime? LastWrite)
    {
        public string Label => Simulator + " - " + Package + (LastWrite is { } stamp ? " (" + stamp.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) + ")" : string.Empty);
    }

    public static IReadOnlyList<WorkFolderInfo> DescribeWorkFolders(IEnumerable<string> folders) => folders.Select(path =>
    {
        var package = new DirectoryInfo(path).Parent;
        var simulator = package?.Parent?.Name ?? string.Empty;
        var last = LastTableWrite(path);
        return new WorkFolderInfo(path, simulator, package?.Name ?? path, last == DateTime.MinValue ? null : last);
    }).ToArray();

    public static DebugCleanupResult CleanupDebug(string workPath, string backupDirectory) => Cleanup(workPath, backupDirectory, WorkCleanup.Debug);

    /// <summary>The files a cleanup would remove, as paths relative to the work folder.</summary>
    public static IReadOnlyList<string> CleanupFiles(string workPath, WorkCleanup what)
    {
        var work = Validate(workPath);
        var result = new List<string>();
        if (what.HasFlag(WorkCleanup.All))
        {
            foreach (var path in Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories))
                if (!HasLinkOnTheWay(path, work)) result.Add(Path.GetRelativePath(work, path));
            return result;
        }
        foreach (var path in Directory.EnumerateFiles(work))
        {
            var name = Path.GetFileName(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            if ((what.HasFlag(WorkCleanup.Debug) && IsDebugFile(name)) ||
                (what.HasFlag(WorkCleanup.Presets) && IsPresetFile(name)) ||
                (what.HasFlag(WorkCleanup.Profiles) && IsProfileFile(name)) ||
                (what.HasFlag(WorkCleanup.Global) && IsGlobalFile(name)))
                result.Add(name);
        }
        return result;
    }

    private static bool HasLinkOnTheWay(string path, string work)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null && directory.FullName.Length >= work.Length; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>Removes the chosen kinds of files from the work folder after a verified ZIP backup of exactly those files.</summary>
    public static DebugCleanupResult Cleanup(string workPath, string backupDirectory, WorkCleanup what)
    {
        EnsureSimulatorClosed();
        var work = Validate(workPath);
        var names = CleanupFiles(work, what);
        if (names.Count == 0) return new(0, null);
        if (HasReparsePoint(Path.GetFullPath(backupDirectory))) throw new IOException("A backup path traverses a reparse point.");
        Directory.CreateDirectory(backupDirectory);
        var backup = Path.Combine(backupDirectory, "work-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".zip");
        var hashes = new Dictionary<string, byte[]>();
        using (var zip = ZipFile.Open(backup, ZipArchiveMode.Create))
        foreach (var name in names)
        {
            using var input = new FileStream(Path.Combine(work, name), FileMode.Open, FileAccess.Read, FileShare.Read);
            hashes[name] = SHA256.HashData(input);
            input.Position = 0;
            using var output = zip.CreateEntry(name.Replace('\\', '/'), CompressionLevel.Fastest).Open();
            input.CopyTo(output);
        }
        // Every backed-up entry and source is checked before any source is removed.
        using (var zip = ZipFile.OpenRead(backup))
        foreach (var name in names)
        {
            using var stored = zip.GetEntry(name.Replace('\\', '/'))!.Open();
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stored), hashes[name])) throw new IOException("Backup verification failed; no files were removed.");
            using var original = File.OpenRead(Path.Combine(work, name));
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(original), hashes[name])) throw new IOException("A file changed during backup; no files were removed.");
        }
        foreach (var name in names) File.Delete(Path.Combine(work, name));
        return new(names.Count, backup);
    }

    /// <summary>Moves the backups that older versions left in several folders under the single Backups folder of the data root (packages, work folder, settings).</summary>
    public static void ConsolidateBackups(string dataRoot, string audioRoot)
    {
        foreach (var (legacyRoot, legacy, current) in new[] { (dataRoot, "PackageBackups", Path.Combine("Backups", "Packages")), (dataRoot, "WorkBackups", Path.Combine("Backups", "Work")), (audioRoot, Path.Combine("backups", "settings"), Path.Combine("Backups", "Settings")) })
        {
            try
            {
                var from = Path.Combine(legacyRoot, legacy);
                var to = Path.Combine(dataRoot, current);
                if (!Directory.Exists(from) || from.Equals(to, StringComparison.OrdinalIgnoreCase) || HasReparsePoint(from)) continue;
                Directory.CreateDirectory(to);
                foreach (var entry in Directory.EnumerateFileSystemEntries(from))
                {
                    var target = Path.Combine(to, Path.GetFileName(entry));
                    if (File.Exists(target) || Directory.Exists(target)) continue;
                    if (Directory.Exists(entry)) Directory.Move(entry, target); else File.Move(entry, target);
                }
                if (!Directory.EnumerateFileSystemEntries(from).Any()) Directory.Delete(from);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Validate(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (!Directory.Exists(full) || !Path.GetFileName(full).Equals("work", StringComparison.OrdinalIgnoreCase) || HasReparsePoint(full))
            throw new IOException("Select an existing mission work folder without junctions or symbolic links.");
        return full;
    }

    private static bool HasReparsePoint(string path) =>
        HasReparsePoint(path, [Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)]);

    /// <summary>
    /// A link inside the simulator's own folders is refused. The redirects of the Windows profile itself are not the mission's business: a moved or redirected user profile,
    /// AppData or Roaming folder (a junction to another drive is common) never hid a folder from the person, and the search must not be defeated by it (issue 82).
    /// The walk therefore stops at the AppData roots, which are the anchors given.
    /// </summary>
    private static bool HasReparsePoint(string path, string[] anchors)
    {
        // The LocalState/LocalCache folder of a Store (MSIX) app is itself a redirect: that one is how MSFS stores its data, not a trick.
        var stops = anchors.Where(anchor => !string.IsNullOrWhiteSpace(anchor)).Select(anchor => Path.GetFullPath(anchor).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (directory.Name is "LocalState" or "LocalCache" && directory.Parent?.Parent?.Name == "Packages") return false;
            if (stops.Any(stop => directory.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(stop, StringComparison.OrdinalIgnoreCase))) return false;
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    private static void EnsureSimulatorClosed()
    {
        if (SimulatorProcess.IsRunning()) throw new IOException("Close Microsoft Flight Simulator before cleaning the mission work folder.");
    }
}
