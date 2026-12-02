#nullable enable
using System;
using System.IO;

namespace RandomEverywhereInstaller.Storage
{
    /// <summary>Shared .NET 10/.NET Framework guards for user-owned runtime storage.</summary>
    public static class CompanionStoragePaths
    {
        public static string DefaultDataRoot
        {
            get
            {
                // Test runs set RE_COMPANION_DATA_ROOT so that their sessions, backups and journals never reach the data of the installed program.
                var redirected = Environment.GetEnvironmentVariable("RE_COMPANION_DATA_ROOT");
                if (!string.IsNullOrWhiteSpace(redirected) && Path.IsPathRooted(redirected)) return Path.GetFullPath(redirected);
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RandomAndEverywhereCompanion");
            }
        }

        public static string DefaultRoot
        {
            get { return Path.Combine(DefaultDataRoot, "Audio"); }
        }

        public static bool IsWithin(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var parent = Path.GetFullPath(root).TrimEnd('\\', '/');
            return full.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        // Inspect existing ancestors even when the final directory does not exist yet.
        // Only absence is ignored: denied access and other I/O failures fail closed.
        public static string? FindLink(string path)
        {
            var current = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return current;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                var parent = Path.GetDirectoryName(current.TrimEnd('\\', '/'));
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
            return null;
        }

        public static void RejectLinks(string path)
        {
            var link = FindLink(path);
            if (link != null) throw new IOException("Storage path follows a link/reparse point: " + link + ". Choose a physical folder outside MSFS.");
        }

        public static string ValidateRoot(string root, string community = "")
        {
            if (string.IsNullOrWhiteSpace(root) || root.Length < 3 || !char.IsLetter(root[0]) ||
                root[1] != ':' || (root[2] != '\\' && root[2] != '/'))
                throw new IOException("Choose an absolute folder on a local disk for audio storage.");
            var full = Path.GetFullPath(root).TrimEnd('\\', '/');
            if (full.Length <= 3 || File.Exists(full))
                throw new IOException("Audio storage must be a dedicated directory, not a drive root or file: " + full);
            foreach (var segment in full.Substring(3).Split('\\', '/'))
            {
                ValidateSegment(segment);
                if (segment.Equals("Community", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("Official", StringComparison.OrdinalIgnoreCase) ||
                    segment.StartsWith("Microsoft.Limitless_", StringComparison.OrdinalIgnoreCase) ||
                    segment.StartsWith("Microsoft.FlightSimulator_", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Audio storage must be outside MSFS package folders: " + full);
            }
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86 })
                if (IsWithin(full, Environment.GetFolderPath(special)))
                    throw new IOException("Audio storage cannot be inside Windows or Program Files: " + full);
            if (IsWithin(full, community))
                throw new IOException("Audio storage cannot be inside the selected Community: " + full);
            RejectLinks(full);
            return full;
        }

        public static string ManagedPath(string root, string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || HasColon(relative))
                throw new InvalidDataException("Invalid managed relative path: " + relative);
            foreach (var segment in relative.TrimEnd('\\', '/').Split('\\', '/')) ValidateSegment(segment);
            var prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(prefix, relative));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Path escapes storage root: " + full + " (root: " + prefix + ")");
            RejectLinks(full);
            return full;
        }

        private static bool HasColon(string value)
        {
#if NETFRAMEWORK
            return value.IndexOf(':') >= 0;
#else
            return value.Contains(':');
#endif
        }

        private static void ValidateSegment(string segment)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment == "." || segment == ".." ||
                segment[segment.Length - 1] == '.' || segment[segment.Length - 1] == ' ' ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Invalid storage path segment: " + segment);
            var stem = segment.Split('.')[0].ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] >= '1' && stem[3] <= '9'))
                throw new InvalidDataException("Reserved Windows path segment: " + segment);
        }

        public static void Prepare(string root, string community = "")
        {
            root = ValidateRoot(root, community);
            Directory.CreateDirectory(root);
            // Only the uniquely created probe is removed; no existing file is overwritten.
            var probe = ManagedPath(root, ".write-probe-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }

        public static void PreflightDownloads(string root)
        {
            Prepare(root);
            foreach (var relative in new[] { ".staging", "piper", "voices", @"voices\piper", @"voices\piper-catalog.json",
                "Runtime", "audio", "voicepacks", "profiles", "voice-settings.json", "runtime-preferences.json", "voice-runtime.log" })
                ManagedPath(root, relative);
        }
    }
}
