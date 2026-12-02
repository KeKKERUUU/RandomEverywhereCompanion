using System;
using System.IO;
using RandomEverywhereInstaller.Storage;

namespace HPGMissionCompanion
{
    // Runtime writes stay under managed data roots and never follow junctions.
    internal static class RuntimeFileSafety
    {
        // The Community folder of a Microsoft Store simulator lives behind a junction (LocalCache). That link belongs to the
        // simulator, not to the pack author: only links below this root are refused for the recorded packs found there.
        static string trustedRoot;

        public static void TrustRoot(string root)
        {
            trustedRoot = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root).TrimEnd('\\', '/');
        }

        public static bool HasReparsePoint(string path)
        {
            return FindLink(path) != null;
        }

        public static string FindLink(string path)
        {
            var root = trustedRoot;
            var full = Path.GetFullPath(path);
            if (root == null || !(full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)))
                return CompanionStoragePaths.FindLink(path);
            var current = full;
            while (current.Length > root.Length)
            {
                try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return current; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                current = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(current)) break;
            }
            return null;
        }

        public static string ManagedPath(string root, string relative)
        {
            return CompanionStoragePaths.ManagedPath(root, relative);
        }
    }
}
