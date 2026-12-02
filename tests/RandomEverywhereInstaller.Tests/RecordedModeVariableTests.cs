namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Dr.DougRoss log 2026-11-20: recorded voices have no voice server, so the mission must be told (L:HMC_APP_RECORDED) not to try to connect,
    // otherwise voice app lost / AUDIOINHIBIT 0 / the Companion writing 1 again repeated about every 3 s.
    private static void RecordedModePublishesItsVariable()
    {
        var runtime = Path.Combine(FindRepositoryRoot(), "src", "RandomEverywhereInstaller.CompanionRuntime");
        var simLink = File.ReadAllText(Path.Combine(runtime, "Upstream", "SimLink.cs"));
        var worker = File.ReadAllText(Path.Combine(runtime, "Worker.cs"));
        if (!simLink.Contains("VarRecorded = \"L:HMC_APP_RECORDED\"")) throw new InvalidOperationException("VarRecorded constant missing");
        if (!simLink.Contains("VarVoiceLang, VarRecorded }")) throw new InvalidOperationException("VarRecorded is not reset to 0 when the session stops");
        var recorded = worker.IndexOf("if (preferences.Mode == \"recorded\")", StringComparison.Ordinal);
        var one = worker.IndexOf("SimLink.Publish(SimLink.VarRecorded, 1);", StringComparison.Ordinal);
        var zero = worker.IndexOf("SimLink.Publish(SimLink.VarRecorded, 0);", StringComparison.Ordinal);
        if (recorded < 0 || one < recorded || zero < one) throw new InvalidOperationException("Recorded branch must publish 1 and the synthetic branch 0");
    }
}
