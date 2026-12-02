using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void CrossVolumeStorage(string approvedParent)
    {
        var local = CreateTemporaryDirectory();
        var parent = Path.GetFullPath(approvedParent);
        if (!Path.IsPathFullyQualified(approvedParent) || Path.GetFileName(parent.TrimEnd(Path.DirectorySeparatorChar)) != "RandomEverywhere-QA-Isolated")
            throw new InvalidOperationException("Use an explicitly approved RandomEverywhere-QA-Isolated directory.");
        var remote = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        RandomEverywhereInstaller.Storage.CompanionStoragePaths.RejectLinks(parent);
        try
        {
            True(!Path.GetPathRoot(local)!.Equals(Path.GetPathRoot(remote), StringComparison.OrdinalIgnoreCase), "Cross-volume test requires distinct drive roots.");
            Directory.CreateDirectory(remote);
            foreach (var pair in new[] { (Community: local, Data: remote), (Community: remote, Data: local) })
            {
                var community = Directory.CreateDirectory(Path.Combine(pair.Community, "Community")).FullName;
                var installed = Directory.CreateDirectory(Path.Combine(community, "fixture-pack")).FullName;
                var original = Path.Combine(installed, "keep.txt");
                File.WriteAllText(original, "original bytes");
                var staging = Directory.CreateDirectory(Path.Combine(pair.Data, "staging")).FullName;
                File.WriteAllText(Path.Combine(staging, "keep.txt"), "replacement bytes");
                var transaction = new InstallTransaction(community, Path.Combine(pair.Data, "backups"), new InstallerLog(pair.Data));
                transaction.ReplacePackage(staging, "fixture-pack");
                Equal("replacement bytes", File.ReadAllText(original));
                True(File.Exists(Path.Combine(staging, "keep.txt")), "Cross-volume replacement consumed staging.");
                transaction.Rollback();
                Equal("original bytes", File.ReadAllText(original));
                transaction.Rollback();
                Equal("original bytes", File.ReadAllText(original));
                using (var cache = MissionDownloadCache.Create(community, 1024, Path.Combine(pair.Data, "data")))
                {
                    True(Path.GetPathRoot(cache.FilePath) == Path.GetPathRoot(pair.Data), "Cache used the Community drive instead of selected data.");
                    File.WriteAllText(cache.FilePath, "fixture");
                }
            }
            var bootstrap = Path.Combine(local, "bootstrap", "settings.json");
            var store = new CompanionSettingsStore(bootstrap, true);
            var settings = new CompanionSettings { Culture = "it-IT" };
            store.Save(settings);
            settings.DataStoragePath = Path.Combine(remote, "settings-data");
            store.Save(settings);
            Equal("it-IT", new CompanionSettingsStore(bootstrap, true).Load().Culture);
            True(File.Exists(bootstrap), "Cross-volume settings transfer removed the original.");
        }
        finally
        {
            Directory.Delete(local, true);
            if (Directory.Exists(remote)) Directory.Delete(remote, true);
        }
    }
}
