using System.Text.Json.Nodes;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    /// <summary>Offline mission settings: global.json integrity, a save that changes only the edited options, and a backup of the previous file.</summary>
    private static void MissionSettingsStoreContract()
    {
        var work = Path.Combine(Path.GetTempPath(), "mset-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(work, "backup");
        Directory.CreateDirectory(work);
        try
        {
            Equal(GlobalFileState.Missing, MissionSettingsStore.Check(work).State);
            File.WriteAllText(MissionSettingsStore.GlobalPath(work), "");
            Equal(GlobalFileState.Unreadable, MissionSettingsStore.Check(work).State);
            File.WriteAllText(MissionSettingsStore.GlobalPath(work), "{ \"CREW\": 3, ");
            Equal(GlobalFileState.Unreadable, MissionSettingsStore.Check(work).State);
            File.WriteAllText(MissionSettingsStore.GlobalPath(work), "[1,2]");
            Equal(GlobalFileState.Unreadable, MissionSettingsStore.Check(work).State);
            var before = File.ReadAllText(MissionSettingsStore.GlobalPath(work));
            try { MissionSettingsStore.Save(work, new Dictionary<string, JsonNode?> { ["CREW"] = 4 }, backup); throw new InvalidOperationException("A damaged global.json was overwritten."); }
            catch (InvalidDataException) { }
            Equal(before, File.ReadAllText(MissionSettingsStore.GlobalPath(work)));

            File.WriteAllText(MissionSettingsStore.GlobalPath(work), "{ \"CREW\": 3, \"CALLSIGN\": \"X\", \"SAR_RING\": 1 }");
            MissionSettingsStore.Save(work, new Dictionary<string, JsonNode?> { ["CREW"] = 4, ["CALLSIGN"] = null }, backup);
            var saved = MissionSettingsStore.Check(work).Values!;
            Equal(4, (int)saved["CREW"]!); Equal(1, (int)saved["SAR_RING"]!); True(saved["CALLSIGN"] is null && saved.ContainsKey("CALLSIGN"), "A cleared option is written as null.");
            Equal(1, Directory.GetFiles(backup, "global-*.json").Length);

            var configuration = Path.Combine(work, "kept", "config.json");
            MissionSettingsStore.WriteConfiguration(configuration, new Dictionary<string, JsonNode?> { ["CREW"] = 5 });
            Equal(5, (int)MissionSettingsStore.ReadConfiguration(configuration)["CREW"]!);
            File.Delete(MissionSettingsStore.GlobalPath(work));
            MissionSettingsStore.Save(work, new Dictionary<string, JsonNode?> { ["CREW"] = 5 }, backup);
            Equal(5, (int)MissionSettingsStore.Check(work).Values!["CREW"]!);
        }
        finally { try { Directory.Delete(work, true); } catch (IOException) { } }
    }
}
