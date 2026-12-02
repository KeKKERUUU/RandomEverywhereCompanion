using RandomEverywhereInstaller.Infrastructure.Updates;
using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>One repository asset: relative path, size and Git blob hash. Legacy flat WAV descriptions remain readable.</summary>
public sealed record BasepackSoundFile(string Name, long Size, string BlobSha)
{
    // Empty is the legacy flat sound/ contract. New paths retain exact upstream casing.
    public string SourcePath { get; init; } = "";
}

/// <summary>Missing and changed authored Basepack files; unrelated local content is never a deletion target.</summary>
public sealed record BasepackSoundPlan(string Commit, IReadOnlyList<BasepackSoundFile> Missing, IReadOnlyList<BasepackSoundFile> Changed)
{
    public int Count => Missing.Count + Changed.Count;
    public string? SourcePackage { get; init; }
    /// <summary>The ref the files are downloaded from when it is not <see cref="Commit"/>: "main" when the plan comes from the mission index (identity is then the Basepack tree hash).</summary>
    public string? SourceRef { get; init; }
    public bool SourceAvailable { get; init; } = true;
}

public sealed record BasepackSoundResult(int Added, int Replaced, string? BackupPath);

/// <summary>
/// Updates authored basepack/ assets from a pinned mission revision, retaining legacy sound/ compatibility:
/// the repository tree is the manifest (name, size, git blob hash), every download is verified against it, replaced files are zipped first and layout.json is rebuilt.
/// New wav files of a mission build, such as the crash screams, reach an existing installation this way.
/// </summary>
public sealed partial class BasepackSoundUpdateService
{
    public const string Repository = "davierosoft/HEMS-random-everywhere-mission";
    internal const long MaximumFileBytes = 256L * 1024 * 1024;
    internal const long MaximumTotalBytes = 2L * 1024 * 1024 * 1024;
    internal const int MaximumFiles = 4096;
    internal Func<bool> SimulatorRunning { get; set; } = MapTilePatchService.SimulatorRunning;
    internal Action<string>? Checkpoint { get; set; }
    private readonly HttpClient _client;
    private readonly string _treeUrl;
    private readonly string _rawBase;
    private readonly string _commitUrl;
    private readonly Func<CancellationToken, Task<Updates.UpdateIndex?>>? _index;

    public BasepackSoundUpdateService() : this(CreateClient(), "https://api.github.com/repos/" + Repository + "/git/trees/{commit}?recursive=1", "https://raw.githubusercontent.com/" + Repository + "/",
        "https://api.github.com/repos/" + Repository + "/commits/main")
    {
        _index = async token => { using var service = new Updates.UpdateIndexService(); return await service.GetAsync(token).ConfigureAwait(false); };
    }

    public BasepackSoundUpdateService(HttpClient client, string treeUrl, string rawBase, string commitUrl)
    { _client = client; _treeUrl = treeUrl; _rawBase = rawBase; _commitUrl = commitUrl; }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new Updates.ETagCacheHandler(new Updates.GuardedHttpClientHandler()), disposeHandler: true) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RandomEverywhereCompanion-BasepackSounds/1.0");
        return client;
    }

    /// <summary>The git blob hash of a file: SHA-1 of "blob &lt;size&gt;\0" followed by the bytes, as git and GitHub compute it.</summary>
    public static string BlobSha(string path)
    {
        using var input = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + input.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
        var buffer = new byte[81920]; int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static (string Commit, IReadOnlyList<BasepackSoundFile> Files) ParseTree(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean()) throw new InvalidDataException("The repository listing is truncated.");
        var files = new List<BasepackSoundFile>();
        var items = root.GetProperty("tree").EnumerateArray().ToArray();
        var full = items.Any(item => (item.GetProperty("path").GetString() ?? "").StartsWith("basepack/", StringComparison.Ordinal));
        foreach (var item in items)
        {
            var path = item.GetProperty("path").GetString() ?? "";
            if (full)
            {
                if (!path.StartsWith("basepack/", StringComparison.Ordinal)) continue;
                if (item.GetProperty("type").GetString() == "tree" && item.GetProperty("mode").GetString() == "040000") continue;
                if (item.GetProperty("type").GetString() != "blob" ||
                    !item.TryGetProperty("mode", out var regularMode) || regularMode.GetString() is not ("100644" or "100755"))
                    throw new InvalidDataException("The Basepack tree contains a link or nonregular entry: " + path);
                var relative = path["basepack/".Length..];
                ValidatePackagePath(relative);
                if (relative.Equals("layout.json", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("hpgmission/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The Basepack source must not replace generated layout or mission content: " + path);
                files.Add(new(relative, item.GetProperty("size").GetInt64(), item.GetProperty("sha").GetString() ?? "") { SourcePath = path });
                continue;
            }
            if (item.GetProperty("type").GetString() != "blob") continue;
            if (!path.StartsWith("sound/", StringComparison.Ordinal) || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) continue;
            var name = path["sound/".Length..];
            // The delivery contract contains immediate sound/*.wav files; nested assets
            // remain outside this updater, while traversal-like names are rejected.
            if (name.Contains('/') && !name.Contains("..", StringComparison.Ordinal)) continue;
            ValidateName(name);
            if (item.TryGetProperty("mode", out var mode) && mode.GetString() is not ("100644" or "100755"))
                throw new InvalidDataException("The sound manifest contains a nonregular file.");
            files.Add(new BasepackSoundFile(name, item.GetProperty("size").GetInt64(), item.GetProperty("sha").GetString() ?? ""));
        }
        ValidateFiles(files);
        return (root.TryGetProperty("sha", out var sha) ? sha.GetString() ?? "main" : "main", files);
    }

    public static BasepackSoundPlan Compare(string soundFolder, string commit, IReadOnlyList<BasepackSoundFile> repository)
    {
        if (!IsSha(commit, 40)) throw new InvalidDataException("Invalid mission commit identity.");
        ValidateFiles(repository);
        CompanionStoragePaths.RejectLinks(soundFolder);
        var missing = new List<BasepackSoundFile>(); var changed = new List<BasepackSoundFile>();
        foreach (var file in repository)
        {
            var local = CompanionStoragePaths.ManagedPath(soundFolder, ResolveRelative(soundFolder, file.Name));
            if (!BasepackSoundTransaction.Exists(local)) missing.Add(file);
            else if (new FileInfo(local).Length != file.Size || !BlobSha(local).Equals(file.BlobSha, StringComparison.OrdinalIgnoreCase)) changed.Add(file);
        }
        return new BasepackSoundPlan(commit, missing, changed);
    }

    public async Task<BasepackSoundPlan> PlanAsync(string community, CancellationToken token)
    {
        community = BasepackSoundTransaction.Community(community);
        var package = BasepackSoundTransaction.Package(community);
        var (pinnedCommit, files, sourceRef) = await ReadSourceAsync(token).ConfigureAwait(false);
        if (files.Count == 0) return new(pinnedCommit, [], []) { SourcePackage = package, SourceAvailable = false };
        var full = files[0].SourcePath.Length > 0;
        var soundFolder = full ? package : CompanionStoragePaths.ManagedPath(package, BasepackSoundTransaction.LegacySoundRelative.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(soundFolder)) throw new InstallerException("SND-001", "The mission pack (Basepack) is not installed in this Community folder.");
        // Use an explicit commit identity rather than depending on the trees endpoint's SHA semantics.
        return (await Task.Run(() => Compare(soundFolder, pinnedCommit, files), token).ConfigureAwait(false)) with { SourcePackage = package, SourceRef = sourceRef };
    }

    public static bool HasPendingRecovery(string dataRoot) => BasepackSoundTransaction.Pending(dataRoot);

    public static int RecoverPending(string community, string dataRoot, Func<bool>? simulatorRunning = null)
    {
        if (!Directory.Exists(BasepackSoundTransaction.RecoveryRoot(dataRoot, community))) return 0;
        using var operationLock = BasepackSoundTransaction.Acquire(dataRoot, community);
        return BasepackSoundTransaction.Recover(community, dataRoot, simulatorRunning ?? MapTilePatchService.SimulatorRunning);
    }

    public Task<BasepackSoundResult> ApplyAsync(string community, BasepackSoundPlan plan, string backupRoot, string dataRoot, bool replaceChanged, CancellationToken token)
        => ApplyAsync(community, plan, backupRoot, dataRoot, replaceChanged, null, token);

    public async Task<BasepackSoundResult> ApplyAsync(string community, BasepackSoundPlan plan, string backupRoot, string dataRoot, bool replaceChanged, IProgress<InstallerProgress>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!IsSha(plan.Commit, 40) || plan.Missing is null || plan.Changed is null)
            throw new InvalidDataException("Invalid sound-update plan.");
        ValidateFiles(plan.Missing.Concat(plan.Changed));
        community = BasepackSoundTransaction.Community(community);
        if (!Path.IsPathFullyQualified(backupRoot)) throw new IOException("An absolute backup directory is required.");
        backupRoot = Path.GetFullPath(backupRoot);
        CompanionStoragePaths.RejectLinks(backupRoot);
        if (CompanionStoragePaths.IsWithin(backupRoot, community) || CompanionStoragePaths.IsWithin(dataRoot, backupRoot))
            throw new IOException("Sound recovery must be outside Community and the disposable backup directory.");
        using var operationLock = BasepackSoundTransaction.Acquire(dataRoot, community);
        BasepackSoundTransaction.Recover(community, dataRoot, SimulatorRunning);
        var package = BasepackSoundTransaction.Package(community);
        if (plan.SourcePackage is not null)
            PackagePathException.RequireSameTarget(Path.Combine(community, MissionSoundCheck.PackFolder), plan.SourcePackage, package);
        if (CompanionStoragePaths.IsWithin(backupRoot, package) || CompanionStoragePaths.IsWithin(dataRoot, package))
            throw new IOException("Sound backups and recovery must be outside the physical Basepack.");
        var wanted = plan.Missing.Concat(replaceChanged ? plan.Changed : []).ToArray();
        if (wanted.Length == 0) return new BasepackSoundResult(0, 0, null);
        var full = wanted[0].SourcePath.Length > 0;
        BasepackSoundTransaction.CheckAvailable(SimulatorRunning, token);
        var transaction = BasepackSoundTransaction.Create(community, dataRoot, plan.Commit, full);
        try
        {
            transaction.Prepare(wanted, plan.Missing.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase), SimulatorRunning, token);
            Checkpoint?.Invoke("prepared");
            var expectedHashes = new string[wanted.Length];
            var totalBytes = wanted.Sum(file => file.Size); long downloadedBytes = 0;
            for (var index = 0; index < wanted.Length; index++)
            {
                BasepackSoundTransaction.CheckAvailable(SimulatorRunning, token);
                var file = wanted[index];
                var target = transaction.DownloadPath(index);
                using (var response = await _client.GetAsync(SourceUrl(plan.SourceRef ?? plan.Commit, file), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength is { } length && length != file.Size)
                        throw new InvalidDataException("The sound download has an unexpected size: " + file.Name);
                    using var input = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var blob = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    blob.AppendData(Encoding.ASCII.GetBytes("blob " + file.Size.ToString(CultureInfo.InvariantCulture) + "\0"));
                    var buffer = new byte[81920]; long total = 0; int read;
                    while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > file.Size) throw new InvalidDataException("Sound download exceeds its declared size: " + file.Name);
                        blob.AppendData(buffer, 0, read); content.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        downloadedBytes += read;
                        progress?.Report(new("BasepackDownload", "Downloading Basepack", file.Name, 75d * downloadedBytes / totalBytes, downloadedBytes, totalBytes));
                    }
                    output.Flush(true);
                    if (total != file.Size || !Convert.ToHexString(blob.GetHashAndReset()).Equals(file.BlobSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The downloaded file does not match the repository: " + file.Name);
                    expectedHashes[index] = Convert.ToHexString(content.GetHashAndReset());
                }
            }
            var replaced = plan.Changed.Where(file => wanted.Contains(file)).ToArray();
            transaction.ValidateOriginals();
            var backup = CreateBackup(backupRoot, transaction, replaced);
            transaction.ValidateOriginals();
            for (var index = 0; index < wanted.Length; index++)
            {
                transaction.Activate(Destination(wanted[index]), transaction.DownloadPath(index),
                    expectedHashes[index], wanted[index].Size, SimulatorRunning, token);
                Checkpoint?.Invoke("sound:" + index.ToString(CultureInfo.InvariantCulture));
            }
            if (full || transaction.OriginallyPresent("layout.json"))
            {
                var layout = CompanionStoragePaths.ManagedPath(package, ResolveRelative(package, "layout.json"));
                var metadata = InstallerEngine.GenerateLayoutMetadata(layout);
                transaction.ActivateMetadata("layout.json", metadata.Layout, SimulatorRunning, token);
                Checkpoint?.Invoke("layout");
                if (!full && metadata.Manifest is not null)
                {
                    transaction.ActivateMetadata("manifest.json", metadata.Manifest, SimulatorRunning, token);
                    Checkpoint?.Invoke("manifest");
                }
                if (!InstallerEngine.TryValidateGeneratedLayout(layout, out var reason)) throw new InstallerException("LAYOUT-006", "layout.json verification failed after the sound update: " + reason);
            }
            transaction.Commit(SimulatorRunning, token);
            Checkpoint?.Invoke("committed");
            transaction.Cleanup();
            progress?.Report(new("BasepackDownload", "Basepack update verified", plan.Commit, 100, totalBytes, totalBytes));
            return new BasepackSoundResult(plan.Missing.Count(wanted.Contains), replaced.Length, backup);
        }
        catch (Exception original)
        {
            if (transaction.Committed) throw;
            try { transaction.Restore(SimulatorRunning); }
            catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException or InstallerException)
            {
                throw new IOException("Sound update recovery is pending; verified originals retained at " + transaction.Operation,
                    new AggregateException(original, recovery));
            }
            throw;
        }
    }

    private static string? CreateBackup(string backupRoot, BasepackSoundTransaction transaction, BasepackSoundFile[] replaced)
    {
        if (replaced.Length == 0) return null;
        Directory.CreateDirectory(backupRoot);
        var backup = CompanionStoragePaths.ManagedPath(backupRoot, "basepack-sounds-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".zip");
        var partial = backup + ".partial";
        try
        {
            using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
                foreach (var file in replaced) zip.CreateEntryFromFile(transaction.OriginalPath(Destination(file)), file.Name);
            using (var verify = ZipFile.OpenRead(partial))
            {
                if (verify.Entries.Count != replaced.Length) throw new IOException("The sound backup could not be verified.");
                foreach (var file in replaced)
                {
                    var entry = verify.GetEntry(file.Name) ?? throw new IOException("A sound backup entry is missing.");
                    using var input = entry.Open();
                    if (Convert.ToHexString(SHA256.HashData(input)) != transaction.OriginalHash(Destination(file)))
                        throw new IOException("Sound backup content verification failed.");
                }
            }
            File.Move(partial, backup);
        }
        finally
        {
            if (File.Exists(partial))
            {
                CompanionStoragePaths.RejectLinks(partial);
                File.Delete(partial);
            }
        }
        return backup;
    }

    internal static bool IsSha(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || !name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("..", StringComparison.Ordinal) || name.Any(character => character < 32 || "<>:\"/\\|?*".Contains(character)) ||
            name.EndsWith(' ') || name.EndsWith('.')) throw new InvalidDataException("Invalid sound filename: " + name);
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9')
            throw new InvalidDataException("Reserved sound filename: " + name);
    }

    private static void ValidateFiles(IEnumerable<BasepackSoundFile> files)
    {
        var entries = files.ToArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in entries)
        {
            if (file is null || file.SourcePath is null) throw new InvalidDataException("Missing sound file description.");
            if (file.SourcePath.Length == 0) ValidateName(file.Name);
            else
            {
                ValidatePackagePath(file.Name);
                if (file.SourcePath != "basepack/" + file.Name) throw new InvalidDataException("Basepack source identity does not match its relative path.");
                if (file.Name.Equals("layout.json", StringComparison.OrdinalIgnoreCase) || file.Name.StartsWith("hpgmission/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Generated layout and mission content are not Basepack payload files.");
            }
            if (!names.Add(file.Name) || names.Count > MaximumFiles || !IsSha(file.BlobSha, 40) || file.Size < (file.SourcePath.Length == 0 ? 1 : 0) || file.Size > MaximumFileBytes)
                throw new InvalidDataException("Invalid or duplicate sound manifest entry: " + file.Name);
            if (file.SourcePath.Length > 0 && file.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) && file.Size > BasepackSoundTransaction.MaxMetadataBytes)
                throw new InvalidDataException("Basepack metadata exceeds its recovery byte limit.");
            total += file.Size;
            if (total > MaximumTotalBytes) throw new InvalidDataException("Sound update exceeds the total download limit.");
        }
        if (entries.Select(file => file.SourcePath.Length > 0).Distinct().Count() > 1)
            throw new InvalidDataException("Legacy and complete Basepack files cannot share an update plan.");
        foreach (var name in names)
            for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                if (names.Contains(name[..slash])) throw new InvalidDataException("Basepack file/directory collision: " + name);
    }
}
