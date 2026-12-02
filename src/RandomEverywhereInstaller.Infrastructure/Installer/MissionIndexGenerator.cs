using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Paths;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>HPG-compatible directory tree and Base64 mission payloads, without shell execution.</summary>
internal static class MissionIndexGenerator
{
    private const long MaximumMissionBytes = 256L * 1024 * 1024;
    private const long MaximumIndexBytes = 1024L * 1024 * 1024;
    private const int MaximumFiles = 10000;
    private sealed class Node
    {
        public SortedDictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<MissionSource> Files { get; } = [];
    }

    /// <summary>A mission file and the folder trusted as its starting point: links are tolerated up to it (a package that is itself a link), never below.</summary>
    private sealed record MissionSource(string Path, PackageDirectory Package);

    internal static int Generate(string community, CancellationToken cancellationToken, Action<string, int>? fileReady = null,
        Action<string>? warning = null, Action<string, string>? activate = null, string? stagingDirectory = null)
    {
        community = Path.GetFullPath(community);
        var selectedCommunity = CommunityPackagePaths.Community(community);
        var aircraft = Path.Combine(selectedCommunity.PhysicalPath, "hpg-airbus-h145");
        if (!Directory.Exists(aircraft)) throw new InstallerException("INDEX-001", "The H145 base package is required to store its mission index.");
        var aircraftRoot = CommunityPackagePaths.Package(community, "hpg-airbus-h145");
        var relativeIndex = Path.Combine("html_ui", "HPGH145-System", "GeneratedMissionIndex.json");
        var target = aircraftRoot.File(relativeIndex);
        var tree = new Node();
        var files = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contributingPackages = new List<PackageDirectory>();
        foreach (var package in new DirectoryInfo(selectedCommunity.PhysicalPath).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((package.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
            // Many users keep add-ons elsewhere and link them into Community: a linked package is read through its target (read only,
            // links below the target are still refused). A link that leads nowhere is skipped and never blocks the index.
            PackageDirectory binding;
            try { binding = CommunityPackagePaths.Package(community, package.Name); }
            catch (IOException error) { warning?.Invoke($"Skipped package {package.Name}: {error.Message}"); continue; }
            var packageRoot = binding.PhysicalPath;
            if (!seen.Add(packageRoot)) { warning?.Invoke($"Duplicate package link skipped: {package.Name} -> {packageRoot}"); continue; }
            var trusted = packageRoot;
            var missionRoot = Path.Combine(packageRoot, "hpgmission");
            if (!Directory.Exists(missionRoot)) continue;
            // Validate the whole package before adding any of its missions. A rejected
            // nested link must not leave a partial package or abort unrelated packages.
            string[] discovered;
            try
            {
                discovered = Discover(missionRoot, 0, trusted, cancellationToken)
                    .Take(MaximumFiles + 1).ToArray();
            }
            catch (InstallerException error) when (error.Code == "INDEX-LINK")
            {
                warning?.Invoke($"Skipped mission package {package.Name}: {error.Message}");
                continue;
            }
            if (discovered.Length > 0) contributingPackages.Add(binding);
            foreach (var file in discovered)
            {
                if (++files > MaximumFiles) throw new InstallerException("INDEX-LIMIT", "Too many mission files for one index.");
                var relative = Path.GetRelativePath(packageRoot, Path.GetDirectoryName(file)!);
                var node = tree;
                foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
                {
                    if (!node.Children.TryGetValue(segment, out var child)) node.Children[segment] = child = new Node();
                    node = child;
                }
                node.Files.Add(new MissionSource(file, binding));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var directory = stagingDirectory ?? Path.GetDirectoryName(target)!;
        selectedCommunity.Verify(); aircraftRoot.Verify();
        RequirePhysicalIndexPath(target);
        RequirePhysicalIndexPath(directory);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".mission-index-" + Guid.NewGuid().ToString("N") + ".tmp");
        var processed = 0;
        var created = false;
        try
        {
            RequirePhysicalIndexPath(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                    WriteNode(writer, tree, file => { processed++; fileReady?.Invoke(file, processed); }, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // A package can move after its last mission has already been serialized.
            foreach (var package in contributingPackages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                package.Verify();
            }
            cancellationToken.ThrowIfCancellationRequested();
            selectedCommunity.Verify(); aircraftRoot.Verify();
            RequirePhysicalIndexPath(target);
            RequirePhysicalIndexPath(temporary);
            // The transaction captured the logical H145 name. A physical folder inside
            // Community may also be visible under its own, different package name.
            if (activate is null) File.Move(temporary, target, overwrite: true);
            else activate(Path.Combine(aircraftRoot.LogicalPath, relativeIndex), temporary);
            return processed;
        }
        finally
        {
            if (created)
            {
                RequirePhysicalIndexPath(temporary);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static void RequirePhysicalIndexPath(string path)
    {
        if (CompanionStoragePaths.FindLink(path) is { } link)
            throw new InstallerException("INDEX-LINK", $"Mission indexing cannot write through a linked path: {link}");
    }

    private static IEnumerable<string> Discover(string path, int depth, string? trusted, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 64) throw new InstallerException("INDEX-LIMIT", "Mission directory nesting exceeds the safety limit.");
        RequireUnlinked(path, trusted);
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
            RequireUnlinked(entry.FullName, trusted);
            if (entry is DirectoryInfo)
                foreach (var child in Discover(entry.FullName, depth + 1, trusted, token)) yield return child;
            else if (Path.GetExtension(entry.Name).Equals(".json", StringComparison.OrdinalIgnoreCase)) yield return entry.FullName;
        }
    }

    private static void WriteNode(Utf8JsonWriter writer, Node node, Action<string> ready, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        writer.WriteStartObject();
        foreach (var (name, child) in node.Children)
        {
            writer.WritePropertyName(name);
            WriteNode(writer, child, ready, token);
        }
        if (node.Files.Count > 0)
        {
            writer.WriteStartArray("*");
            foreach (var (file, package) in node.Files)
            {
                token.ThrowIfCancellationRequested();
                _ = package.File(Path.GetRelativePath(package.PhysicalPath, file));
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length > MaximumMissionBytes) throw new InstallerException("INDEX-LIMIT", $"Mission exceeds the size limit: {file}");
                try
                {
                    using var reader = new StreamReader(input, new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                    // UTF-8/UTF-16 BOMs are accepted; normalize to ASCII-safe JSON escapes so
                    // existing JavaScript atob + JSON.parse consumers retain non-ASCII text.
                    var text = new System.Text.StringBuilder();
                    var buffer = new char[32768];
                    int read;
                    while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        text.Append(buffer, 0, read);
                    }
                    token.ThrowIfCancellationRequested();
                    using var document = JsonDocument.Parse(text.ToString(), new JsonDocumentOptions { MaxDepth = 128 });
                    token.ThrowIfCancellationRequested();
                    var normalized = JsonSerializer.SerializeToUtf8Bytes(document.RootElement);
                    if (writer.BytesCommitted + writer.BytesPending + ((long)normalized.Length + 2) / 3 * 4 > MaximumIndexBytes)
                        throw new InstallerException("INDEX-LIMIT", "Generated mission index exceeds the size limit.");
                    writer.WriteBase64StringValue(normalized);
                }
                catch (JsonException error) { throw new InstallerException("INDEX-JSON", $"Invalid mission JSON: {file}", error); }
                catch (System.Text.DecoderFallbackException error) { throw new InstallerException("INDEX-JSON", $"Invalid mission text encoding: {file}", error); }
                writer.Flush();
                ready(file);
                token.ThrowIfCancellationRequested();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    /// <param name="trusted">When set, only the part of the path below this folder is checked (it is the resolved target of a linked package).</param>
    private static void RequireUnlinked(string path, string? trusted = null)
    {
        var floor = trusted is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(trusted));
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (floor is not null && Path.TrimEndingDirectorySeparator(current).Equals(floor, StringComparison.OrdinalIgnoreCase)) return;
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 &&
                !Updates.MissionUpdateService.IsStoreLocalCache(new DirectoryInfo(current)))
                throw new InstallerException("INDEX-LINK", $"Mission indexing cannot traverse a linked path: {current}");
        }
    }
}
