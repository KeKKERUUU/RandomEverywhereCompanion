using System;
using System.IO;
using System.Text.RegularExpressions;

namespace HPGMissionCompanion
{
    // Gain-only routing; never re-encode recordings or apply synthetic radio processing.
    internal static class NewDispatchAlerts
    {
        internal static int Level = 100;
        internal static bool Matches(string path, string variable = null)
        {
            string name = Path.GetFileName(path ?? "");
            return Regex.IsMatch(name, @"\AAND\.NEW\.DISPATCH[1-4]?\.wav\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                name.Equals("AND.Inside.TabletAlarm2.wav", StringComparison.OrdinalIgnoreCase) ||
                (variable != null && Regex.IsMatch(variable, @"\AL:[A-Z0-9_]+DISPATCHED[1-4]?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }
        internal static float Gain(string path, string variable = null)
        {
            return Matches(path, variable) ? Math.Max(0, Math.Min(100, Level)) / 100.0f : 1.0f;
        }
    }
}
