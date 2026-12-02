using System;
using System.IO;
using System.Linq;
using System.Text;
using RandomEverywhereInstaller.Storage;

namespace HPGMissionCompanion
{
    internal static class RuntimeAtomicFile
    {
        internal static void WriteText(string path, string text)
        {
            WriteBytes(path, new UTF8Encoding(false).GetBytes(text));
        }

        internal static void WriteBytes(string path, byte[] bytes)
        {
            path = Path.GetFullPath(path);
            CompanionStoragePaths.RejectLinks(path);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (!File.ReadAllBytes(temporary).SequenceEqual(bytes)) throw new IOException("File write verification failed.");
                CompanionStoragePaths.RejectLinks(path);
                if (File.Exists(path)) RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
