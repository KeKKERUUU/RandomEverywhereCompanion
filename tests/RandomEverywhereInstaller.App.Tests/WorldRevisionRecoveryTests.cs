using System.IO;
using System.Reflection;
using System.Text.Json;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void WorldRevisionReloadsAfterIoRecovery()
    {
        using var f = new Fixture(savedCommunity: true, savedWorkFolder: true);
        var directory = Path.Combine(f.Vm.StoragePath, "WorldData");
        Directory.CreateDirectory(directory);
        var counter = Path.Combine(directory, "counter.json");
        var configuration = f.Vm.GetType().GetMethod("Configuration", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int Revision(string mode)
        {
            using var value = JsonDocument.Parse(JsonSerializer.Serialize(configuration.Invoke(f.Vm, [mode])));
            Check(value.RootElement.GetProperty("Mode").GetString() == mode, "Revision recovery changed the selected audio mode");
            return value.RootElement.GetProperty("WorldDataRevision").GetInt32();
        }
        foreach (var mode in new[] { "recorded", "synthetic" })
        {
            File.Delete(counter);
            Check(Revision(mode) == 0, "Missing revision did not use the backward-compatible zero");
            foreach (var value in new[] { 1, 73, int.MaxValue })
            {
                File.WriteAllText(counter, JsonSerializer.Serialize(value));
                Check(Revision(mode) == value, "Next configuration reused a stale or narrowed revision");
            }
            using (var held = new FileStream(counter, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(Revision(mode) == 0 && f.Vm.WorldReport.Length > 0, "Locked counter blocked audio configuration or hid its warning");
            File.WriteAllText(counter, "74");
            Check(Revision(mode) == 74, "Configuration did not recover after the counter lock was released");
            foreach (var invalid in new[] { "-1", "2147483648", "1.5", "null" })
            {
                File.WriteAllText(counter, invalid);
                Check(Revision(mode) == 0, "Invalid revision was published: " + invalid);
            }
            File.WriteAllText(counter, "75");
            Check(Revision(mode) == 75, "Repaired counter remained stuck on fallback zero");
        }
    }
}
