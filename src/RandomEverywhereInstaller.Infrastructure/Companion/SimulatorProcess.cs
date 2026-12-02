using System.Diagnostics;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>The one place that asks whether Microsoft Flight Simulator is running (issue 152 C02).</summary>
public static class SimulatorProcess
{
    private static readonly string[] Names = ["FlightSimulator", "FlightSimulator2024", "MicrosoftFlightSimulator"];

    public static bool IsRunning()
    {
        // The test runs set RE_TEST_SIMULATOR_PROBE=off so a flight session on the machine cannot fail the suites; tests of the running case inject their own probe.
        if (Environment.GetEnvironmentVariable("RE_TEST_SIMULATOR_PROBE") == "off") return false;
        foreach (var name in Names)
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Length > 0) return true; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return false;
    }
}
