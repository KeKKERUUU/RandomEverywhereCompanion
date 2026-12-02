using System;
using System.Text.RegularExpressions;

namespace HPGMissionCompanion
{
    // Pack compatibility uses the upstream protocol version, not the companion release.
    internal static class VersionCompatibility
    {
        internal const string RuntimeVersion = "0.39";

        public static bool SupportsMinimum(string minimum)
        {
            if (string.IsNullOrEmpty(minimum)) return true;
            int needMajor, needMinor, haveMajor, haveMinor;
            return Regex.IsMatch(minimum, "^[0-9]+\\.[0-9]+$") && ParseVersion(minimum, out needMajor, out needMinor) &&
                ParseVersion(RuntimeVersion, out haveMajor, out haveMinor) &&
                (needMajor < haveMajor || (needMajor == haveMajor && needMinor <= haveMinor));
        }

        public static bool ParseVersion(string text, out int major, out int minor)
        {
            major = 0; minor = 0;
            if (string.IsNullOrEmpty(text)) return false;
            var match = Regex.Match(text, "(\\d+)\\.(\\d+)");
            return match.Success && int.TryParse(match.Groups[1].Value, out major) &&
                int.TryParse(match.Groups[2].Value, out minor);
        }
    }
}
