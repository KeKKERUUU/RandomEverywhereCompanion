using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Paths;

internal sealed record DirectoryLinkStep(string Path, string Target, string Kind);

internal sealed record PackageDirectory(string LogicalPath, string PhysicalPath, bool IsPackage, IReadOnlyList<DirectoryLinkStep> Chain, bool MayCreate = false)
{
    internal void Verify()
    {
        var current = CommunityPackagePaths.Resolve(LogicalPath, IsPackage, allowMissing: MayCreate);
        PackagePathException.RequireSameTarget(LogicalPath, PhysicalPath, current.PhysicalPath);
    }

    internal string File(string relative)
    {
        Verify();
        if (Path.IsPathRooted(relative) || relative.Replace('\\', '/').Split('/').Any(p => p is ".." or "." or ""))
            throw new PackagePathException(LogicalPath, "Invalid package-relative path.");
        var file = Path.GetFullPath(Path.Combine(PhysicalPath, relative));
        if (!CompanionStoragePaths.IsWithin(file, PhysicalPath)) throw new PackagePathException(LogicalPath, "Package path escaped its root.");
        var link = CompanionStoragePaths.FindLink(file);
        if (link is not null) throw new PackagePathException(LogicalPath, "Nested package link is not supported: " + link);
        return file;
    }
}

/// <summary>One bounded directory-root policy. Package contents are never followed through links.</summary>
internal static class CommunityPackagePaths
{
    internal const int MaximumHops = 8;
    internal static PackageDirectory Community(string path) => Resolve(path, false);
    internal static PackageDirectory Package(string community, string name, bool allowMissing = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new PackagePathException(community, "Invalid package name.");
        var root = Community(community);
        var selected = Path.Combine(root.PhysicalPath, name);
        var package = Resolve(selected, true, allowMissing);
        if (root.Chain.Count + package.Chain.Count > MaximumHops)
            throw new PackagePathException(Path.Combine(root.LogicalPath, name), "Combined Community/package link hop limit exceeded.");
        // Preserve the user's logical Community path, not only the intermediate resolved root.
        return new(Path.Combine(root.LogicalPath, name), package.PhysicalPath, true, root.Chain.Concat(package.Chain).ToArray(), package.MayCreate);
    }

    internal static PackageDirectory Resolve(string path, bool package, bool allowMissing = false)
    {
        var logical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var current = logical;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chain = new List<DirectoryLinkStep>();
        var expandedRoot = false;
        var linkedEndpoint = false;
        try
        {
            while (true)
            {
                RequireLocalUnprotected(current);
                if (!visited.Add(current)) throw new IOException("Directory-link cycle detected.");
                var link = FirstLink(current);
                if (link is null) break;
                // An explicitly selected Community/package root and the known Store redirect
                // are boundaries; arbitrary ancestors of an initial selection are not.
                if (!expandedRoot && !link.Equals(current, StringComparison.OrdinalIgnoreCase) &&
                    !MissionUpdateService.IsStoreLocalCache(new DirectoryInfo(link)))
                {
                    // A package under a directly linked selected Community is also a root boundary.
                    if (!package || !link.Equals(Path.GetDirectoryName(current), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Unsupported ancestor link: " + link);
                }
                if (chain.Count == MaximumHops) throw new IOException("Directory-link hop limit exceeded.");
                linkedEndpoint |= link.Equals(current, StringComparison.OrdinalIgnoreCase);
                var kind = LinkKind(link);
                var destination = new DirectoryInfo(link).ResolveLinkTarget(false) as DirectoryInfo
                    ?? throw new IOException("Broken or unsupported directory link: " + link);
                var next = Path.GetFullPath(Path.Combine(destination.FullName, Path.GetRelativePath(link, current)));
                chain.Add(new(link, destination.FullName, kind));
                current = Path.TrimEndingDirectorySeparator(next);
                expandedRoot = true;
            }
            if (!Directory.Exists(current) && !(allowMissing && !linkedEndpoint))
                throw new IOException("Directory target is unavailable: " + current);
            if (package && Directory.Exists(current) && Directory.EnumerateFiles(current, "*.fsarchive").Any())
                throw new IOException("Marketplace/encrypted package excluded: " + current);
            return new(logical, current, package, chain, allowMissing && !Directory.Exists(current));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new PackagePathException(logical, error.Message, error); }
    }

    private static string? FirstLink(string full)
    {
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return current;
                if ((attributes & FileAttributes.Directory) == 0) throw new IOException("Expected a directory: " + current);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        return null;
    }

    private static void RequireLocalUnprotected(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("Network/device paths are not supported.");
        var root = Path.GetPathRoot(path)!;
        if (Path.TrimEndingDirectorySeparator(path).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("A drive root is not a package or Community folder.");
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new IOException("The local drive is unavailable or unsupported.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && (path.Equals(windows, StringComparison.OrdinalIgnoreCase) || CompanionStoragePaths.IsWithin(path, windows)) ||
            path.Split(Path.DirectorySeparatorChar).Any(p => p.Equals("Official", StringComparison.OrdinalIgnoreCase) || p.Equals("OneStore", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Protected destination: " + path);
    }

    private static string LinkKind(string path)
    {
        using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info, 8))
            throw new IOException("Cannot inspect directory-link type: " + path);
        return info.Tag switch
        {
            0xA0000003 => "junction",
            0xA000000C => "directory-symbolic-link",
            _ => throw new IOException("Unsupported reparse type: " + path)
        };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal uint Attributes; internal uint Tag; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out AttributeTag info, uint size);
}
