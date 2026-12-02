using System.IO.Compression;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void WorkCleanupKindsAreSeparate()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(work);
            var files = new[]
            {
                "table_R&E_debug_manual_snapshots.json", "table_R&E_custom_settings_prst_1.json", "table_R&E_saved_custom_settings.json",
                "table_R&E_enabled_accidents_1.json", "table_R&E_aircraft_profile_links.json", "global.json", "table_R&E_saved_game_0.json"
            };
            foreach (var name in files) File.WriteAllText(Path.Combine(work, name), name);
            Equal(1, CompanionWorkFolderService.CleanupFiles(work, WorkCleanup.Debug).Count);
            var presets = CompanionWorkFolderService.CleanupFiles(work, WorkCleanup.Presets);
            True(presets.Count == 3 && !presets.Contains("table_R&E_aircraft_profile_links.json"), "Presets cleanup names only the saved option sets and accident selections");
            True(CompanionWorkFolderService.CleanupFiles(work, WorkCleanup.Profiles).SequenceEqual(["table_R&E_aircraft_profile_links.json"]), "Profiles cleanup names only the aircraft profile links");
            True(CompanionWorkFolderService.CleanupFiles(work, WorkCleanup.Global).SequenceEqual(["global.json"]), "Global cleanup names only global.json");
            Equal(files.Length, CompanionWorkFolderService.CleanupFiles(work, WorkCleanup.All).Count);
            var result = CompanionWorkFolderService.Cleanup(work, Path.Combine(root, "backups"), WorkCleanup.Presets | WorkCleanup.Global);
            Equal(4, result.DeletedFiles);
            True(File.Exists(Path.Combine(work, "table_R&E_saved_game_0.json")) && File.Exists(Path.Combine(work, "table_R&E_debug_manual_snapshots.json")), "A selective cleanup leaves the other files");
            using var backup = ZipFile.OpenRead(result.BackupPath!);
            True(backup.GetEntry("global.json") is not null && backup.Entries.Count == 4, "The cleanup backup holds exactly what was removed");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void BackupsAreConsolidatedInOneFolder()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var data = Path.Combine(root, "data");
            var audio = Path.Combine(root, "audio");
            Directory.CreateDirectory(Path.Combine(data, "PackageBackups", "session1"));
            File.WriteAllText(Path.Combine(data, "PackageBackups", "session1", "a.bin"), "pkg");
            Directory.CreateDirectory(Path.Combine(audio, "backups", "settings"));
            File.WriteAllText(Path.Combine(audio, "backups", "settings", "settings-1.json"), "set");
            CompanionWorkFolderService.ConsolidateBackups(data, audio);
            Equal("pkg", File.ReadAllText(Path.Combine(data, "Backups", "Packages", "session1", "a.bin")));
            Equal("set", File.ReadAllText(Path.Combine(data, "Backups", "Settings", "settings-1.json")));
            True(!Directory.Exists(Path.Combine(data, "PackageBackups")), "The old package backup folder is gone after the move");
            CompanionWorkFolderService.ConsolidateBackups(data, audio);   // a second run changes nothing
            Equal("pkg", File.ReadAllText(Path.Combine(data, "Backups", "Packages", "session1", "a.bin")));
        }
        finally { Directory.Delete(root, true); }
    }
}
