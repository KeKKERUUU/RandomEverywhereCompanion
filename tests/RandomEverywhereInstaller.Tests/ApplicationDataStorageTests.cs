using System.Reflection;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void InstallerSessionsUseApplicationData()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Simulator", "Community")).FullName;
            var data = Path.Combine(root, "DataDisk", "Companion");
            using var engine = new InstallerEngine("QA-Storage") { DataStorageRoot = data };
            var create = typeof(InstallerEngine).GetMethod("CreateSession", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var session = create.Invoke(engine, ["fixture", community])!;
            var path = (string)session.GetType().GetProperty("Root")!.GetValue(session)!;
            True(path.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Installer session is not under selected data.");
            True(engine.LogDirectory.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Logs ignore selected data.");
            False(Directory.Exists(Path.Combine(root, "Simulator", ".QA-Storage")), "Installer wrote beside Community.");
            Equal(0, Directory.GetFileSystemEntries(community).Length);
            typeof(InstallerEngine).GetMethod("CleanupSession", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(engine, [session]);
            False(Directory.Exists(path), "Successful cleanup retained a session.");
            engine.DataStorageRoot = Path.Combine(community, "forbidden");
            var rejected = false;
            try { create.Invoke(engine, ["fixture", community]); }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException) { rejected = true; }
            True(rejected && Directory.GetFileSystemEntries(community).Length == 0, "Unsafe data root created simulator files.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void MissionCacheRejectsLinkedStorage()
    {
        var root = CreateTemporaryDirectory();
        var link = Path.Combine(root, "linked");
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            CreateTestJunction(link, outside);
            var rejected = false;
            try { using var cache = MissionDownloadCache.Create(community, 100, link); }
            catch (IOException) { rejected = true; }
            True(rejected, "Cache accepted a linked data root.");
            Equal(0, Directory.GetFileSystemEntries(outside).Length);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }
}
