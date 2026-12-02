using System;
using System.Diagnostics;

namespace HPGMissionCompanion
{
    // Which program listens on a TCP port (name, PID and path), so that a busy-port message says who holds it.
    internal static class PortInfo
    {
        public static string Owner(int port)
        {
            try
            {
                var psi = new ProcessStartInfo("netstat", "-ano") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (var process = Process.Start(psi))
                {
                    var text = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(5000);
                    foreach (var line in text.Split('\n'))
                    {
                        var fields = line.Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                        // TCP local remote state pid: a listening socket has an empty remote address (0.0.0.0:0 or [::]:0)
                        if (fields.Length < 5 || fields[0] != "TCP" || !fields[1].EndsWith(":" + port, StringComparison.Ordinal) || !fields[2].EndsWith(":0", StringComparison.Ordinal)) continue;
                        int pid;
                        if (!int.TryParse(fields[fields.Length - 1], out pid)) continue;
                        string name = "PID " + pid, path = "";
                        try { using (var owner = Process.GetProcessById(pid)) { name = owner.ProcessName; try { path = owner.MainModule.FileName; } catch (Exception) { } } }
                        catch (Exception) { }
                        return name + " (PID " + pid + (path.Length > 0 ? ", " + path : "") + ")";
                    }
                }
            }
            catch (Exception) { }
            return "";
        }
    }
}
