#nullable enable
using System;
using System.IO;

namespace RandomEverywhereInstaller.Storage
{
    /// <summary>
    /// Copy and replace that work with NTFS-encrypted files (issue 164). The work folder and the packages of the simulator can be encrypted by the user:
    /// File.Copy then fails with "the specified file could not be encrypted" when the destination cannot hold an encrypted file, and File.Replace fails
    /// with "invalid parameter" half way, sometimes after it has already consumed the temporary file. Every copy and replace of the Companion goes through
    /// this class (a repository test refuses a raw File.Copy or File.Replace anywhere else), so the content is copied or written instead of the attributes.
    /// </summary>
    public static class EncryptionSafeFile
    {
        static bool IsEncrypted(string path)
        {
            try { return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.Encrypted) != 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>Copies the content of a file; an encrypted source is copied as plain content, never with File.Copy.</summary>
        public static void Copy(string source, string destination, bool overwrite = false)
        {
            if (IsEncrypted(source))
            {
                CopyContent(source, destination, overwrite);
                return;
            }
            try { File.Copy(source, destination, overwrite); }
            catch (IOException) when (File.Exists(source) && IsEncrypted(destination))
            {
                // an existing encrypted destination refused the copy: write into it
                CopyContent(source, destination, overwrite);
            }
        }

        static void CopyContent(string source, string destination, bool overwrite)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(destination, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
        }

        /// <summary>
        /// Puts the content of the temporary file over the target and removes the temporary file; the old target goes to the backup path when one is given.
        /// With an encrypted target or temporary file File.Replace is not tried: the content is written into the existing target, which keeps its attributes.
        /// </summary>
        public static void Replace(string temporary, string target, string? backup, bool ignoreMetadataErrors = false)
        {
            if (!File.Exists(target))
            {
                File.Move(temporary, target);
                return;
            }
            if (!IsEncrypted(target) && !IsEncrypted(temporary))
            {
                try
                {
                    File.Replace(temporary, target, backup, ignoreMetadataErrors);
                    return;
                }
                catch (IOException) when (File.Exists(temporary)) { }
                catch (ArgumentException) when (File.Exists(temporary)) { }
                catch (UnauthorizedAccessException) when (File.Exists(temporary)) { }
            }
            if (backup != null) Copy(target, backup, true);
            var content = File.ReadAllBytes(temporary);
            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                output.Write(content, 0, content.Length);
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
