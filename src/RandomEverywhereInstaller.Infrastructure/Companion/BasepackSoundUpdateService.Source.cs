using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed partial class BasepackSoundUpdateService
{
    internal static string Destination(BasepackSoundFile file) => file.SourcePath.Length == 0 ? BasepackSoundTransaction.LegacySoundRelative + file.Name : file.Name;
    private string SourceUrl(string commit, BasepackSoundFile file) => _rawBase + commit + "/" +
        string.Join('/', (file.SourcePath.Length == 0 ? "sound/" + file.Name : file.SourcePath).Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// The complete Basepack listed by the mission index (updates.basepack): identity is the git tree hash of basepack/, files are downloaded from main and each is
    /// verified against its blob hash, so no GitHub API call is made. Null when the index has none or breaks the Basepack rules; the repository tree follows.
    /// </summary>
    private async Task<(string Commit, IReadOnlyList<BasepackSoundFile> Files, string Ref)?> ReadIndexSourceAsync(CancellationToken token)
    {
        if (_index is null) return null;
        Updates.UpdateIndex? index;
        try { index = await _index(token).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException) { if (token.IsCancellationRequested) throw; return null; }
        if (index?.Basepack is not { } listed) return null;
        try
        {
            var files = listed.Files.Select(file => new BasepackSoundFile(file.Path, file.Size, file.BlobSha) { SourcePath = "basepack/" + file.Path }).ToArray();
            ValidateFiles(files);
            return (listed.Tree, files, "main");
        }
        catch (InvalidDataException) { return null; }
    }

    private async Task<(string Commit, IReadOnlyList<BasepackSoundFile> Files, string Ref)> ReadSourceAsync(CancellationToken token)
    {
        if (await ReadIndexSourceAsync(token).ConfigureAwait(false) is { } indexed) return indexed;
        using var document = JsonDocument.Parse(await _client.GetStringAsync(_commitUrl, token).ConfigureAwait(false));
        var commit = document.RootElement.GetProperty("sha").GetString();
        if (!IsSha(commit, 40)) throw new InvalidDataException("Invalid mission commit identity.");
        var (_, files) = ParseTree(await _client.GetStringAsync(_treeUrl.Replace("{commit}", commit, StringComparison.Ordinal), token).ConfigureAwait(false));
        return (commit!, files, commit!);
    }

    internal static void ValidatePackagePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 1024 || relative.StartsWith('/') || relative.Contains('\\'))
            throw new InvalidDataException("Invalid Basepack relative path: " + relative);
        var segments = relative.Split('/');
        if (segments.Length > 32) throw new InvalidDataException("Basepack path nesting exceeds the supported bound.");
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
                segment.Any(c => c < 32 || "<>:\"\\|?*".Contains(c))) throw new InvalidDataException("Invalid Basepack path segment: " + relative);
            var stem = segment.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9')
                throw new InvalidDataException("Reserved Basepack path segment: " + relative);
        }
    }

    // Resolve each existing component without changing its on-disk spelling. Raw URLs
    // deliberately do not use this result: GitHub's path casing remains authoritative.
    internal static string ResolveRelative(string package, string relative)
    {
        ValidatePackagePath(relative);
        var current = package; var result = new List<string>();
        foreach (var component in relative.Split('/'))
        {
            CompanionStoragePaths.RejectLinks(current);
            var matches = Directory.Exists(current) ? Directory.EnumerateFileSystemEntries(current)
                .Where(path => Path.GetFileName(path).Equals(component, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() : [];
            if (matches.Length > 1) throw new IOException("Ambiguous Basepack path casing: " + relative);
            var actual = matches.Length == 1 ? Path.GetFileName(matches[0]) : component;
            result.Add(actual); current = Path.Combine(current, actual);
        }
        CompanionStoragePaths.RejectLinks(current);
        return string.Join('/', result);
    }

    /// <summary>Build an owned, verified installer input from the complete repository
    /// Basepack and the separately verified mission JSON. It never writes Community.</summary>
    public async Task<bool> DownloadPackageAsync(string missionJson, string archivePath, IProgress<InstallerProgress>? progress, CancellationToken token, string? dataRoot = null)
    {
        var (commit, files, sourceRef) = await ReadSourceAsync(token).ConfigureAwait(false);
        if (files.Count == 0 || files.Any(file => file.SourcePath.Length == 0)) return false;
        if (!files.Any(file => file.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The complete Basepack has no manifest.json.");
        var outputPath = Path.GetFullPath(archivePath);
        CompanionStoragePaths.ValidateRoot(Path.GetDirectoryName(outputPath)!);
        if (File.Exists(outputPath) || Directory.Exists(outputPath)) throw new IOException("The archive destination is already occupied; existing data was preserved.");
        CompanionStoragePaths.RejectLinks(missionJson);
        using var mission = new FileStream(missionJson, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (mission.Length <= 0 || mission.Length > 256L * 1024 * 1024) throw new InvalidDataException("Invalid mission JSON size.");
        var total = files.Sum(file => file.Size) + mission.Length;
        using var cache = new BasepackDownloadCache(dataRoot ?? Path.GetDirectoryName(outputPath)!, _rawBase, commit);
        var budgets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var archiveVolume = Path.GetPathRoot(outputPath)!;
        var cacheVolume = Path.GetPathRoot(cache.Root)!;
        budgets[archiveVolume] = total + 32L * 1024 * 1024;
        budgets[cacheVolume] = checked(budgets.GetValueOrDefault(cacheVolume) + cache.RemainingBytes(files));
        foreach (var budget in budgets)
            if (new DriveInfo(budget.Key).AvailableFreeSpace < budget.Value)
                throw new IOException("Insufficient space for the Basepack cache and installer archive.");
        var partial = outputPath + ".partial"; var owned = false;
        var date = DateTime.UtcNow; date = new DateTime(date.Ticks - date.Ticks % (2 * TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        var content = new List<object>(); long completed = 0;
        const string missionRelative = "hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json";
        try
        {
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                owned = true;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        using var input = await cache.OpenVerifiedAsync(_client, SourceUrl(sourceRef, file), file,
                            count => progress?.Report(new("BasepackDownload", "Downloading Basepack", file.Name, 95d * (completed + count) / total, completed + count, total)), token).ConfigureAwait(false);
                        var entry = zip.CreateEntry(MissionSoundCheck.PackFolder + "/" + file.Name, CompressionLevel.NoCompression); entry.LastWriteTime = date;
                        using var target = entry.Open();
                        await input.CopyToAsync(target, token).ConfigureAwait(false);
                        completed += file.Size;
                        if (!file.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) content.Add(new { path = file.Name, size = file.Size, date = date.ToFileTimeUtc() });
                    }
                    var jsonEntry = zip.CreateEntry(MissionSoundCheck.PackFolder + "/" + missionRelative, CompressionLevel.NoCompression); jsonEntry.LastWriteTime = date;
                    using (var target = jsonEntry.Open()) await mission.CopyToAsync(target, token).ConfigureAwait(false);
                    content.Add(new { path = missionRelative, size = mission.Length, date = date.ToFileTimeUtc() });
                    var layout = zip.CreateEntry(MissionSoundCheck.PackFolder + "/layout.json", CompressionLevel.NoCompression); layout.LastWriteTime = date;
                    using var layoutStream = layout.Open();
                    await JsonSerializer.SerializeAsync(layoutStream, new { content }, cancellationToken: token).ConfigureAwait(false);
                }
                output.Flush(true);
            }
            // Verify the archive's actual stored bytes, not only the HTTP stream.
            using (var zip = ZipFile.OpenRead(partial))
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = zip.GetEntry(MissionSoundCheck.PackFolder + "/" + file.Name) ?? throw new IOException("Missing Basepack archive entry.");
                    using var input = entry.Open();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    hash.AppendData(Encoding.ASCII.GetBytes("blob " + file.Size.ToString(CultureInfo.InvariantCulture) + "\0"));
                    var buffer = new byte[81920]; int read; long count = 0;
                    while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) { count += read; hash.AppendData(buffer, 0, read); }
                    if (count != file.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.BlobSha, StringComparison.OrdinalIgnoreCase)) throw new IOException("Basepack archive verification failed: " + file.Name);
                }
            }
            token.ThrowIfCancellationRequested(); File.Move(partial, outputPath);
            progress?.Report(new("BasepackDownload", "Basepack download verified", commit, 100, total, total));
            return true;
        }
        finally { if (owned && File.Exists(partial)) File.Delete(partial); }
    }
}
