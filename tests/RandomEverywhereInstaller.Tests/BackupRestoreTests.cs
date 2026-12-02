using System.IO.Compression;
using RandomEverywhereInstaller.Infrastructure.Companion;
using System.Text.Json;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static string CreateRestoreArchive(string root, params string[] names)
    {
        var path = Path.Combine(root, "work-" + Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in names)
            using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write("restored-" + name);
        return path;
    }

    private static void BackupRestoreRollsBackEveryActivation()
    {
        foreach (var failureAt in new[] { 1, 2 })
        {
            var root = CreateTemporaryDirectory();
            try
            {
                var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
                var recovery = Path.Combine(root, "recovery");
                var first = Path.Combine(work, "a.txt");
                File.WriteAllText(first, "original-a");
                var stamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(first, stamp);
                File.WriteAllText(Path.Combine(work, "c.txt"), "original-c");
                var zip = CreateRestoreArchive(root, "a.txt", "new.txt", "c.txt");
                var archiveBytes = File.ReadAllBytes(zip);
                var failed = false;
                try { BackupRestoreService.RestoreCore(zip, work, BackupKind.Work, recovery, () => false, index => { if (index == failureAt) throw new IOException("injected activation failure"); }); }
                catch (IOException) { failed = true; }
                True(failed, "The injected restore failure was hidden.");
                Equal("original-a", File.ReadAllText(first));
                Equal(stamp, File.GetLastWriteTimeUtc(first));
                Equal("original-c", File.ReadAllText(Path.Combine(work, "c.txt")));
                False(File.Exists(Path.Combine(work, "new.txt")), "The new file was not rolled back.");
                True(archiveBytes.SequenceEqual(File.ReadAllBytes(zip)), "Input archive changed.");
                True(!Directory.EnumerateFiles(work, "*.rae-restore").Any(), "Staging was left in the target.");
                using var journal = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(recovery, "restore.json", SearchOption.AllDirectories).Single()));
                Equal("rolled-back", journal.RootElement.GetProperty("State").GetString());
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void BackupRestoreRetainsFailedRecovery()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            var recovery = Path.Combine(root, "recovery");
            var first = Path.Combine(work, "a.txt");
            var second = Path.Combine(work, "b.txt");
            File.WriteAllText(first, "original-a"); File.WriteAllText(second, "original-b");
            var zip = CreateRestoreArchive(root, "a.txt", "b.txt");
            using (var locked = new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failed = false;
                try { BackupRestoreService.Restore(zip, work, BackupKind.Work, recovery); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
                True(failed, "A locked activation did not fail.");
                Equal("original-a", File.ReadAllText(first));
            }
            FileStream? rollbackLock = null;
            string? message = null;
            try
            {
                BackupRestoreService.RestoreCore(zip, work, BackupKind.Work, recovery, () => false, index =>
                {
                    if (index != 1) return;
                    rollbackLock = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read);
                    throw new IOException("injected later failure");
                });
            }
            catch (IOException error) { message = error.Message; }
            finally { rollbackLock?.Dispose(); }
            True(message?.Contains("recovery is incomplete", StringComparison.Ordinal) == true && message.Contains(recovery, StringComparison.Ordinal), "Incomplete rollback did not expose retained recovery.");
            var journals = Directory.GetFiles(recovery, "restore.json", SearchOption.AllDirectories);
            var pending = journals.Single(path => File.ReadAllText(path).Contains("recovery-required", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(File.ReadAllText(pending));
            var original = document.RootElement.GetProperty("Files")[0].GetProperty("Backup").GetString()!;
            Equal("original-a", File.ReadAllText(original));
            Equal("original-b", File.ReadAllText(second));
            True(document.RootElement.GetProperty("Files")[0].GetProperty("Applied").GetBoolean(), "Journal hid the unrecovered replacement.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void BackupRestoreRejectsDuplicatesAndSimulatorRestart()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            var recovery = Path.Combine(root, "recovery");
            File.WriteAllText(Path.Combine(work, "a.txt"), "original-a");
            var duplicate = CreateRestoreArchive(root, "a.txt", "A.txt");
            var refused = false;
            try { BackupRestoreService.Restore(duplicate, work, BackupKind.Work, recovery); }
            catch (InvalidDataException) { refused = true; }
            True(refused, "Case-insensitive duplicate destinations were accepted.");
            False(Directory.Exists(recovery), "Invalid archive created recovery output.");
            var running = false;
            var zip = CreateRestoreArchive(root, "a.txt", "b.txt");
            refused = false;
            try { BackupRestoreService.RestoreCore(zip, work, BackupKind.Work, recovery, () => running, index => running = index == 1); }
            catch (RandomEverywhereInstaller.Core.Installer.InstallerException) { refused = true; }
            True(refused, "An external simulator start was ignored.");
            Equal("original-a", File.ReadAllText(Path.Combine(work, "a.txt")));
            False(File.Exists(Path.Combine(work, "b.txt")), "Later file was written with simulator running.");
            refused = false;
            try
            {
                BackupRestoreService.RestoreCore(zip, work, BackupKind.Work, recovery, () => false, index =>
                { if (index == 1) File.WriteAllText(Path.Combine(work, "b.txt"), "external change"); });
            }
            catch (IOException) { refused = true; }
            True(refused, "A target created externally after preflight was overwritten.");
            Equal("original-a", File.ReadAllText(Path.Combine(work, "a.txt")));
            Equal("external change", File.ReadAllText(Path.Combine(work, "b.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void BackupRestoreRoundTrip()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
            var zip = Path.Combine(root, "work-20261028-000000-000.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("table_R&E_debug_manual_snapshots.json").Open())) writer.Write("{\"saved\":true}");
            }
            Equal(BackupKind.Work, BackupRestoreService.Classify(zip));
            Equal(BackupKind.Unknown, BackupRestoreService.Classify(Path.Combine(root, "other.zip")));
            File.WriteAllText(Path.Combine(work, "table_R&E_debug_manual_snapshots.json"), "{\"saved\":false}");
            Equal(1, BackupRestoreService.Restore(zip, work, BackupKind.Work));
            Equal("{\"saved\":true}", File.ReadAllText(Path.Combine(work, "table_R&E_debug_manual_snapshots.json")));
            True(!Directory.EnumerateFiles(work, "*.rae-restore").Any(), "A staging file remained after the restore.");
            var existingTemporary = Path.Combine(work, "table_R&E_debug_manual_snapshots.json.rae-restore");
            File.WriteAllText(existingTemporary, "unrelated recovery data");
            Equal(1, BackupRestoreService.Restore(zip, work, BackupKind.Work));
            Equal("unrelated recovery data", File.ReadAllText(existingTemporary));
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            File.WriteAllText(Path.Combine(outside, "file.txt"), "preserve");
            var link = Path.Combine(work, "linked-package");
            CreateTestJunction(link, outside);
            try
            {
                var maps = Path.Combine(root, "maps-linked.zip");
                using (var archive = ZipFile.Open(maps, ZipArchiveMode.Create))
                    using (var writer = new StreamWriter(archive.CreateEntry("linked-package/file.txt").Open())) writer.Write("replace");
                var linkRefused = false;
                try { BackupRestoreService.Restore(maps, work, BackupKind.Maps); } catch (IOException) { linkRefused = true; }
                True(linkRefused, "Map restoration followed an unapproved package junction.");
                Equal("preserve", File.ReadAllText(Path.Combine(outside, "file.txt")));
            }
            finally { Directory.Delete(link); }
            // An entry that escapes the target folder is refused and nothing is written.
            var evil = Path.Combine(root, "work-evil.zip");
            using (var archive = ZipFile.Open(evil, ZipArchiveMode.Create))
                using (var writer = new StreamWriter(archive.CreateEntry("../escaped.txt").Open())) writer.Write("x");
            var refused = false;
            try { BackupRestoreService.Restore(evil, work, BackupKind.Work); } catch (InvalidDataException) { refused = true; }
            True(refused && !File.Exists(Path.Combine(root, "escaped.txt")), "A backup path outside the target folder was accepted.");
        }
        finally { Directory.Delete(root, true); }
    }
}
