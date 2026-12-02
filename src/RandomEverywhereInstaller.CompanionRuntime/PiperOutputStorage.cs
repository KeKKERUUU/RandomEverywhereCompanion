using System;
using System.IO;
using RandomEverywhereInstaller.Storage;

namespace HPGMissionCompanion
{
    internal static class PiperOutputStorage
    {
        internal static string Create(string audioRoot)
        {
            var root = CompanionStoragePaths.ValidateRoot(audioRoot);
            var path = CompanionStoragePaths.ManagedPath(root,
                Path.Combine("Temp", "Piper", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(path);
            CompanionStoragePaths.RejectLinks(path);
            return path;
        }

        internal static string ValidateOutput(string session, string file)
        {
            var full = Path.GetFullPath(file);
            if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(session), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(full), ".wav", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Piper returned a file outside its audio session.");
            CompanionStoragePaths.RejectLinks(full);
            return full;
        }

        internal static void Cleanup(string session)
        {
            CompanionStoragePaths.RejectLinks(session);
            if (!Directory.Exists(session)) return;
            // Never recursively traverse an output folder. Unexpected files or child
            // directories are retained rather than assumed to belong to Piper.
            foreach (var file in Directory.GetFiles(session, "*.wav"))
                File.Delete(ValidateOutput(session, file));
            if (Directory.GetFileSystemEntries(session).Length == 0)
                Directory.Delete(session, false);
        }
    }
}
