using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Paths;

/// <summary>Durable logical-to-physical identity. Persisted before originals/intents; never repinned during recovery.</summary>
internal sealed class CommunityOperationPaths
{
    private sealed record Pin(string Name, string Physical, bool MayCreate);
    private sealed record State(int Schema, string LogicalCommunity, string PhysicalCommunity, List<Pin> Packages);
    private readonly string _file;
    private readonly bool _readOnly;
    private readonly State _state;
    private readonly bool _legacy;

    internal string JournalOwner => _state.LogicalCommunity;
    private CommunityOperationPaths(string community, string directory, bool open, bool legacyPhysical = false)
    {
        _file = Path.Combine(directory, "package-paths.json");
        CompanionStoragePaths.RejectLinks(_file);
        _readOnly = open;
        var logical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(community));
        if (open && !File.Exists(_file))
        {
            // Older journals never authorized linked package writes. Preserve that policy.
            if (legacyPhysical) logical = CommunityPackagePaths.Community(logical).PhysicalPath;
            _legacy = true; _state = new(1, logical, logical, []); return;
        }
        if (open)
        {
            if (new FileInfo(_file).Length > 2 * 1024 * 1024) throw new IOException("Oversized package path journal.");
            try { _state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(_file)) ?? throw new IOException("Missing package path journal."); }
            catch (JsonException error) { throw new IOException("Corrupt package path journal; evidence retained.", error); }
            if (_state.Schema != 1 || !string.Equals(_state.LogicalCommunity, logical, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(_state.PhysicalCommunity) ||
                _state.Packages is null || _state.Packages.Count > 4096 ||
                _state.Packages.Any(p => p is null || string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Physical) || !Path.IsPathFullyQualified(p.Physical)) ||
                _state.Packages.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _state.Packages.Count ||
                _state.Packages.Select(p => p.Physical).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _state.Packages.Count)
                throw new IOException("Invalid package path journal or ownership.");
        }
        else
        {
            var root = CommunityPackagePaths.Community(logical);
            _state = new(1, logical, root.PhysicalPath, []);
            Directory.CreateDirectory(directory);
            Save(first: true);
        }
        VerifyCommunity();
    }

    /// <summary>The Community a recovery journal was written for, or null when the journal is missing or cannot be read (those keep failing loudly in Open).</summary>
    internal static string? OwnerOf(string directory)
    {
        try
        {
            var file = Path.Combine(directory, "package-paths.json");
            if (!File.Exists(file) || new FileInfo(file).Length > 2 * 1024 * 1024) return null;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(file));
            return state is { Schema: 1 } && !string.IsNullOrWhiteSpace(state.LogicalCommunity) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(state.LogicalCommunity)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static CommunityOperationPaths Create(string community, string directory) => new(community, directory, false);
    internal static CommunityOperationPaths Open(string community, string directory, bool legacyPhysical = false) => new(community, directory, true, legacyPhysical);

    internal string Resolve(string key, bool directory)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains('\\') || key.StartsWith('/') ||
            key.Split('/').Any(p => p is "" or "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("Invalid logical package path.");
        if (_legacy) return DurableFileJournal.Scoped(_state.LogicalCommunity, Path.Combine(_state.LogicalCommunity, key.Replace('/', Path.DirectorySeparatorChar)));
        VerifyCommunity();
        var parts = key.Split('/', 2);
        var pin = _state.Packages.Find(p => p.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        var resolved = CommunityPackagePaths.Package(_state.LogicalCommunity, parts[0], allowMissing: pin?.MayCreate ?? !_readOnly);
        if (CompanionStoragePaths.IsWithin(_file, resolved.PhysicalPath)) throw new IOException("Recovery evidence must be outside the physical package.");
        if (pin is null)
        {
            if (_readOnly) throw new IOException("Recovery target has no persisted package identity: " + key);
            var duplicate = _state.Packages.Find(p => p.Physical.Equals(resolved.PhysicalPath, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null) throw new PackagePathException(resolved.LogicalPath, $"Same physical destination as {duplicate.Name}: {resolved.PhysicalPath}. Duplicate package writes rejected.");
            if (_state.Packages.Count == 4096) throw new IOException("Too many package destinations.");
            pin = new(parts[0], resolved.PhysicalPath, resolved.MayCreate);
            _state.Packages.Add(pin); Save(first: false);
            if (resolved.Chain.Count > 0)
            {
                var chain = string.Join(";", resolved.Chain.Select(c => c.Kind + ":" + Clip(c.Path) + "->" + Clip(c.Target)));
                Diagnostics.SessionDiagnostics.Write($"Package resolution: logical={Clip(resolved.LogicalPath)}; physical={Clip(resolved.PhysicalPath)}; chain={chain}", "Installer");
            }
        }
        PackagePathException.RequireSameTarget(resolved.LogicalPath, pin.Physical, resolved.PhysicalPath);
        if (parts.Length == 1)
        {
            if (!directory) throw new IOException("Expected a file below a package root.");
            return pin.Physical;
        }
        return resolved.File(parts[1].Replace('/', Path.DirectorySeparatorChar));
    }

    internal string Key(string fullPath)
    {
        var path = Path.GetFullPath(fullPath);
        var prefix = _state.LogicalCommunity + Path.DirectorySeparatorChar;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return Path.GetRelativePath(_state.LogicalCommunity, path).Replace('\\', '/');
        foreach (var pin in _state.Packages)
            if (path.StartsWith(pin.Physical + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return pin.Name + "/" + Path.GetRelativePath(pin.Physical, path).Replace('\\', '/');
        if (!_readOnly)
        {
            var matches = new List<(string Name, string Physical)>();
            foreach (var candidate in Directory.EnumerateDirectories(_state.LogicalCommunity))
            {
                PackageDirectory package;
                try { package = CommunityPackagePaths.Package(_state.LogicalCommunity, Path.GetFileName(candidate)); }
                catch (IOException) { continue; }
                if (path.StartsWith(package.PhysicalPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    matches.Add((Path.GetFileName(candidate), package.PhysicalPath));
            }
            if (matches.Count == 1)
            {
                _ = Resolve(matches[0].Name, true);
                return matches[0].Name + "/" + Path.GetRelativePath(matches[0].Physical, path).Replace('\\', '/');
            }
            if (matches.Count > 1) throw new PackagePathException(path, "Multiple logical packages share this destination: " + string.Join(", ", matches.Select(m => m.Name)));
        }
        throw new IOException("File has no pinned logical package identity: " + path);
    }

    private void VerifyCommunity()
    {
        var current = CommunityPackagePaths.Community(_state.LogicalCommunity).PhysicalPath;
        PackagePathException.RequireSameTarget(_state.LogicalCommunity, _state.PhysicalCommunity, current);
    }
    private static string Clip(string value) => value.Length <= 180 ? value : value[..180] + "…";
    private void Save(bool first)
    {
        CompanionStoragePaths.RejectLinks(_file);
        var temporary = _file + ".writing"; CompanionStoragePaths.RejectLinks(temporary);
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, _state); stream.Flush(true); }
        File.Move(temporary, _file, overwrite: !first);
    }
}
