using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using SharpCompress.Archives;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>
/// Implements read-only discovery, transactional package installation, and rollback.
/// </summary>
public sealed partial class InstallerEngine : IInstallerEngine, IDisposable
{
    private const string H145BasePackageFolder = "hpg-airbus-h145";
    private const string H145ActionPackFolder = "hpg-airbus-h145-ap";
    private const string AndrewPackageFolder = "hpg-airbus-h145-z-andrew-mission-pack";
    private static readonly string AndrewCumulativeRelativePath = Path.Combine(
        "hpgmission", "RANDOM AND EVERYWHERE", "everywhere_all.json");

    private readonly HttpMessageHandler _httpHandler;
    private readonly string _runtimeDirectoryName;
    // Approval belongs to the exact inspection object, without extending the public
    // DTO contract. Weak keys avoid retaining abandoned scans for the app lifetime.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AndrewUpdateInspection, string> ApprovedCumulativeHashes = new();
    private InstallerLog? _log;
    internal PackageFileInventory FileInventories { get; init; } = PackageFileInventory.Default;
    internal Func<string, long> AvailableSpace { get; init; } = root => new DriveInfo(root) is { IsReady: true } drive ? drive.AvailableFreeSpace : 0;
    internal Func<bool> SimulatorRunning { get; init; } = Companion.MapTilePatchService.SimulatorRunning;
    private string _dataStorageRoot = CompanionStoragePaths.DefaultDataRoot;
    public string DataStorageRoot
    {
        get => _dataStorageRoot;
        set
        {
            if (string.Equals(value, _dataStorageRoot, StringComparison.OrdinalIgnoreCase)) return;
            _dataStorageRoot = value;
            _log = null;
        }
    }

    public InstallerEngine() : this(CreateDefaultHttpHandler(), "RandomAndEverywhereInstaller")
    {
    }

    public InstallerEngine(string runtimeDirectoryName) : this(CreateDefaultHttpHandler(), runtimeDirectoryName)
    {
    }

    internal InstallerEngine(HttpMessageHandler handler) : this(handler, "RandomAndEverywhereInstaller")
    {
    }

    internal InstallerEngine(HttpMessageHandler handler, string runtimeDirectoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeDirectoryName);
        if (runtimeDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("The runtime directory name contains invalid characters.", nameof(runtimeDirectoryName));
        }

        _runtimeDirectoryName = runtimeDirectoryName;
        _httpHandler = handler;
    }

    public string SessionDirectory => CompanionStoragePaths.ManagedPath(
        CompanionStoragePaths.ValidateRoot(DataStorageRoot), Path.Combine(_runtimeDirectoryName, "Sessions"));

    private static HttpClientHandler CreateDefaultHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        UseCookies = true
    };

    private InstallerLog Log => _log ??= CreateLog();

    private InstallerLog CreateLog()
    {
        try
        {
            var root = CompanionStoragePaths.ValidateRoot(DataStorageRoot);
            return new InstallerLog(CompanionStoragePaths.ManagedPath(root, _runtimeDirectoryName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Diagnostic reporting must still work if the configured data disk is unavailable.
            // This fallback is AppData-only, never a simulator directory.
            return new InstallerLog(_runtimeDirectoryName);
        }
    }

    public string LogDirectory => Log.DirectoryPath;
    public string DiagnosticText => Log.Text;
    public string DiagnosticTextSnapshot => _log?.Text ?? string.Empty;

    // Discovery is read-only and limited to simulator configuration candidates.
    public Task<string?> DetectCommunityPathAsync(SimulatorType simulator, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = GetUserCfgCandidates(simulator);
        Log.Info("SIM-IDENTITY", "Simulator discovery execution context (read-only).", ExecutionDiagnostics.Capture());
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var line = File.ReadLines(candidate).FirstOrDefault(value => value.TrimStart().StartsWith("InstalledPackagesPath", StringComparison.OrdinalIgnoreCase));
                var match = line is null ? Match.Empty : InstalledPackagesPathRegex().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var packagesPath = Environment.ExpandEnvironmentVariables(match.Groups[1].Value.Replace("\\\\", "\\"));
                var community = Path.Combine(packagesPath, "Community");
                if (Directory.Exists(community))
                {
                    Log.Info("SIM-FOUND", "Community folder detected.", new { simulator, candidate, community });
                    return Task.FromResult<string?>(Path.GetFullPath(community));
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // An absent candidate is normal. Access denial must reach diagnostics,
                // rather than being hidden by File.Exists returning false.
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warning("SIM-CFG-READ", $"Could not read simulator configuration: {candidate}", ExecutionDiagnostics.FileContext(candidate, exception));
            }
        }

        // The configuration file may be unreadable for this process (seen right after setup): fall back to the default folders.
        foreach (var folder in GetDefaultCommunityFolders(simulator).Where(Directory.Exists))
        {
            Log.Info("SIM-FOUND", "Community folder detected at its default location.", new { simulator, community = folder });
            return Task.FromResult<string?>(Path.GetFullPath(folder));
        }

        Log.Warning("SIM-002", "Community folder was not detected automatically.", DescribeCommunitySearch(simulator));
        return Task.FromResult<string?>(null);
    }

    private static IEnumerable<string> GetDefaultCommunityFolders(SimulatorType simulator)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var is2020 = simulator == SimulatorType.Msfs2020;
        yield return Path.Combine(local, "Packages", is2020 ? "Microsoft.FlightSimulator_8wekyb3d8bbwe" : "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "Packages", "Community");
        yield return Path.Combine(appData, is2020 ? "Microsoft Flight Simulator" : "Microsoft Flight Simulator 2024", "Packages", "Community");
    }

    /// <summary>What the automatic search looked at and why it found nothing (shown to the user and logged).</summary>
    public static string DescribeCommunitySearch(SimulatorType simulator)
    {
        var lines = new List<string>();
        foreach (var candidate in GetUserCfgCandidates(simulator))
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    // File.Exists hides the reason: ask for the attributes to get the operating system's own answer.
                    string reason;
                    try { _ = File.GetAttributes(candidate); reason = "not readable by this process"; }
                    catch (Exception error) { reason = error.GetType().Name + " 0x" + error.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ": " + error.Message; }
                    lines.Add(candidate + " - " + reason + (Directory.Exists(Path.GetDirectoryName(candidate)) ? " (folder exists)" : " (folder missing)"));
                    continue;
                }
                var line = File.ReadLines(candidate).FirstOrDefault(value => value.TrimStart().StartsWith("InstalledPackagesPath", StringComparison.OrdinalIgnoreCase));
                var match = line is null ? Match.Empty : InstalledPackagesPathRegex().Match(line);
                if (!match.Success) { lines.Add(candidate + " - no InstalledPackagesPath line"); continue; }
                var community = Path.Combine(Environment.ExpandEnvironmentVariables(match.Groups[1].Value.Replace("\\\\", "\\")), "Community");
                lines.Add(candidate + " - " + (Directory.Exists(community) ? "Community found: " : "Community folder missing: ") + community);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                lines.Add(candidate + " - " + error.GetType().Name + ": " + error.Message);
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    public H145InstallationInfo DetectH145(string communityPath)
    {
        var community = ValidateCommunityPath(communityPath, requireWrite: false);
        var packagePath = Path.Combine(community, H145BasePackageFolder);
        var actionPackPath = Path.Combine(community, H145ActionPackFolder);
        var actionPackInstalled = Directory.Exists(actionPackPath);
        if (!Directory.Exists(packagePath))
        {
            return new H145InstallationInfo(false, packagePath, null, [], actionPackInstalled, actionPackPath);
        }

        var resolvedPackage = Paths.CommunityPackagePaths.Package(community, H145BasePackageFolder);
        var markers = Directory.EnumerateFiles(resolvedPackage.PhysicalPath, "Version_*.txt", SearchOption.TopDirectoryOnly)
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            .Select(path => VersionMarkerRegex().Match(Path.GetFileName(path)))
            .Where(match => match.Success && int.TryParse(match.Groups[1].Value, out _))
            .Select(match => int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .Distinct()
            .Order()
            .ToArray();
        int? version = markers.Length == 0 ? null : markers[^1];
        Log.Info("H145-DETECT", "H145 installation inspected.", new { packagePath, version, markers, actionPackInstalled, actionPackPath });
        return new H145InstallationInfo(true, packagePath, version, markers, actionPackInstalled, actionPackPath);
    }

    public AndrewPackageInfo DetectAndrewPackage(string communityPath)
    {
        var community = ValidateCommunityPath(communityPath, requireWrite: false);
        var packagePath = Path.Combine(community, AndrewPackageFolder);
        var cumulativeTarget = Path.Combine(packagePath, AndrewCumulativeRelativePath);
        if (!Directory.Exists(packagePath)) return new AndrewPackageInfo(false, packagePath, false, cumulativeTarget);
        var resolved = Paths.CommunityPackagePaths.Package(community, AndrewPackageFolder);
        var installed = File.Exists(resolved.File("manifest.json")) && File.Exists(resolved.File("layout.json"));
        return new AndrewPackageInfo(installed, packagePath, File.Exists(resolved.File(AndrewCumulativeRelativePath)), cumulativeTarget);
    }

    // Update kind is derived from archive structure or cumulative JSON version markers.
    public static AndrewUpdateVersion? ReadInstalledAndrewVersion(AndrewPackageInfo installed)
    {
        if (!installed.Installed || !installed.CumulativeTargetPresent) return null;
        try
        {
            var resolved = Paths.CommunityPackagePaths.Resolve(installed.PackagePath, true);
            return ReadAndrewVersionFile(resolved.File(Path.GetRelativePath(installed.PackagePath, installed.CumulativeTargetPath)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InstallerException) { return null; }
    }

    public AndrewUpdateInspection InspectAndrewUpdate(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new InstallerException("ANDREW-001", "The Random & Everywhere update file does not exist.");

        var fullPath = Path.GetFullPath(sourcePath);
        if (Path.GetExtension(fullPath).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            using var input = File.OpenRead(fullPath);
            return InspectCumulativeStream(input, fullPath, null);
        }

        if (!ArchivePackageInspector.IsSupportedFile(fullPath))
            throw new InstallerException("ANDREW-002", "Use a valid cumulative Random & Everywhere JSON file, or a supported archive for a stable update.");

        using var review = ArchiveIdentity.Review(fullPath);

        IReadOnlyList<DetectedPackageRoot> roots;
        try
        {
            roots = ArchivePackageInspector.Inspect(fullPath);
        }
        catch (InstallerException exception) when (exception.Code == "ARCHIVE-007")
        {
            roots = [];
        }

        var matchingStableRoots = roots.Where(root => root.FolderName.Equals(AndrewPackageFolder, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matchingStableRoots.Length > 1)
            throw new InstallerException("ANDREW-002", "Multiple Random & Everywhere package roots were found in the stable update archive.");
        var stableRoot = matchingStableRoots.SingleOrDefault();
        if (stableRoot is null && roots.Count == 1)
        {
            var candidate = roots[0];
            using var probe = ArchivePackageInspector.Open(fullPath);
            var expected = string.IsNullOrEmpty(candidate.RelativePath)
                ? AndrewCumulativeRelativePath.Replace('\\', '/')
                : $"{candidate.RelativePath}/{AndrewCumulativeRelativePath.Replace('\\', '/')}";
            if (probe.Entries.Any(entry => !entry.IsDirectory &&
                    ArchivePackageInspector.ValidateEntry(entry).Equals(expected, StringComparison.OrdinalIgnoreCase)))
            {
                stableRoot = new DetectedPackageRoot(candidate.RelativePath, AndrewPackageFolder);
            }
        }
        if (stableRoot is not null)
        {
            var authorized = PackageDestinationPolicy.Inspect("ANDREW_MISSION_PACK", fullPath, FileInventories);
            if (authorized.Count != 1 || authorized[0].FolderName != AndrewPackageFolder)
                throw new InstallerException("ARCHIVE-015", "A stable mission update must contain only the selected mission package.");
            stableRoot = authorized[0];
            using var stableArchive = ArchivePackageInspector.Open(fullPath);
            var stableJsonPath = string.IsNullOrEmpty(stableRoot.RelativePath)
                ? AndrewCumulativeRelativePath.Replace('\\', '/')
                : $"{stableRoot.RelativePath}/{AndrewCumulativeRelativePath.Replace('\\', '/')}";
            var stableJson = stableArchive.Entries.FirstOrDefault(entry =>
                !entry.IsDirectory &&
                ArchivePackageInspector.ValidateEntry(entry).Equals(stableJsonPath, StringComparison.OrdinalIgnoreCase));
            AndrewUpdateVersion? stableVersion = null;
            if (stableJson is not null)
            {
                using var stableStream = stableJson.OpenEntryStream();
                stableVersion = ReadAndrewVersionStream(stableStream, Path.GetFileName(fullPath));
            }
            var result = new AndrewUpdateInspection(AndrewUpdateKind.Stable, fullPath, null, stableRoot, stableVersion);
            review.Bind(result);
            return result;
        }

        using var archive = ArchivePackageInspector.Open(fullPath);
        var matches = archive.Entries
            .Where(entry => !entry.IsDirectory)
            .Select(entry => (Entry: entry, Path: ArchivePackageInspector.ValidateEntry(entry)))
            .Where(value => Path.GetFileName(value.Path).Equals("everywhere_all.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1)
            throw new InstallerException("ANDREW-002", "The update is neither a complete stable Random & Everywhere package nor an unambiguous cumulative everywhere_all.json update.");

        using var stream = matches[0].Entry.OpenEntryStream();
        return InspectCumulativeStream(stream, fullPath, matches[0].Path);
    }

    private static AndrewUpdateInspection InspectCumulativeStream(Stream input, string source, string? entry)
    {
        using var hash = SHA256.Create();
        using var hashingInput = new CryptoStream(input, hash, CryptoStreamMode.Read, leaveOpen: true);
        var version = ReadAndrewVersionStream(hashingInput, Path.GetFileName(source));
        var inspection = new AndrewUpdateInspection(AndrewUpdateKind.Cumulative, source, entry, null, version);
        ApprovedCumulativeHashes.Add(inspection, Convert.ToHexString(hash.Hash!));
        return inspection;
    }

    private static void ValidateStagedCumulativeUpdate(AndrewUpdateInspection update, string stagedJson)
    {
        var version = ReadAndrewVersionFile(stagedJson);
        if (version != update.Version ||
            !ApprovedCumulativeHashes.TryGetValue(update, out var approvedHash) ||
            !ComputeSha256(stagedJson).Equals(approvedHash, StringComparison.Ordinal))
        {
            throw new InstallerException("ANDREW-002", "The cumulative input changed or was not inspected. Inspect and approve it again before installing.");
        }
    }

    public AndrewUpdateInspection SelectNewestCumulativeUpdate(IReadOnlyCollection<string> sourcePaths)
    {
        if (sourcePaths.Count == 0)
            throw new InstallerException("ANDREW-001", "No everywhere_all.json update was provided.");

        var updates = sourcePaths
            .Select(InspectAndrewUpdate)
            .Where(update => update.Kind == AndrewUpdateKind.Cumulative)
            .ToArray();
        if (updates.Length != sourcePaths.Count)
            throw new InstallerException("ANDREW-002", "Only cumulative everywhere_all.json files can be compared.");

        return updates.Aggregate((newest, candidate) =>
            CompareAndrewVersions(
                candidate.Version ?? throw new InstallerException("ANDREW-002", "A cumulative update has no readable version."),
                newest.Version ?? throw new InstallerException("ANDREW-002", "A cumulative update has no readable version.")) > 0
                ? candidate
                : newest);
    }

    // Inventory scans immediate package metadata without mutating unrelated Community data.
    public IReadOnlyList<PackageScanResult> InspectCommunityPackages(
        string communityPath,
        SimulatorType simulator)
    {
        var community = ValidateCommunityPath(communityPath, requireWrite: false);
        var directories = Directory.EnumerateDirectories(community, "*", SearchOption.TopDirectoryOnly)
            .Select(TryCreateCommunityPackageProbe)
            .OfType<CommunityPackageProbe>()
            .GroupBy(probe => probe.PhysicalPath, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                if (group.Count() > 1) Log.Warning("PACKAGE-ALIASES", "Several Community links refer to one package; inspected once.",
                    new { Physical = group.Key, Logical = group.Select(p => p.FullPath).ToArray() });
                return group;
            })
            .ToArray();

        var dependencyRepairs = InspectDependencyRepairs(community);
        var results = PackageCatalog.All
            .Where(definition => definition.Simulators.Contains(simulator))
            .OrderBy(definition => definition.InstallOrder)
            .Select(definition =>
            {
                // Issue 90: the time of each package, so a slow start-up names the package that causes it.
                var packageClock = System.Diagnostics.Stopwatch.StartNew();
                var integrity = FileInventories.Inspect(definition.Id, community, DataStorageRoot);
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant(
                    $"[PERF] phase=inventory/package/{definition.Id}; elapsed_ms={packageClock.Elapsed.TotalMilliseconds:F1}; files={integrity.Checked}; verdict={integrity.Verdict}"));
                if (integrity.Present)
                    return new PackageScanResult(definition, integrity.Complete ? PackageState.Installed : PackageState.Incomplete, null,
                        integrity.Roots.Select(root => new DetectedPackageRoot(root, root)).ToArray(), integrity.Detail)
                    {
                        HasVerificationWarning = integrity.Verdict == IntegrityVerdict.DifferentVersion && integrity.Missing > 0 || integrity.Outdated,
                        IsOutdated = integrity.Outdated,
                        DifferingFiles = integrity.Problems.Select(problem => Path.GetFileName(problem[(problem.IndexOf(": ", StringComparison.Ordinal) + 2)..])).Take(12).ToArray(),
                        DetectedVersion = integrity.DetectedVersion
                    };
                var matches = directories
                    .Where(probe => IsInstalledPackageMatch(definition.Id, probe))
                    .GroupBy(probe => probe.PhysicalPath, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderBy(p => p.FolderName, StringComparer.OrdinalIgnoreCase).First())
                    .ToArray();
                if (matches.Length > 0)
                {
                    if (ObjectMarkers.TryGetValue(definition.Id, out var requiredMarkers))
                    {
                        var missing = matches.SelectMany(match => requiredMarkers.Select(marker =>
                            Path.Combine(match.FullPath, "SimObjects", "Airplanes", marker, "aircraft.cfg")))
                            .Where(path => !File.Exists(path) || new FileInfo(path).Length == 0).ToArray();
                        if (missing.Length > 0)
                            return new PackageScanResult(definition, PackageState.Incomplete, null,
                                matches.Select(match => new DetectedPackageRoot(match.FolderName, match.FolderName)).ToArray(),
                                $"{missing.Length} required mission file(s) missing or empty. Supply the original package ZIP to repair. " + string.Join("; ", missing));
                    }
                    if (definition.Id == "H145_HEMS_OBJECTS" && dependencyRepairs.Count > 0)
                        return new PackageScanResult(definition,
                            dependencyRepairs.All(item => item.LocalSource is not null) ? PackageState.Repairable : PackageState.RepairRequired,
                            null, matches.Select(match => new DetectedPackageRoot(match.FolderName, match.FolderName)).ToArray(),
                            dependencyRepairs.All(item => item.LocalSource is not null)
                                ? "Verified local repair available. Run dependency maintenance; no download required."
                                : DependencyZipRequired(dependencyRepairs.Count(item => item.LocalSource is null)).Message);
                    // No known inventory covers this folder (renamed or newer package): the mission files above are
                    // the proof. An unknown version must never be reported as broken.
                    return new PackageScanResult(
                        definition,
                        PackageState.Installed,
                        null,
                        matches.Select(match => new DetectedPackageRoot(match.FolderName, match.FolderName)).ToArray(),
                        string.Join(", ", matches.Select(match => match.FolderName)) + " (version not in the known inventories: not verified file by file)")
                    { HasVerificationWarning = true };
                }

                return new PackageScanResult(
                    definition,
                    definition.Required ? PackageState.RequiredMissing : PackageState.OptionalMissing,
                    null,
                    [],
                    "Not detected in the selected Community folder");
            })
            .ToArray();

        Log.Info(
            "COMMUNITY-INVENTORY",
            "Existing Community packages inspected before archive selection.",
            results.Select(result => new { result.Definition.Id, result.State, result.Detail }));
        return results;
    }

    // The update is staged, validated, applied transactionally, and verified before commit.
    public Task<IReadOnlyList<PackageScanResult>> ScanPackagesAsync(
        IReadOnlyCollection<string> archivePaths,
        SimulatorType simulator,
        IProgress<InstallerProgress> progress,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<PackageScanResult>>(() =>
    {
        if (archivePaths.Count == 0)
        {
            throw new InstallerException("ARCHIVE-001", "No supported archives were added.");
        }

        var archives = archivePaths
            .Select(Path.GetFullPath)
            .Where(ArchivePackageInspector.IsSupportedFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (archives.Length != archivePaths.Count || archives.Any(path => !File.Exists(path)))
            throw new InstallerException("ARCHIVE-001", "One or more added archives no longer exist or use an unsupported format.");

        var definitions = PackageCatalog.All.Where(definition => definition.Simulators.Contains(simulator)).OrderBy(definition => definition.InstallOrder).ToArray();
        var results = new List<PackageScanResult>();
        for (var index = 0; index < definitions.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = definitions[index];
            progress.Report(new InstallerProgress("PackageScan", $"Checking {definition.DisplayName}", string.Empty, 100d * index / definitions.Length, index, definitions.Length));
            var matches = archives.Where(path => PackageNameMatcher.IsMatch(definition, path)).ToArray();
            if (matches.Length == 0)
            {
                var state = definition.Required ? PackageState.RequiredMissing : PackageState.OptionalMissing;
                results.Add(new PackageScanResult(definition, state, null, [], "Archive not found"));
                continue;
            }

            if (matches.Length > 1 && matches.Select(path => new FileInfo(path).LastWriteTimeUtc).Distinct().Count() == matches.Length)
            {
                // An old and a new download of the same pack: the most recently saved file is the update.
                var newest = matches.OrderByDescending(path => new FileInfo(path).LastWriteTimeUtc).First();
                Log.Info("PKG-NEWEST", "Several archives match one package; the most recent file was chosen.",
                    new { definition.Id, chosen = Path.GetFileName(newest), ignored = matches.Where(path => path != newest).Select(Path.GetFileName) });
                matches = [newest];
            }

            if (matches.Length > 1)
            {
                results.Add(new PackageScanResult(definition, PackageState.Ambiguous, null, [], string.Join(Environment.NewLine, matches.Select(Path.GetFileName))));
                continue;
            }

            try
            {
                using var review = ArchiveIdentity.Review(matches[0], cancellationToken);
                var roots = PackageDestinationPolicy.Inspect(definition.Id, matches[0], FileInventories);
                var result = new PackageScanResult(definition, PackageState.Found, matches[0], roots, $"{roots.Count} package root(s)");
                review.Bind(result);
                results.Add(result);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or InstallerException)
            {
                Log.Error("ZIP-INVALID", $"Package archive is invalid: {matches[0]}", exception.ToString());
                results.Add(new PackageScanResult(definition, PackageState.Invalid, matches[0], [], exception.Message));
            }
        }

        Log.Info("PKG-SCAN", "Package scan completed.", results.Select(result => new { result.Definition.Id, result.State, result.ArchivePath }));
        progress.Report(new InstallerProgress("PackageScan", "Package scan completed", string.Empty, 100, definitions.Length, definitions.Length));
        return results;
    }, cancellationToken);

    // Add-on installation preserves original archives and journals every destination write.
    public async Task<InstallationResult> InstallAsync(
        InstallationRequest request,
        IProgress<InstallerProgress> progress,
        CancellationToken cancellationToken)
    {
        progress.Report(new("Validation", "Preparing installation", string.Empty, 0, 0, 0));
        var community = ValidateCommunityPath(request.CommunityPath, requireWrite: true);
        using var operation = BeginOperation(community, cancellationToken);
        if (request.Packages.Where(package => package.ArchivePath is not null)
            .Select(package => Path.GetFullPath(package.ArchivePath!))
            .Any(archive => IsSameOrNested(archive, community)))
        {
            throw new InstallerException("PATH-004", "ZIP archives cannot be loaded from inside the Community folder.");
        }
        if (request.CumulativeUpdate is not null)
        {
            var cumulativeSource = Path.GetFullPath(request.CumulativeUpdate.SourcePath);
            if (!File.Exists(cumulativeSource))
                throw new InstallerException("ANDREW-001", "The selected everywhere_all.json file no longer exists.");
            if (IsSameOrNested(cumulativeSource, community))
                throw new InstallerException("PATH-004", "The cumulative update cannot be loaded from inside the Community folder.");
            if (request.CumulativeUpdate.Kind != AndrewUpdateKind.Cumulative)
                throw new InstallerException("ANDREW-002", "Only a cumulative everywhere_all.json update can accompany a full installation.");
        }

        EnsureSimulatorClosed();
        var selected = request.Packages.Where(package => package.CanInstall).OrderBy(package => package.Definition.InstallOrder).ToArray();
        var initialRepairs = InspectDependencyRepairs(community);
        if (initialRepairs.Any(item => item.LocalSource is null) && !selected.Any(package => package.Definition.Id == "H145_HEMS_OBJECTS"))
            throw DependencyZipRequired(initialRepairs.Count(item => item.LocalSource is null));
        var invalidRequired = request.Packages.Where(package =>
            package.Definition.Required &&
            !package.RequirementSatisfied).ToArray();
        if (invalidRequired.Length > 0 && !request.AllowMissingRequired)
        {
            throw new InstallerException("PKG-001", $"Required packages are missing or invalid: {string.Join(", ", invalidRequired.Select(value => value.Definition.DisplayName))}");
        }

        Log.Info("DEP-ORDER", "Archive precedence: shared HEMS objects applied last; known newer files protected.", selected.Select(package => new { package.Definition.Id, package.Definition.InstallOrder }));
        if (selected.Length == 0 && request.CumulativeUpdate is null && initialRepairs.Count == 0)
            throw new InstallerException("PKG-001", "No valid package is available to install.");
        if (request.CumulativeUpdate is not null)
        {
            var primaryWillBeAvailable =
                DetectAndrewPackage(community).Installed ||
                selected.Any(package =>
                    package.Definition.Id.Equals("ANDREW_MISSION_PACK", StringComparison.OrdinalIgnoreCase));
            if (!primaryWillBeAvailable)
            {
                throw new InstallerException(
                    "ANDREW-003",
                    $"The cumulative update requires the primary Random & Everywhere package: {Path.Combine(community, AndrewPackageFolder)}");
            }
        }
        var affectedPackageFolders = selected
            .SelectMany(package => package.Roots)
            .Select(root => root.FolderName)
            .Concat(request.CumulativeUpdate is null ? [] : [AndrewPackageFolder])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (affectedPackageFolders.Any(folder =>
                folder.Equals(H145BasePackageFolder, StringComparison.OrdinalIgnoreCase) ||
                folder.Equals(H145ActionPackFolder, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InstallerException(
                "PATH-003",
                "Random & Everywhere package installation cannot modify the H145 Base Pack or Action Pack folders.");
        }
        if (invalidRequired.Length > 0)
            Log.Warning("PKG-OVERRIDE", "User explicitly chose to continue without all required packages.", invalidRequired.Select(package => new { package.Definition.Id, package.State }));
        progress.Report(new("DiskSpace", "Checking space and recovery requirements", community, 0, 0, 0));
        if (selected.Length > 0 || request.CumulativeUpdate is not null)
            EnsureArchiveDiskSpace(community, InstallationDiskRequirement(community, selected, request.CumulativeUpdate), affectedPackageFolders);
        var session = CreateSession("installation", community);
        var transaction = NewTransaction(community, session, cancellationToken);
        var warnings = new List<string>();
        if (invalidRequired.Length > 0)
            warnings.Add($"Continued without required packages: {string.Join(", ", invalidRequired.Select(package => package.Definition.DisplayName))}");
        // Installation maintains only packages it changes, not every detected add-on.
        var layoutScope = affectedPackageFolders
            .Concat(initialRepairs.Count > 0 ? [SharedPackageProtection.PackageName] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int updatedLayouts;
        BlockedPackages blocked;

        try
        {
            // Copy once, then validate those exact bytes before any package mutation.
            transaction.PinPackages(layoutScope.Concat([H145BasePackageFolder]));
            var stagedAndrew = Path.Combine(session.Root, "Cumulative", AndrewPackageFolder);
            if (request.CumulativeUpdate is not null)
            {
                var stagedJson = Path.Combine(stagedAndrew, AndrewCumulativeRelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedJson)!);
                await ExtractCumulativeUpdateAsync(request.CumulativeUpdate, stagedJson, cancellationToken).ConfigureAwait(false);
                ValidateStagedCumulativeUpdate(request.CumulativeUpdate, stagedJson);
            }
            blocked = await InstallPackagesAsync(selected, session.Staging, transaction, progress, 0, 75, cancellationToken,
                tolerateAppx: true, cumulativeStage: request.CumulativeUpdate is null ? null : stagedAndrew).ConfigureAwait(false);
            if (blocked.Folders.Count > 0)
            {
                warnings.Add("Installation incomplete. APPX-protected originals could not be read or backed up. These packages were left entirely untouched: " +
                    string.Join(", ", blocked.Folders.Order(StringComparer.OrdinalIgnoreCase)) + ". Files: " + string.Join(", ", blocked.Files));
                selected = selected.Where(package => !package.Roots.Any(root => blocked.Folders.Contains(root.FolderName))).ToArray();
                layoutScope = layoutScope.Where(folder => !blocked.Folders.Contains(folder)).ToArray();
            }
            if (request.CumulativeUpdate is not null && !blocked.Folders.Contains(AndrewPackageFolder))
            {
                var installedAndrew = DetectAndrewPackage(community);
                if (!installedAndrew.Installed)
                {
                    throw new InstallerException(
                        "ANDREW-003",
                        $"everywhere_all.json requires the primary Random & Everywhere package: {installedAndrew.PackagePath}");
                }

                var incomingVersion = request.CumulativeUpdate.Version
                    ?? throw new InstallerException("ANDREW-002", "The cumulative update version could not be determined.");
                var shouldInstall = true;
                if (installedAndrew.CumulativeTargetPresent)
                {
                    try
                    {
                        var installedVersion = ReadAndrewVersionFile(installedAndrew.CumulativeTargetPath);
                        shouldInstall = CompareAndrewVersions(incomingVersion, installedVersion) > 0;
                        if (!shouldInstall)
                        {
                            warnings.Add(
                                $"The added everywhere_all.json ({incomingVersion.Display}) was not newer than the package version ({installedVersion.Display}) and was skipped.");
                        }
                    }
                    catch (InstallerException exception) when (exception.Code == "ANDREW-002")
                    {
                        Log.Warning(
                            "ANDREW-VERSION-UNKNOWN",
                            "The package everywhere_all.json version could not be read; the validated standalone update will replace it.",
                            exception.Message);
                    }
                }

                if (shouldInstall)
                {
                    progress.Report(new InstallerProgress(
                        "AndrewUpdate",
                        "Applying the newest everywhere_all.json",
                        incomingVersion.Display,
                        75,
                        0,
                        1));
                    transaction.MergePackage(stagedAndrew, AndrewPackageFolder);
                    PackageIntegrityOverrides.Record(DataStorageRoot, community, [Path.Combine(community, AndrewPackageFolder, AndrewCumulativeRelativePath)], transaction.WriteDataBytes);
                }
            }
            if (!blocked.Folders.Contains(SharedPackageProtection.PackageName))
                RepairDependencies(community, Path.Combine(session.Root, "DependencyRepair"), transaction, cancellationToken);
            updatedLayouts = RunBuiltInLayoutGenerator(community, progress, cancellationToken, scopedPackageFolders: layoutScope, transaction: transaction);

            if (blocked.Folders.Count == 0)
                await RunMissionIndexAsync(community, progress, transaction, cancellationToken).ConfigureAwait(false);
            else warnings.Add("Mission index refresh deferred because one or more packages were left untouched.");
            progress.Report(new("Verification", "Verifying installed package files", community, 98, 0, 0));
            VerifyInstalledPackages(community, selected);
            warnings.AddRange(transaction.Warnings);
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new("Commit", "Saving verified installation state", community, 99, 0, 0));
            PersistReceipts(session, transaction);
            transaction.Commit();
        }
        catch (Exception exception)
        {
            DiscardReceipts(session);
            Log.Error("INST-FAIL", "Installation failed; rollback started.", exception.ToString());
            ReportRollbackProgress(progress, community);
            try
            {
                transaction.Rollback();
                CleanupSession(session);
            }
            catch (Exception rollbackException)
            {
                Log.Error("INST-009", "Rollback failed.", rollbackException.ToString());
                throw new InstallerException("INST-009", $"Installation failed and rollback was incomplete. Logs: {Log.DirectoryPath}", new AggregateException(exception, rollbackException));
            }

            if (exception is OperationCanceledException) throw;
            throw exception is InstallerException ? exception : new InstallerException("INST-010", $"Installation failed and was rolled back: {exception.Message}", exception);
        }

        FinishCommittedOperation(session, progress,
            new InstallerProgress("Completed", warnings.Count == 0 ? "Installation completed successfully" : "Installation finished with warnings", Log.DirectoryPath, 100, 1, 1), warnings, retainBackups: true);
        var complete = blocked.Folders.Count == 0 && selected.Length == request.Packages.Count(package => package.CanInstall);
        if (complete) Log.Success("INST-COMPLETE", "Installation completed.", new { selected = selected.Length, updatedLayouts, warnings });
        else Log.Warning("INST-INCOMPLETE", "Independent packages installed; APPX-blocked packages were left untouched.", new { selected = selected.Length, updatedLayouts, warnings });
        return new InstallationResult(complete, false, selected.Length, updatedLayouts, Log.DirectoryPath, warnings);
    }

    // Stable updates replace one package; cumulative updates replace only the target JSON.
    public async Task<AndrewUpdateResult> InstallAndrewUpdateAsync(
        AndrewUpdateRequest request,
        IProgress<InstallerProgress> progress,
        CancellationToken cancellationToken)
    {
        progress.Report(new("Validation", "Preparing mission update", string.Empty, 0, 0, 0));
        var community = ValidateCommunityPath(request.CommunityPath, requireWrite: true);
        var missionOnly = request.Update.Kind == AndrewUpdateKind.Cumulative;
        using var operation = BeginOperation(community, cancellationToken, missionOnly);
        var source = Path.GetFullPath(request.Update.SourcePath);
        if (!File.Exists(source))
            throw new InstallerException("ANDREW-001", "The selected Random & Everywhere update no longer exists.");
        if (IsSameOrNested(source, community))
            throw new InstallerException("PATH-004", "The update source cannot be loaded from inside the Community folder.");

        if (!missionOnly) EnsureSimulatorClosed();
        var installed = DetectAndrewPackage(community);
        if (!installed.Installed)
            throw new InstallerException("ANDREW-003", $"The primary Random & Everywhere package is required before applying an update: {installed.PackagePath}");
        if (request.Update.Kind == AndrewUpdateKind.Cumulative && installed.CumulativeTargetPresent)
        {
            var incomingVersion = request.Update.Version
                ?? throw new InstallerException("ANDREW-002", "The cumulative update version could not be determined.");
            try
            {
                var installedVersion = ReadAndrewVersionFile(installed.CumulativeTargetPath);
                if (CompareAndrewVersions(incomingVersion, installedVersion) <= 0)
                {
                    throw new InstallerException(
                        "ANDREW-006",
                        $"The selected cumulative update ({incomingVersion.Display}) is not newer than the installed file ({installedVersion.Display}).");
                }
            }
            catch (InstallerException exception) when (exception.Code == "ANDREW-002")
            {
                Log.Warning(
                    "ANDREW-VERSION-UNKNOWN",
                    "The installed everywhere_all.json version could not be read; the validated incoming update will replace it.",
                    exception.Message);
            }
        }

        progress.Report(new("DiskSpace", "Checking space and recovery requirements", community, 0, 0, 0));
        EnsureAndrewUpdateDiskSpace(community, request.Update);
        var session = CreateSession("andrew-update", community);
        var transaction = NewTransaction(community, session, cancellationToken, missionOnly);
        var warnings = new List<string>();
        int updatedLayouts;
        try
        {
            transaction.PinPackages([AndrewPackageFolder, H145BasePackageFolder]);
            progress.Report(new("Staging", "Copying and verifying mission update", Path.GetFileName(source), 0, 0, 0));
            if (request.Update.Kind == AndrewUpdateKind.Cumulative)
            {
                progress.Report(new InstallerProgress("AndrewUpdate", "Preparing cumulative Random & Everywhere update", Path.GetFileName(source), 20, 0, 1));
                var stagedPackage = Path.Combine(session.Staging, AndrewPackageFolder);
                var stagedJson = Path.Combine(stagedPackage, AndrewCumulativeRelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedJson)!);
                await ExtractCumulativeUpdateAsync(request.Update, stagedJson, cancellationToken).ConfigureAwait(false);
                ValidateStagedCumulativeUpdate(request.Update, stagedJson);
                progress.Report(new("Merge", "Applying mission update with recovery backups", AndrewPackageFolder, 60, 0, 0));
                transaction.MergePackage(stagedPackage, AndrewPackageFolder);
            }
            else
            {
                using var snapshot = ArchiveIdentity.Snapshot(request.Update, session.Downloads, cancellationToken);
                var root = snapshot.Update!.StablePackageRoot
                    ?? throw new InstallerException("ANDREW-002", "The stable update package root is missing.");
                progress.Report(new InstallerProgress("AndrewUpdate", "Extracting stable Random & Everywhere update", Path.GetFileName(source), 20, 0, 1));
                var stagedPackage = Path.Combine(session.Staging, AndrewPackageFolder);
                await ExtractPackageRootAsync(snapshot.Path, root, stagedPackage, cancellationToken).ConfigureAwait(false);
                VerifyPackageDirectory(stagedPackage, AndrewPackageFolder);
                QueueReceipt(community, "ANDREW_MISSION_PACK", stagedPackage, PackageFileInventory.HashTree(AndrewPackageFolder, stagedPackage));
                progress.Report(new("Merge", "Applying mission update with recovery backups", AndrewPackageFolder, 60, 0, 0));
                transaction.ReplacePackage(stagedPackage, AndrewPackageFolder);
            }

            progress.Report(new InstallerProgress("AndrewUpdate", "Random & Everywhere update installed", request.Update.Kind.ToString(), 72, 1, 1));
            // Only this package changed. Unrelated protected metadata must not
            // turn a mission-only update into maintenance of every installed pack.
            updatedLayouts = RunBuiltInLayoutGenerator(community, progress, cancellationToken,
                requiredPackageFolders: [AndrewPackageFolder], scopedPackageFolders: [AndrewPackageFolder], transaction: transaction, missionOnly: missionOnly);

            await RunMissionIndexAsync(community, progress, transaction, cancellationToken).ConfigureAwait(false);
            progress.Report(new("Verification", "Verifying installed mission files", community, 98, 0, 0));
            VerifyPackageDirectory(installed.PackagePath, AndrewPackageFolder);
            if (request.Update.Kind == AndrewUpdateKind.Cumulative)
            {
                ValidateJsonFile(installed.CumulativeTargetPath);
                PackageIntegrityOverrides.Record(DataStorageRoot, community, [installed.CumulativeTargetPath], transaction.WriteDataBytes);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new("Commit", "Saving verified installation state", community, 99, 0, 0));
            PersistReceipts(session, transaction);
            transaction.Commit();
        }
        catch (Exception exception)
        {
            DiscardReceipts(session);
            Log.Error("ANDREW-UPDATE-FAIL", "Random & Everywhere update failed; rollback started.", exception.ToString());
            ReportRollbackProgress(progress, community);
            try
            {
                transaction.Rollback();
                CleanupSession(session);
            }
            catch (Exception rollbackException)
            {
                Log.Error("ANDREW-ROLLBACK", "Random & Everywhere rollback failed.", rollbackException.ToString());
                throw new InstallerException("ANDREW-006", $"The update failed and rollback was incomplete. Logs: {Log.DirectoryPath}", new AggregateException(exception, rollbackException));
            }

            if (exception is OperationCanceledException) throw;
            throw exception is InstallerException
                ? exception
                : new InstallerException("ANDREW-005", $"The update failed and was rolled back: {exception.Message}", exception);
        }

        FinishCommittedOperation(session, progress,
            new InstallerProgress("Completed", "Random & Everywhere update completed successfully", request.Update.Kind.ToString(), 100, 1, 1), warnings);
        Log.Success("ANDREW-UPDATE", "Random & Everywhere update completed successfully.", new { request.Update.Kind, source, updatedLayouts, warnings });
        return new AndrewUpdateResult(true, false, request.Update.Kind, updatedLayouts, Log.DirectoryPath, warnings);
    }

    public void OpenLogDirectory()
    {
        // This method is invoked only by the explicit installer Save log button.
        Directory.CreateDirectory(LogDirectory);
        File.WriteAllText(Path.Combine(LogDirectory, "installer.log"), DiagnosticText);
        Process.Start(new ProcessStartInfo { FileName = LogDirectory, UseShellExecute = true });
    }

    public async Task<int> RefreshMissionFilesAsync(string communityPath, IProgress<InstallerProgress> progress, CancellationToken cancellationToken)
    {
        var community = ValidateCommunityPath(communityPath, requireWrite: true);
        using var operation = BeginOperation(community, cancellationToken);
        EnsureSimulatorClosed();
        var session = CreateSession("maintenance", community);
        var transaction = NewTransaction(community, session, cancellationToken);
        int count;
        try
        {
            transaction.PinPackages(GetMissionLayoutPackageFolders(community).Concat([H145BasePackageFolder]));
            RepairDependencies(community, Path.Combine(session.Root, "DependencyRepair"), transaction, cancellationToken);
            count = RunBuiltInLayoutGenerator(community, progress, cancellationToken, 0, 90, transaction: transaction);
            await RunMissionIndexAsync(community, progress, transaction, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            CleanupSession(session);
            throw;
        }
        FinishCommittedOperation(session);
        return count;
    }

    public void Dispose() => _httpHandler.Dispose();

    private void ReportRollbackProgress(IProgress<InstallerProgress> progress, string community)
    {
        try { progress.Report(new("Rollback", "Restoring original files", community, 0, 0, 0)); }
        catch (Exception error)
        {
            // A UI observer cannot own or prevent recovery of the original files.
            Log.Warning("INST-PROGRESS", "Progress listener failed during rollback; original-file recovery will continue.", error.GetType().Name);
        }
    }

    private sealed record BlockedPackages(HashSet<string> Folders, IReadOnlyList<string> Files);
    private sealed record StagedPackage(string Id, string Folder, string Path, IReadOnlyList<ExpectedPackageFile> Files, string ArchiveHash = "", string Version = "");

    private async Task<BlockedPackages> InstallPackagesAsync(
        PackageScanResult[] packages,
        string stagingRoot,
        InstallTransaction transaction,
        IProgress<InstallerProgress> progress,
        double startPercent,
        double endPercent,
        CancellationToken cancellationToken,
        bool recordReceipt = true,
        bool tolerateAppx = false,
        string? cumulativeStage = null)
    {
        Directory.CreateDirectory(stagingRoot);
        var staged = new List<StagedPackage>();
        for (var packageIndex = 0; packageIndex < packages.Length; packageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var package = packages[packageIndex];
            progress.Report(new("Staging", "Copying and verifying reviewed archive", package.Definition.DisplayName,
                Lerp(startPercent, endPercent, (double)packageIndex / Math.Max(1, packages.Length)), 0, 0));
            using var snapshot = recordReceipt ? ArchiveIdentity.Snapshot(package, Path.Combine(stagingRoot, "ReviewedInputs"), cancellationToken) : null;
            if (snapshot is not null) package = snapshot.Package!;
            var archivePath = package.ArchivePath ?? throw new InstallerException("PKG-006", $"Archive path missing for {package.Definition.DisplayName}.");
            var packageStage = Path.Combine(stagingRoot, package.Definition.Id);
            Directory.CreateDirectory(packageStage);
            progress.Report(new InstallerProgress("Extraction", $"Extracting {package.Definition.DisplayName}", Path.GetFileName(archivePath), Lerp(startPercent, endPercent, (double)packageIndex / Math.Max(1, packages.Length)), packageIndex, packages.Length));

            using var archive = ArchivePackageInspector.Open(archivePath);
            var budget = new ArchiveExtractionBudget();
            foreach (var root in package.Roots)
            {
                var stagedPackage = Path.Combine(packageStage, root.FolderName);
                Directory.CreateDirectory(stagedPackage);
                var archiveFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = ArchivePackageInspector.ValidateEntry(entry);
                    if (string.IsNullOrEmpty(normalized))
                    {
                        continue;
                    }

                    var relative = ArchiveDestination(package, root, normalized);

                    if (string.IsNullOrEmpty(relative))
                    {
                        continue;
                    }

                    var target = GetSafeChildPath(stagedPackage, relative);
                    if (entry.IsDirectory)
                    {
                        budget.DirectoryEntry();
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await using var input = entry.OpenEntryStream();
                    await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await budget.CopyAsync(input, output, entry.Size, cancellationToken, normalized).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    archiveFiles[relative] = entry.Size;
                }

                // Every file of the ZIP must be on disk at its size before anything is merged, whatever the version.
                var verified = FileInventories.VerifyStaged(package.Definition.Id, root.FolderName, stagedPackage, archiveFiles);
                if (!verified.KnownVersion)
                    Log.Info("INST-VERSION-UNKNOWN", "The archive is not one of the known inventories; every file of it was verified instead.",
                        new { package.Definition.Id, root.FolderName, files = archiveFiles.Count });
                var archiveHash = string.Empty;
                try { if (File.Exists(archivePath)) archiveHash = PackageFileHashCache.GetOrComputeHash(archivePath); } catch { }
                staged.Add(new(package.Definition.Id, root.FolderName, stagedPackage, verified.Files, archiveHash,
                    // The catalog minimum is a requirement, not evidence of the version on disk: only a known inventory identifies the version.
                    verified.KnownVersion ? package.Definition.MinimumVersion : string.Empty));
            }
        }
        // A late failing archive/root must not partially merge earlier staged packages.
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<string>();
        if (tolerateAppx)
        {
            // Standalone mission JSON is staged separately from archives, but belongs to
            // the same preflight and connected-package boundary before any merge starts.
            var preflight = staged.Select(item => (item.Id, item.Folder, item.Path)).ToList();
            if (cumulativeStage is not null) preflight.Add(("ANDREW_MISSION_PACK", AndrewPackageFolder, cumulativeStage));
            progress.Report(new("Originals", "Checking existing package files before backup", string.Empty, endPercent, 0, 0));
            foreach (var folder in preflight.Select(item => item.Folder).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                progress.Report(new("Originals", "Checking existing package files before backup", folder, endPercent, 0, 0));
                var files = transaction.InspectOriginals(folder, preflight.Where(item => item.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)).Select(item => item.Path), cancellationToken);
                if (files.Count == 0) continue;
                blocked.Add(folder); unreadable.AddRange(files);
            }
            // A logical package is indivisible. Shared roots propagate the block to all overlays.
            bool changed;
            do
            {
                changed = false;
                var ids = preflight.Where(item => blocked.Contains(item.Folder)).Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var item in preflight.Where(item => ids.Contains(item.Id))) changed |= blocked.Add(item.Folder);
            } while (changed);
        }
        foreach (var item in staged.Where(item => !blocked.Contains(item.Folder)))
        {
            cancellationToken.ThrowIfCancellationRequested(); EnsureSimulatorClosed();
            progress.Report(new("Merge", "Installing verified package files with recovery backups", item.Folder, endPercent, 0, 0));
            // Only the HEMS Objects pack may write the shared 68ponygt-actionpack-std-objects root; any other pack's copy is skipped (rule of 2026-11-08).
            transaction.MergePackage(item.Path, item.Folder, item.Id == "H145_HEMS_OBJECTS");
            // The receipt lists what this archive delivered and is verified on disk; files the shared-package protection kept untouched are not part of it.
            if (recordReceipt) QueueReceipt(transaction.Community, item.Id, item.Path,
                item.Files.Where(file => !transaction.IsPreservedShared(Path.Combine(transaction.Community, file.Path))).ToArray(),
                item.ArchiveHash, item.Version);
        }
        return new(blocked, unreadable);
    }

    private static async Task ExtractPackageRootAsync(
        string archivePath,
        DetectedPackageRoot root,
        string stagedPackage,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagedPackage);
        using var archive = ArchivePackageInspector.Open(archivePath);
        var budget = new ArchiveExtractionBudget();
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = ArchivePackageInspector.ValidateEntry(entry);
            if (string.IsNullOrEmpty(normalized)) continue;

            string relative;
            if (string.IsNullOrEmpty(root.RelativePath))
            {
                relative = normalized;
            }
            else if (normalized.StartsWith(root.RelativePath + "/", StringComparison.OrdinalIgnoreCase))
            {
                relative = normalized[(root.RelativePath.Length + 1)..];
            }
            else
            {
                continue;
            }

            if (string.IsNullOrEmpty(relative)) continue;
            var target = GetSafeChildPath(stagedPackage, relative);
            if (entry.IsDirectory)
            {
                budget.DirectoryEntry();
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.OpenEntryStream();
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await budget.CopyAsync(input, output, entry.Size, cancellationToken, normalized).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExtractCumulativeUpdateAsync(
        AndrewUpdateInspection update,
        string destination,
        CancellationToken cancellationToken)
    {
        if (update.ArchiveEntryPath is null)
        {
            await using var input = new FileStream(update.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await new ArchiveExtractionBudget().CopyAsync(input, output, input.Length, cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using var archive = ArchivePackageInspector.Open(update.SourcePath);
        var entry = archive.Entries.FirstOrDefault(candidate =>
            !candidate.IsDirectory &&
            ArchivePackageInspector.ValidateEntry(candidate).Equals(update.ArchiveEntryPath, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            throw new InstallerException("ANDREW-001", $"The cumulative update entry is missing: {update.ArchiveEntryPath}");

        await using var archiveInput = entry.OpenEntryStream();
        await using var fileOutput = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await new ArchiveExtractionBudget().CopyAsync(archiveInput, fileOutput, entry.Size, cancellationToken).ConfigureAwait(false);
        await fileOutput.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private int RunBuiltInLayoutGenerator(
        string community,
        IProgress<InstallerProgress> progress,
        CancellationToken cancellationToken,
        double startPercent = 78,
        double endPercent = 90,
        IReadOnlyCollection<string>? requiredPackageFolders = null,
        IReadOnlyCollection<string>? scopedPackageFolders = null,
        bool createMissingLayouts = false,
        InstallTransaction? transaction = null,
        bool missionOnly = false)
    {
        progress.Report(new("Layouts", "Preparing package layouts", community, startPercent, 0, 0));
        var packageFolders = GetCommunityLayoutPackageFolders(community);
        var requiredFolders = requiredPackageFolders?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var selectedFolders = scopedPackageFolders?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? GetMissionLayoutPackageFolders(community);
        var missingRequiredLayouts = requiredFolders
            .Where(required => !packageFolders.Contains(required, StringComparer.OrdinalIgnoreCase) &&
                !(createMissingLayouts && File.Exists(Path.Combine(GetSafeCommunityPackagePath(community, required), "manifest.json"))))
            .ToArray();
        Log.Info("LAYOUT-SCAN", "Community layout discovery completed.", new
        {
            community,
            discoveredCount = packageFolders.Length,
            packageFolders,
            requiredFolders,
            selectedFolders,
            missingRequiredLayouts
        });
        if (missingRequiredLayouts.Length > 0)
        {
            throw new InstallerException(
                "LAYOUT-007",
                $"Required package layout.json files were not found after the update: {string.Join(", ", missingRequiredLayouts)}");
        }
        var layouts = selectedFolders
            .Select(folder => GetSafeCommunityPackagePath(community, folder))
            .Select(directory =>
            {
                EnsureNoReparsePointsInsideRoot(community, directory);
                var logical = Path.Combine(directory, "layout.json");
                return (Logical: logical, Physical: transaction is null ? logical : transaction.ResolveFile(logical));
            })
            .Where(layout => File.Exists(layout.Physical) || createMissingLayouts && File.Exists(Path.Combine(Path.GetDirectoryName(layout.Physical)!, "manifest.json")))
            .Where(layout =>
            {
                RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(layout.Physical);
                return true;
            })
            .ToArray();

        var processed = 0;
        foreach (var (logicalLayout, layout) in layouts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new("Layouts", "Updating package layout", layout, startPercent + (endPercent - startPercent) * processed / Math.Max(1, layouts.Length), 0, 0));
            var before = CaptureLayoutDiagnostic(layout);
            Log.Info("LAYOUT-PACKAGE-START", "Regenerating package layout.json.", before);
            if (transaction is null) throw new InvalidOperationException("Layout updates require a durable transaction.");
            Available(cancellationToken, missionOnly);
            var manifest = Path.Combine(Path.GetDirectoryName(logicalLayout)!, "manifest.json");
            transaction.CaptureFile(logicalLayout);
            transaction.CaptureFile(manifest);
            var generated = GenerateLayoutMetadata(layout);
            transaction.WriteBytes(logicalLayout, generated.Layout);
            if (generated.Manifest is not null) transaction.WriteBytes(manifest, generated.Manifest);
            if (!TryValidateGeneratedLayout(layout, out var reason))
            {
                Log.Error("LAYOUT-PACKAGE-INVALID", "Generated layout.json did not pass post-write verification.", new
                {
                    before,
                    validationReason = reason
                });
                throw new InstallerException(
                    "LAYOUT-006",
                    $"layout.json verification failed after regeneration: {layout}. {reason}");
            }

            var after = CaptureLayoutDiagnostic(layout);
            Log.Success("LAYOUT-PACKAGE-COMPLETE", "Package layout.json was regenerated and verified.", new
            {
                before,
                after,
                hashChanged = !string.Equals(before.LayoutSha256, after.LayoutSha256, StringComparison.OrdinalIgnoreCase),
                writeTimeAdvanced = after.LayoutLastWriteUtc > before.LayoutLastWriteUtc
            });
            processed++;
            var overall = startPercent + (endPercent - startPercent) * processed / Math.Max(1, layouts.Length);
            progress.Report(new InstallerProgress("Layouts", "Updating layout.json files", $"{processed} / {layouts.Length}", overall, processed, layouts.Length));
        }

        Log.Success("LAYOUT-COMPLETE", "Selected layout files were regenerated and verified by the built-in generator.", new
        {
            processed,
            scope = scopedPackageFolders is null ? "AllCommunityPackages" : "SelectedPackages",
            selectedFolders
        });
        var logicalLayouts = layouts.Select(layout => layout.Logical);
        PackageIntegrityOverrides.Record(DataStorageRoot, community,
            logicalLayouts.Concat(logicalLayouts.Select(layout => Path.Combine(Path.GetDirectoryName(layout)!, "manifest.json")).Where(File.Exists)), transaction!.WriteDataBytes);
        return processed;
    }

    // Native indexing is awaited before commit/rollback; no child process can outlive it.
    private Task RunMissionIndexAsync(string community, IProgress<InstallerProgress> progress, InstallTransaction transaction, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            progress.Report(new InstallerProgress("MissionIndex", "Building mission index", community, 94, 0, 1));
            transaction.CaptureFile(Path.Combine(community, H145BasePackageFolder, "html_ui", "HPGH145-System", "GeneratedMissionIndex.json"));
            var count = MissionIndexGenerator.Generate(community, cancellationToken, (file, completed) =>
                progress.Report(new InstallerProgress("MissionIndex", "Indexing mission JSON", Path.GetRelativePath(community, file), 96, completed, completed)),
                warning => Log.Warning("INDEX-LINK", warning), transaction.WriteFile, transaction.StagingDirectory);
            Log.Success("INDEX-COMPLETE", "Mission index generated by the built-in C# generator.", new { community, missions = count });
            progress.Report(new InstallerProgress("MissionIndex", "Mission index updated", $"{count} missions", 98, count, count));
        }, cancellationToken);

    private static string ValidateCommunityPath(string path, bool requireWrite)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InstallerException("PATH-002", "Community folder is not selected.");
        }

        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (!Directory.Exists(full))
        {
            throw new InstallerException("PATH-002", $"Community folder does not exist: {full}");
        }

        var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar);
        // SpecialFolder.Windows is empty on platforms that have no Windows directory.
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) || windows.Length > 0 && IsSameOrNested(full, windows))
        {
            throw new InstallerException("PATH-003", $"Protected destination path selected: {full}");
        }

        var resolvedCommunity = Paths.CommunityPackagePaths.Community(full);
        if (requireWrite)
        {
            resolvedCommunity.Verify();
            var probe = Path.Combine(resolvedCommunity.PhysicalPath, $".rae-write-test-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(probe, "write-test");
                File.Delete(probe);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InstallerException("PATH-005", $"Community folder is not writable: {full}", exception);
            }
        }

        return full;
    }

    private void EnsureSimulatorClosed()
    {
        if (SimulatorRunning())
        {
            throw new InstallerException("SIM-004", "Microsoft Flight Simulator is running. Close it before continuing.");
        }
    }

    internal (long Data, long Community) InstallationDiskRequirement(string community, IReadOnlyList<PackageScanResult> packages, AndrewUpdateInspection? update)
    {
        var budget = packages.Count > 0 ? PackageDiskRequirement(community, packages) : (Data: 0L, Community: 0L);
        return update is null ? budget : ArchiveExtractionBudget.Combine(budget, UpdateDiskRequirement(community, update));
    }

    private (long Data, long Community) PackageDiskRequirement(string community, IReadOnlyList<PackageScanResult> packages)
    {
        var archiveBytes = packages.Where(package => package.ArchivePath is not null).Sum(package => new FileInfo(package.ArchivePath!).Length);
        var expanded = packages.Where(p => p.ArchivePath is not null).Sum(StagedArchiveBytes);
        var backups = packages.SelectMany(p => p.Roots).Select(r => r.FolderName).Distinct(StringComparer.OrdinalIgnoreCase)
            .Sum(folder => GetDirectorySizeSafe(Paths.CommunityPackagePaths.Package(community, folder, allowMissing: true).PhysicalPath));
        backups = checked(backups + MetadataBackupBytes(community, packages.SelectMany(p => p.Roots).Select(r => r.FolderName)));
        return ArchiveExtractionBudget.DiskRequirement(archiveBytes, expanded, backups);
    }

    private long MetadataBackupBytes(string community, IEnumerable<string> selectedFolders)
    {
        long bytes = 0;
        foreach (var folder in GetMissionLayoutPackageFolders(community).Concat(selectedFolders).Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (var name in new[] { "layout.json", "manifest.json" })
        {
            var path = GetSafeChildPath(GetSafeChildPath(community, folder), name);
            if (File.Exists(path)) bytes = checked(bytes + new FileInfo(path).Length);
        }
        var index = Path.Combine(community, H145BasePackageFolder, "html_ui", "HPGH145-System", "GeneratedMissionIndex.json");
        if (File.Exists(index)) bytes = checked(bytes + new FileInfo(index).Length);
        return bytes;
    }

    private string ArchiveDestination(PackageScanResult package, DetectedPackageRoot root, string normalized) =>
        root.RelativePath.Length == 0 ? normalized : normalized.StartsWith(root.RelativePath + "/", StringComparison.OrdinalIgnoreCase)
            ? normalized[(root.RelativePath.Length + 1)..]
            : FileInventories.AdditionalArchiveDestination(package.Definition.Id, root.FolderName, normalized) ?? string.Empty;

    private long StagedArchiveBytes(PackageScanResult package)
    {
        _ = ArchivePackageInspector.ExpandedBytes(package.ArchivePath!); // whole-archive entry/count/size limits
        using var archive = ArchivePackageInspector.Open(package.ArchivePath!);
        long size = 0;
        foreach (var root in package.Roots)
        foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
        {
            var relative = ArchiveDestination(package, root, ArchivePackageInspector.ValidateEntry(entry));
            if (relative.Length > 0) size = checked(size + entry.Size); // includes intentional extra-file overlays once per actual copy
        }
        return size;
    }

    internal void EnsureArchiveDiskSpace(string community, (long Data, long Community) budget, IEnumerable<string>? packages = null)
    {
        var dataRoot = Path.GetPathRoot(CompanionStoragePaths.ValidateRoot(DataStorageRoot, community))!;
        var destinations = packages is null ? [Paths.CommunityPackagePaths.Community(community).PhysicalPath] :
            packages.Select(name => Paths.CommunityPackagePaths.Package(community, name, allowMissing: true).PhysicalPath).ToArray();
        var required = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [dataRoot] = budget.Data };
        // Conservative aggregate budget on each actual destination volume; never check only
        // the drive holding the junction while writing to another drive.
        try
        {
            foreach (var drive in destinations.Select(path => Path.GetPathRoot(path)!).Distinct(StringComparer.OrdinalIgnoreCase))
                required[drive] = checked(required.GetValueOrDefault(drive) + budget.Community);
        }
        catch (OverflowException ex) { throw new InstallerException("PATH-008", "Combined disk-space estimate exceeds supported limits.", ex); }
        foreach (var (root, bytes) in required)
            if (bytes < 0 || AvailableSpace(root) < bytes) throw new InstallerException("PATH-008", $"Insufficient disk space on {root}; expanded staging/install/backup budget is {bytes / 1024 / 1024} MB.");
    }

    private void EnsureAndrewUpdateDiskSpace(string community, AndrewUpdateInspection update)
        => EnsureArchiveDiskSpace(community, UpdateDiskRequirement(community, update), [AndrewPackageFolder, H145BasePackageFolder]);

    private (long Data, long Community) UpdateDiskRequirement(string community, AndrewUpdateInspection update)
    {
        var sourceBytes = new FileInfo(update.SourcePath).Length;
        if (update.Kind == AndrewUpdateKind.Stable)
        {
            return ArchiveExtractionBudget.DiskRequirement(sourceBytes,
                ArchivePackageInspector.ExpandedBytes(update.SourcePath), checked(GetDirectorySizeSafe(DetectAndrewPackage(community).PackagePath) +
                    MetadataBackupBytes(community, [AndrewPackageFolder])));
        }
        var expanded = sourceBytes;
        if (update.ArchiveEntryPath is not null)
        {
            _ = ArchivePackageInspector.ExpandedBytes(update.SourcePath);
            using var archive = ArchivePackageInspector.Open(update.SourcePath);
            var entry = archive.Entries.SingleOrDefault(e => !e.IsDirectory &&
                ArchivePackageInspector.ValidateEntry(e).Equals(update.ArchiveEntryPath, StringComparison.OrdinalIgnoreCase))
                ?? throw new InstallerException("ANDREW-001", "The cumulative archive entry changed after inspection.");
            expanded = entry.Size;
        }
        var target = DetectAndrewPackage(community).CumulativeTargetPath;
        var backup = checked((File.Exists(target) ? new FileInfo(target).Length : 0) + MetadataBackupBytes(community, [AndrewPackageFolder]));
        return ArchiveExtractionBudget.DiskRequirement(sourceBytes, expanded, backup);
    }

    private void EnsureDataDiskSpace(string community, long bytes)
    {
        var root = CompanionStoragePaths.ValidateRoot(DataStorageRoot, community);
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (!drive.IsReady || drive.AvailableFreeSpace < bytes)
            throw new InstallerException("PATH-008", $"Insufficient space on the application data drive: {root}");
    }

    private SessionPaths CreateSession(string purpose, string community)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var name = $"{timestamp}-{purpose}-{Guid.NewGuid():N}";
        var storage = CompanionStoragePaths.ValidateRoot(DataStorageRoot, community);
        EnsureDataDiskSpace(community, 64L * 1024 * 1024);
        var root = CompanionStoragePaths.ManagedPath(storage, Path.Combine(_runtimeDirectoryName, "Sessions", name));
        var result = CreateSessionDirectories(root);
        CompanionStoragePaths.RejectLinks(root);
        return result;
    }

    // This runs only after verification/commit has left the rollback boundary. Diagnostics
    // or UI observers cannot undo committed files or send the operation back into rollback.
    private void FinishCommittedOperation(SessionPaths session, IProgress<InstallerProgress>? progress = null,
        InstallerProgress? completion = null, List<string>? warnings = null, bool retainBackups = true)
    {
        var cleanupAllowed = true;
        if (retainBackups && Directory.Exists(session.Backup))
        {
            try
            {
                var destination = PackageFileInventory.SafeFile(DataStorageRoot, "Backups/Packages/" + Path.GetFileName(session.Root));
                if (!Path.GetFullPath(session.Backup).StartsWith(Path.GetFullPath(session.Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unexpected backup retention source.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.Move(session.Backup, destination);
                warnings?.Add("Original files retained in backup: " + destination);
                Log.Info("INST-BACKUPS-RETAINED", "Original files retained after verified installation/repair.", destination);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                cleanupAllowed = false;
                warnings?.Add("Backup remains in the installation session: " + session.Backup + ". " + error.Message);
            }
        }
        if (cleanupAllowed) RunPostCommitAction(() => CleanupSession(session), "Temporary session cleanup failed after commit", warnings);
        if (progress is not null && completion is not null)
            RunPostCommitAction(() => progress.Report(completion), "Completion notification failed after commit", warnings);
    }

    private void RunPostCommitAction(Action action, string description, List<string>? warnings)
    {
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var warning = description + "; the committed files were kept. " + error.Message;
            warnings?.Add(warning);
            Log.Warning("POST-COMMIT-WARNING", warning, CreateExceptionDiagnostic(error));
        }
    }

    private void CleanupSession(SessionPaths session)
    {
        if (!Directory.Exists(session.Root)) return;
        if (Directory.Exists(session.Backup) && Directory.EnumerateFileSystemEntries(session.Backup).Any())
        {
            if (RandomEverywhereInstaller.Infrastructure.Recovery.DurableFileJournal.IsPending(session.Backup))
                throw new IOException("Pending package recovery cannot be cleaned: " + session.Backup);
            var retained = PackageFileInventory.SafeFile(DataStorageRoot, "Backups/Packages/" + Path.GetFileName(session.Root));
            Directory.CreateDirectory(Path.GetDirectoryName(retained)!);
            Directory.Move(session.Backup, retained);
        }
        var full = Path.GetFullPath(session.Root).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Directory.GetParent(full);
        if (parent is null || !parent.Name.Equals("Sessions", StringComparison.OrdinalIgnoreCase) ||
            parent.Parent is null || !parent.Parent.Name.Equals($".{_runtimeDirectoryName}", StringComparison.OrdinalIgnoreCase) &&
            !parent.Parent.Name.Equals(_runtimeDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException("PATH-003", $"Refusing to clean an unexpected runtime path: {full}");
        }
        try
        {
            Directory.Delete(full, recursive: true);
            DeleteDirectoryIfEmpty(parent.FullName);
            DeleteDirectoryIfEmpty(parent.Parent.FullName);
            Log.Info("SESSION-CLEAN", "Temporary downloads, staging files, and rollback backup were removed.", full);
        }
        catch (IOException exception)
        {
            // Cleanup is best-effort after a successful commit/rollback. A locked temporary
            // file must not turn an otherwise successful installation into a failure.
            Log.Warning("SESSION-CLEAN-PENDING", "Temporary session cleanup was deferred because a file is locked.", new { full, exception.Message });
        }
        catch (UnauthorizedAccessException exception)
        {
            Log.Warning("SESSION-CLEAN-PENDING", "Temporary session cleanup was deferred because access was denied.", new { full, exception.Message });
        }
    }

    private static void DeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static SessionPaths CreateSessionDirectories(string root)
    {
        var result = new SessionPaths(
            root,
            Path.Combine(root, "Downloads"),
            Path.Combine(root, "Staging"),
            Path.Combine(root, "Backup"));
        Directory.CreateDirectory(result.Downloads);
        Directory.CreateDirectory(result.Staging);
        Directory.CreateDirectory(result.Backup);
        return result;
    }

    private static IEnumerable<string> GetUserCfgCandidates(SimulatorType simulator)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (simulator == SimulatorType.Msfs2020)
        {
            yield return Path.Combine(appData, "Microsoft Flight Simulator", "UserCfg.opt");
            yield return Path.Combine(local, "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt");
        }
        else
        {
            yield return Path.Combine(appData, "Microsoft Flight Simulator 2024", "UserCfg.opt");
            yield return Path.Combine(local, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt");
        }
    }

    private static string GetSafeChildPath(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException("ZIP-004", $"Resolved extraction path escaped staging: {relative}");
        }
        return target;
    }

    private static bool IsSameOrNested(string candidate, string parent)
    {
        var fullCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar);
        var fullParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
        return fullCandidate.Equals(fullParent, StringComparison.OrdinalIgnoreCase) ||
               fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }


    internal static void GenerateLayoutFile(string layoutPath)
    {
        var generated = GenerateLayoutMetadata(layoutPath);
        var fullLayoutPath = Path.GetFullPath(layoutPath);
        var temporary = fullLayoutPath + ".rae-tmp";
        TryDelete(temporary);
        try
        {
            File.WriteAllBytes(temporary, generated.Layout);
            File.Move(temporary, fullLayoutPath, overwrite: true);
        }
        finally { TryDelete(temporary); }

        if (generated.Manifest is not null)
        {
            try { File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(fullLayoutPath)!, "manifest.json"), generated.Manifest); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record GeneratedPackageMetadata(byte[] Layout, byte[]? Manifest);

    // Build both byte sequences without mutating package metadata. Transactional callers
    // can persist the expected hashes before atomically activating either file.
    internal static GeneratedPackageMetadata GenerateLayoutMetadata(string layoutPath)
    {
        var fullLayoutPath = Path.GetFullPath(layoutPath);
        if (!Path.GetFileName(fullLayoutPath).Equals("layout.json", StringComparison.OrdinalIgnoreCase))
            throw new InstallerException("LAYOUT-006", $"The target file is not named layout.json: {fullLayoutPath}");

        var packageDirectory = Path.GetDirectoryName(fullLayoutPath)
            ?? throw new InstallerException("LAYOUT-006", $"Unable to determine the package folder: {fullLayoutPath}");
        if (!Directory.Exists(packageDirectory))
            throw new InstallerException("LAYOUT-006", $"Package folder does not exist: {packageDirectory}");

        var entries = EnumerateLayoutContent(packageDirectory)
            .OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var serializableEntries = entries.Select(entry => new Dictionary<string, object>
        {
            ["path"] = entry.Path,
            ["size"] = entry.Size,
            ["date"] = entry.Date
        }).ToArray();
        var document = new Dictionary<string, object> { ["content"] = serializableEntries };
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var json = JsonSerializer.Serialize(document, options).Replace("\r\n", "\n", StringComparison.Ordinal);
        var layoutBytes = System.Text.Encoding.UTF8.GetBytes(json);
        return new GeneratedPackageMetadata(layoutBytes,
            GenerateManifestTotalPackageSize(packageDirectory, entries, layoutBytes.Length, options));
    }

    internal static bool TryValidateGeneratedLayout(string layoutPath, out string reason)
    {
        try
        {
            var fullLayoutPath = Path.GetFullPath(layoutPath);
            var packageDirectory = Path.GetDirectoryName(fullLayoutPath)
                ?? throw new IOException("The package directory could not be determined.");
            var expected = EnumerateLayoutContent(packageDirectory)
                .ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
            using var stream = new FileStream(fullLayoutPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
            if (!document.RootElement.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                reason = "The content array is missing.";
                return false;
            }

            var actual = new Dictionary<string, LayoutContentEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in content.EnumerateArray())
            {
                if (!item.TryGetProperty("path", out var pathElement) ||
                    pathElement.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("size", out var sizeElement) ||
                    !sizeElement.TryGetInt64(out var size) ||
                    !item.TryGetProperty("date", out var dateElement) ||
                    !dateElement.TryGetInt64(out var date))
                {
                    reason = "At least one content entry is malformed.";
                    return false;
                }

                var path = pathElement.GetString()?.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(path) || !actual.TryAdd(path, new LayoutContentEntry(path, size, date)))
                {
                    reason = $"A content path is empty or duplicated: {path}";
                    return false;
                }
            }

            if (actual.Count != expected.Count)
            {
                reason = $"Entry count mismatch. Expected {expected.Count}, found {actual.Count}.";
                return false;
            }

            foreach (var expectedEntry in expected.Values)
            {
                if (!actual.TryGetValue(expectedEntry.Path, out var actualEntry))
                {
                    reason = $"Missing file entry: {expectedEntry.Path}";
                    return false;
                }
                if (actualEntry.Size != expectedEntry.Size)
                {
                    reason = $"Incorrect size for {expectedEntry.Path}. Expected {expectedEntry.Size}, found {actualEntry.Size}.";
                    return false;
                }
                if (actualEntry.Date != expectedEntry.Date)
                {
                    reason = $"Incorrect timestamp for {expectedEntry.Path}.";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InstallerException)
        {
            reason = exception.Message;
            return false;
        }
    }

    private static List<LayoutContentEntry> EnumerateLayoutContent(string packageDirectory)
    {
        var root = Path.GetFullPath(packageDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var entries = new List<LayoutContentEntry>();
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            foreach (var directory in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new InstallerException("PATH-007", $"Reparse point detected while generating layout.json: {directory}");
                pending.Enqueue(directory);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new InstallerException("PATH-007", $"Reparse point detected while generating layout.json: {file}");
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (ShouldExcludeFromLayout(relative)) continue;
                var info = new FileInfo(file);
                entries.Add(new LayoutContentEntry(relative, info.Length, info.LastWriteTimeUtc.ToFileTimeUtc()));
            }
        }
        return entries;
    }

    private static bool ShouldExcludeFromLayout(string relativePath) =>
        relativePath.StartsWith("_CVT_", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("layout.json", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("MSFSLayoutGenerator.exe", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("layout.json.rae-tmp", StringComparison.OrdinalIgnoreCase);

    private static byte[]? GenerateManifestTotalPackageSize(
        string packageDirectory,
        IReadOnlyCollection<LayoutContentEntry> entries,
        long layoutBytes,
        JsonSerializerOptions options)
    {
        var manifestPath = Path.Combine(packageDirectory, "manifest.json");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath));
            if (node is not System.Text.Json.Nodes.JsonObject manifest ||
                !manifest.ContainsKey("total_package_size"))
            {
                return null;
            }

            // The 20-character field fits every nonnegative Int64 total, so its
            // UTF-8 serialized length is identical before and after substitution.
            manifest["total_package_size"] = new string('0', 20);
            var manifestBytes = System.Text.Encoding.UTF8.GetByteCount(manifest.ToJsonString(options));
            var total = checked(entries.Sum(entry => entry.Size) + manifestBytes + layoutBytes);
            manifest["total_package_size"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(20, '0');
            return System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString(options));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or OverflowException)
        {
            // A malformed optional manifest size field must not invalidate an otherwise
            // correct layout.json. Package validation reports manifest problems separately.
        }
        return null;
    }

    private static LayoutDiagnosticSnapshot CaptureLayoutDiagnostic(string layoutPath)
    {
        var fullLayoutPath = Path.GetFullPath(layoutPath);
        var packageDirectory = Path.GetDirectoryName(fullLayoutPath)
            ?? throw new InstallerException("LAYOUT-006", $"Unable to determine the package folder: {fullLayoutPath}");
        var entries = EnumerateLayoutContent(packageDirectory);
        var layoutInfo = new FileInfo(fullLayoutPath);
        string? manifestTotalPackageSize = null;
        var manifestPath = Path.Combine(packageDirectory, "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (manifest.RootElement.TryGetProperty("total_package_size", out var total))
                    manifestTotalPackageSize = total.ToString();
            }
            catch (JsonException)
            {
                manifestTotalPackageSize = "<invalid-json>";
            }
        }

        return new LayoutDiagnosticSnapshot(
            Path.GetFileName(packageDirectory),
            fullLayoutPath,
            entries.Count,
            entries.Sum(entry => entry.Size),
            entries.Count == 0 ? 0 : entries.Max(entry => entry.Path.Length),
            layoutInfo.Exists ? layoutInfo.Length : 0,
            layoutInfo.Exists ? ComputeSha256(fullLayoutPath) : null,
            layoutInfo.Exists ? layoutInfo.LastWriteTimeUtc : null,
            File.Exists(manifestPath),
            manifestTotalPackageSize);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static object CreateExceptionDiagnostic(Exception exception)
    {
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(exception, "Installer");
        return new
        {
        type = exception.GetType().FullName,
        exception.Message,
        exception.StackTrace,
        innerType = exception.InnerException?.GetType().FullName,
        innerMessage = exception.InnerException?.Message
        };
    }

    private static double Lerp(double start, double end, double amount) => start + (end - start) * amount;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// File.Copy fails with "the specified file could not be encrypted" when the source carries the NTFS Encrypted attribute
    /// (a package folder encrypted by the user) and the destination cannot be encrypted. Copying the readable content works.
    /// </summary>
    internal static void CopyFileTolerant(string source, string destination, bool overwrite)
    {
        try { RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(source, destination, overwrite); }
        catch (IOException) when (File.Exists(source) && (File.GetAttributes(source) & FileAttributes.Encrypted) != 0)
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(destination, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    // Maintenance does not rewrite layouts belonging to unrelated add-ons or H145 packages.
    private string[] GetMissionLayoutPackageFolders(string community) =>
        InspectCommunityPackages(community, SimulatorType.Msfs2024)
            .Where(package => package.State is PackageState.Installed or PackageState.Incomplete) // a damaged package still needs its layout rewritten
            .SelectMany(package => package.Roots)
            .Select(root => root.FolderName)
            .Where(folder => !folder.Equals(H145BasePackageFolder, StringComparison.OrdinalIgnoreCase) && !folder.Equals(H145ActionPackFolder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string[] GetCommunityLayoutPackageFolders(string community)
    {
        var fullCommunity = Path.GetFullPath(community).TrimEnd(Path.DirectorySeparatorChar);
        EnsureNoReparsePointsInsideRoot(fullCommunity, fullCommunity);
        return Directory.EnumerateDirectories(fullCommunity)
            .Select(TryCreateCommunityPackageProbe).OfType<CommunityPackageProbe>()
            .Where(probe => File.Exists(Paths.CommunityPackagePaths.Package(fullCommunity, probe.FolderName).File("layout.json")))
            .Select(probe => probe.FolderName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }


    private sealed record PendingReceipt(string Stage, string Community, string Id, IReadOnlyList<ExpectedPackageFile> Files, string ArchiveHash = "", string Version = "");
    private readonly List<PendingReceipt> _pendingReceipts = [];

    // Receipts participate in the same journal as package writes; rollback restores their previous state.
    private void QueueReceipt(string community, string id, string stage, IReadOnlyList<ExpectedPackageFile> files, string archiveHash = "", string version = "")
    {
        lock (_pendingReceipts) _pendingReceipts.Add(new(Path.GetFullPath(stage), Path.GetFullPath(community), id, files, archiveHash, version));
    }

    private void PersistReceipts(SessionPaths session, InstallTransaction transaction)
    {
        PendingReceipt[] mine;
        var sessionRoot = Path.GetFullPath(session.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        lock (_pendingReceipts)
        {
            mine = _pendingReceipts.Where(item => item.Stage.StartsWith(sessionRoot, StringComparison.OrdinalIgnoreCase)).ToArray();
            _pendingReceipts.RemoveAll(item => mine.Contains(item) || !Directory.Exists(item.Stage));
        }
        foreach (var item in mine)
            PackageInstallReceipts.Record(DataStorageRoot, item.Community, item.Id, item.Files, item.ArchiveHash, item.Version, transaction.WriteDataBytes);
    }

    // A failed or cancelled operation leaves nothing queued: the engine lives as long as the application, and a retry of the same package
    // with a different archive must be verified only against its own file list.
    private void DiscardReceipts(SessionPaths session)
    {
        var sessionRoot = Path.GetFullPath(session.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        lock (_pendingReceipts) _pendingReceipts.RemoveAll(item => item.Stage.StartsWith(sessionRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(item.Stage));
    }

    // The files that were just installed, judged against what the archive delivered (not against an old version).
    private void VerifyInstalledReceipts(string community, string id)
    {
        PendingReceipt[] mine;
        lock (_pendingReceipts) mine = _pendingReceipts.Where(item => item.Id == id &&
            item.Community.Equals(Path.GetFullPath(community), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (mine.Length == 0) return;
        var report = PackageFileInventory.InspectReceipt(mine.SelectMany(item => item.Files).ToArray(), community);
        if (report.Verdict != IntegrityVerdict.ReceiptExact)
            throw new InstallerException("INST-006", $"Full package verification failed: {id}. {report.Detail}");
        Log.Success("INST-VERIFIED-FILES", "Every file of the archive verified on disk.", new { id, report.Checked });
    }

    private void VerifyInstalledPackages(string community, IEnumerable<PackageScanResult> packages)
    {
        foreach (var package in packages)
        {
          foreach (var root in package.Roots)
          {
            var destination = GetSafeCommunityPackagePath(community, root.FolderName);
            EnsureNoReparsePointsInsideRoot(community, destination);
            if (!File.Exists(Path.Combine(destination, "manifest.json")) || !File.Exists(Path.Combine(destination, "layout.json")))
            {
                throw new InstallerException("INST-006", $"Installed package verification failed: {root.FolderName}");
            }
          }
          VerifyInstalledReceipts(community, package.Definition.Id);
        }
    }

    private static string GetSafeCommunityPackagePath(string community, string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            folderName is "." or ".." ||
            folderName.Contains(Path.DirectorySeparatorChar) ||
            folderName.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new InstallerException("PKG-006", $"Invalid package folder name: {folderName}");
        }

        var fullCommunity = Path.GetFullPath(community).TrimEnd(Path.DirectorySeparatorChar);
        var destination = Path.GetFullPath(Path.Combine(fullCommunity, folderName));
        if (!destination.StartsWith(fullCommunity + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InstallerException("PATH-003", $"Package destination escaped Community: {destination}");
        return destination;
    }

    private static void EnsureNoReparsePointsInsideRoot(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        if (!fullCandidate.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException("PATH-003", $"Path escaped the selected Community folder: {fullCandidate}");
        }

        var relative = Path.GetRelativePath(fullRoot, fullCandidate);
        if (relative == ".") { _ = Paths.CommunityPackagePaths.Community(fullRoot); return; }
        var parts = relative.Split(Path.DirectorySeparatorChar, 2);
        var package = Paths.CommunityPackagePaths.Package(fullRoot, parts[0], allowMissing: true);
        if (parts.Length > 1) _ = package.File(parts[1]);
    }

    private static CommunityPackageProbe? TryCreateCommunityPackageProbe(string directory)
    {
        try { return CreateCommunityPackageProbe(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Package inspection skipped {0}: {1}", directory, error.Message); return null; }
    }

    private static CommunityPackageProbe CreateCommunityPackageProbe(string packageDirectory)
    {
        var folderName = Path.GetFileName(packageDirectory);
        var resolved = Paths.CommunityPackagePaths.Resolve(packageDirectory, true);
        var manifest = ReadBoundedTextFile(
            resolved.File("manifest.json"),
            512 * 1024);
        var layout = ReadBoundedTextFile(
            resolved.File("layout.json"),
            32 * 1024 * 1024);
        var evidence = string.Concat(folderName, "\n", manifest, "\n", layout)
            .Replace('\\', '/')
            .ToLowerInvariant();

        return new CommunityPackageProbe(
            packageDirectory,
            folderName,
            evidence,
            resolved.PhysicalPath);
    }

    private static string ReadBoundedTextFile(string path, long maximumBytes)
    {
        if (!File.Exists(path)) return string.Empty;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maximumBytes) return string.Empty;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    // The check paths of the mission (mission-src/macros/01-bootstrap-settings.json and the requirements of the dispatch categories).
    private static readonly Dictionary<string, string[]> ObjectMarkers = new Dictionary<string, string[]>
    {
        ["FR_VEHICLES"] = ["hpg-fr-crash-vtt-down"],
        ["30WEST_HEMS"] = ["30West_Deer", "30West_Organcooler"],
        ["30WEST_SMOKE"] = ["smoke"],
        ["DE_VEHICLES"] = ["68ponyGT_DE_Ambulance1_LP"],
        ["IT_VEHICLES"] = ["68ponyGT_IT_Ambulance1_LP"],
        ["US_VEHICLES"] = ["68ponyGT_US_Ambulance1_LP"],
        ["NL_VEHICLES"] = ["68ponyGT_NL_Ambulance1_LP"],
        ["UK_VEHICLES"] = ["68ponyGT_UK_Ambulance1_LP"],
        ["H145_HEMS_OBJECTS"] = ["68ponyGT_Bulldozer_FD14E_LP"]
    };

    private static bool IsInstalledPackageMatch(string packageId, CommunityPackageProbe probe)
    {
        var folder = probe.FolderName.ToLowerInvariant();
        var identity = probe.Evidence;
        bool FolderHas(params string[] values) => values.All(value =>
            folder.Contains(value, StringComparison.OrdinalIgnoreCase));

        // Identify candidate packages here; completeness is checked separately before Installed is returned.
        // (the folder name proves nothing: 30west-hems-objects-2024 is only a patch of 30west-hems-objects).
        if (ObjectMarkers.TryGetValue(packageId, out var markers))
            // The mission pack ships sound overlays inside 68ponyGT_DE/IT_Ambulance1_LP: those folders are not the vehicle packs (issue 112).
            return !probe.FolderName.Equals(AndrewPackageFolder, StringComparison.OrdinalIgnoreCase) && markers.Any(marker => Directory.Exists(Path.Combine(probe.FullPath, "SimObjects", "Airplanes", marker))) ||
                packageId == "30WEST_HEMS" && folder == "30west-hems-objects";

        return packageId switch
        {
            "ANDREW_MISSION_PACK" =>
                probe.FolderName.Equals(AndrewPackageFolder, StringComparison.OrdinalIgnoreCase),
            "BUNDLE_VOICE_PACK" =>
                FolderHas("kekkeru", "voice", "pack") ||
                FolderHas("bundle", "voice") ||
                identity.Contains("/sound/kekr.kek.", StringComparison.OrdinalIgnoreCase),
            "DUSTIN_VOICE_PACK" =>
                FolderHas("dustin", "voice") ||
                identity.Contains("/sound/dustin.", StringComparison.OrdinalIgnoreCase),
            "ITALIAN_VOICE_PACK" =>
                FolderHas("italian", "voice") ||
                identity.Contains("/sound/italian.", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static void VerifyPackageDirectory(string packagePath, string displayName)
    {
        if (!Directory.Exists(packagePath) ||
            !File.Exists(Path.Combine(packagePath, "manifest.json")) ||
            !File.Exists(Path.Combine(packagePath, "layout.json")))
        {
            throw new InstallerException("ANDREW-005", $"Installed package verification failed: {displayName}");
        }
    }

    private static void ValidateJsonFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            ValidateJsonStream(stream, Path.GetFileName(path));
        }
        catch (JsonException exception)
        {
            throw new InstallerException("ANDREW-002", $"The cumulative update is not valid JSON: {Path.GetFileName(path)}", exception);
        }
    }

    private static AndrewUpdateVersion ReadAndrewVersionFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadAndrewVersionStream(stream, Path.GetFileName(path));
        }
        catch (JsonException exception)
        {
            throw new InstallerException("ANDREW-002", $"The cumulative update is not valid JSON: {Path.GetFileName(path)}", exception);
        }
    }

    private static AndrewUpdateVersion ReadAndrewVersionStream(Stream stream, string displayName)
    {
        try
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            // Current upstream releases identify their revision in the mission title.
            // Retain macro-only compatibility for older cumulative packages.
            if (TryGetProperty(document.RootElement, "id", out var identity) &&
                identity.ValueKind == JsonValueKind.String && identity.GetString() == MissionReleaseVersion.MissionId &&
                TryGetProperty(document.RootElement, "title", out var title) && title.ValueKind == JsonValueKind.String &&
                MissionReleaseVersion.FromTitle(title.GetString()) is { } titleVersion)
                return titleVersion;
            if (!TryGetProperty(document.RootElement, "macros", out var macros) ||
                !TryGetProperty(macros, "version check", out var versionCheck) ||
                versionCheck.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("The macros/version check array is missing.");
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in versionCheck.EnumerateArray())
            {
                if (!TryGetProperty(item, "set", out var set) ||
                    !TryGetProperty(set, "local", out var local) ||
                    local.ValueKind != JsonValueKind.String ||
                    !TryGetProperty(item, "value", out var value))
                {
                    continue;
                }

                var name = local.GetString();
                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(text))
                    values[name] = text;
            }

            if (!values.TryGetValue("MISSION_VERSION", out var missionVersion) ||
                !values.TryGetValue("DEV_VERSION", out var devVersion))
            {
                throw new JsonException("MISSION_VERSION or DEV_VERSION is missing.");
            }
            ValidateVersionComponents(missionVersion, "MISSION_VERSION");
            ValidateVersionComponents(devVersion, "DEV_VERSION");
            values.TryGetValue("DEV_TYPE", out var devType);
            return new AndrewUpdateVersion(missionVersion, devVersion, devType);
        }
        catch (JsonException exception)
        {
            throw new InstallerException(
                "ANDREW-002",
                $"Unable to read the Random & Everywhere version from {displayName}.",
                exception);
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static void ValidateVersionComponents(string version, string field)
    {
        var parts = version.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(part => part.Length == 0 || !int.TryParse(part, out _)))
            throw new JsonException($"{field} has an unsupported value: {version}");
    }

    private static int CompareAndrewVersions(AndrewUpdateVersion left, AndrewUpdateVersion right)
    {
        return MissionReleaseVersion.Compare(left, right);
    }

    private static void ValidateJsonStream(Stream stream, string displayName)
    {
        try
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            if (document.RootElement.ValueKind is not JsonValueKind.Object and not JsonValueKind.Array)
                throw new JsonException("The JSON root must be an object or array.");
        }
        catch (JsonException exception)
        {
            throw new InstallerException("ANDREW-002", $"The cumulative update is not valid JSON: {displayName}", exception);
        }
    }

    [GeneratedRegex("InstalledPackagesPath\\s+\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase)]
    private static partial Regex InstalledPackagesPathRegex();
    [GeneratedRegex("^Version_(\\d+)\\.txt$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionMarkerRegex();

    private sealed record SessionPaths(string Root, string Downloads, string Staging, string Backup);
    private sealed record CommunityPackageProbe(string FullPath, string FolderName, string Evidence, string PhysicalPath);
    private sealed record LayoutContentEntry(string Path, long Size, long Date);
    private sealed record LayoutDiagnosticSnapshot(
        string PackageFolder,
        string LayoutPath,
        int EntryCount,
        long ContentBytes,
        int LongestRelativePath,
        long LayoutBytes,
        string? LayoutSha256,
        DateTime? LayoutLastWriteUtc,
        bool ManifestExists,
        string? ManifestTotalPackageSize);
}
