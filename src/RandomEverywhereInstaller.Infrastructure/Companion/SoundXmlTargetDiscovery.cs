using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

internal sealed record SoundXmlTarget(string Community, string PackageName, string PhysicalPackage, string SoundFile, string LayoutFile)
{
    internal bool StillAuthorizes(string file)
    {
        if (!file.Equals(SoundFile, StringComparison.OrdinalIgnoreCase) && !file.Equals(LayoutFile, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var package = Paths.CommunityPackagePaths.Package(Community, PackageName).PhysicalPath;
            Core.Installer.PackagePathException.RequireSameTarget(Path.Combine(Community, PackageName), PhysicalPackage, package);
            CompanionStoragePaths.RejectLinks(file);
            return CompanionStoragePaths.IsWithin(file, package) && File.Exists(file);
        }
        catch (Core.Installer.PackagePathException error) when (error.PreviousTarget is not null) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal sealed record SoundXmlTargets(IReadOnlyList<SoundXmlTarget> Files, IReadOnlyList<string> Warnings);

internal static class SoundXmlTargetDiscovery
{
    internal static string ResolveCommunity(string path)
        => Paths.CommunityPackagePaths.Community(path).PhysicalPath;

    internal static string ResolvePackage(string path)
        => Paths.CommunityPackagePaths.Resolve(path, true).PhysicalPath;

    internal static SoundXmlTargets Discover(string community, CancellationToken token)
    {
        var targets = new List<SoundXmlTarget>();
        var warnings = new List<string>();
        var resolvedCommunity = ResolveCommunity(community);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in Directory.EnumerateDirectories(resolvedCommunity).Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var physical = Paths.CommunityPackagePaths.Package(community, Path.GetFileName(package)).PhysicalPath;
                var airplanes = Path.Combine(physical, "SimObjects", "Airplanes");
                CompanionStoragePaths.RejectLinks(airplanes);
                if (!Directory.Exists(airplanes)) continue;
                foreach (var aircraft in Directory.EnumerateDirectories(airplanes, "hpg-airbus-h145-ems"))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var sound = Path.Combine(aircraft, "Sound", "sound.xml");
                        CompanionStoragePaths.RejectLinks(sound);
                        if (!File.Exists(sound)) continue;
                        var layout = Path.Combine(physical, "layout.json");
                        CompanionStoragePaths.RejectLinks(layout);
                        if (!File.Exists(layout)) throw new IOException("Package layout.json is missing.");
                        if (((File.GetAttributes(sound) | File.GetAttributes(layout)) & FileAttributes.ReadOnly) != 0)
                            throw new IOException("Read-only sound/layout target excluded.");
                        if (seen.Add(sound)) targets.Add(new(community, Path.GetFileName(package), physical, sound, layout));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { warnings.Add(aircraft + ": " + error.Message); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { warnings.Add(package + ": " + error.Message); }
        }
        return new(targets, warnings);
    }
}
