using System.Reflection;
using System.Text.Json;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void OverlapSnapshotCompatibility()
    {
        using var f = new Fixture();
        var load = typeof(CompanionViewModel).GetMethod("LoadAdvancedSettings", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var configuration = typeof(CompanionViewModel).GetMethod("Configuration", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var legacy in new[] { "", "true", "false" })
        foreach (var mode in new[] { "", "-1", "0", "1", "2", "3", "999999999999", "1.5", "null", "\"invalid\"" })
        {
            var fields = new List<string>();
            if (legacy.Length != 0) fields.Add("\"OverlapLanes\":" + legacy);
            if (mode.Length != 0) fields.Add("\"OverlapMode\":" + mode);
            using var json = JsonDocument.Parse("{" + string.Join(",", fields) + "}");
            var expected = int.TryParse(mode, out var number) && number is >= 0 and <= 2 ? number : legacy == "false" ? 0 : 1;
            load.Invoke(f.Vm, [json.RootElement]);
            Check(f.Vm.OverlapMode == expected, "Snapshot overlap normalization differs from worker/profile: " + legacy + "/" + mode);
            load.Invoke(f.Vm, [json.RootElement]);
            using var config = JsonDocument.Parse(JsonSerializer.Serialize(configuration.Invoke(f.Vm, ["synthetic"])));
            Check(config.RootElement.GetProperty("OverlapMode").GetInt32() == expected, "Snapshot/configuration round-trip lost overlap mode");
        }
    }
}
