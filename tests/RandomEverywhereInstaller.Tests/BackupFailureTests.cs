using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void StableReplacementUsesCopies()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(community, "fixture-package")).FullName;
            var stage = Directory.CreateDirectory(Path.Combine(root, "other-storage", "stage")).FullName;
            var backup = Path.Combine(root, "other-storage", "backup");
            File.WriteAllText(Path.Combine(package, "obsolete.txt"), "original");
            File.WriteAllText(Path.Combine(stage, "new.txt"), "replacement");
            var transaction = new InstallTransaction(community, backup, new InstallerLog(root));
            transaction.ReplacePackage(stage, "fixture-package");
            Equal("replacement", File.ReadAllText(Path.Combine(package, "new.txt")));
            False(File.Exists(Path.Combine(package, "obsolete.txt")), "Old files must be removed.");
            True(File.Exists(Path.Combine(stage, "new.txt")), "Staging must be copied rather than moved across drives.");
            transaction.Rollback();
            Equal("original", File.ReadAllText(Path.Combine(package, "obsolete.txt")));
            var failedTransaction = new InstallTransaction(community, Path.Combine(root, "failure-backup"), new InstallerLog(root));
            var failed = false;
            using (var lockedSource = new FileStream(Path.Combine(stage, "new.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { failedTransaction.ReplacePackage(stage, "fixture-package"); }
                catch (IOException) { failed = true; }
            }
            True(failed, "An unreadable staged file must fail replacement.");
            failedTransaction.Rollback();
            Equal("original", File.ReadAllText(Path.Combine(package, "obsolete.txt")));
            False(File.Exists(Path.Combine(package, "new.txt")), "Failed replacement must roll back partial new files.");
            False(File.Exists(Path.Combine(package, "new.txt")), "Rollback must remove the replacement.");
            Equal("original", File.ReadAllText(Path.Combine(backup, "Packages", "fixture-package", "obsolete.txt")));
            transaction.Rollback();
            Equal("original", File.ReadAllText(Path.Combine(package, "obsolete.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void BackupFailurePreservesOriginal()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var package = Directory.CreateDirectory(Path.Combine(community, "fixture-package")).FullName;
            var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
            var backup = Path.Combine(root, "backup");
            var recovery = Directory.CreateDirectory(Path.Combine(backup, "Files", "fixture-package")).FullName;
            var target = Path.Combine(package, "existing.txt");
            File.WriteAllText(target, "user original");
            File.WriteAllText(Path.Combine(stage, "existing.txt"), "replacement");
            File.WriteAllText(Path.Combine(recovery, "existing.txt"), "prior recovery evidence");
            var transaction = new InstallTransaction(community, backup, new InstallerLog(root));
            var failed = false;
            try { transaction.MergePackage(stage, "fixture-package"); }
            catch (IOException) { failed = true; }
            True(failed, "A failed backup must stop the patch instead of deleting the original.");
            Equal("user original", File.ReadAllText(target));
            Equal("prior recovery evidence", File.ReadAllText(Path.Combine(recovery, "existing.txt")));
            transaction.Rollback();
            Equal("user original", File.ReadAllText(target));
            Equal("prior recovery evidence", File.ReadAllText(Path.Combine(recovery, "existing.txt")));
        }
        finally { Directory.Delete(root, true); }
    }
}
