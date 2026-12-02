using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void NoRawCopyOrReplaceOutsideEncryptionSafeFile()
    {
        var src = Path.Combine(FindRepositoryRoot(), "src");
        var raw = new Regex(@"(?<![\w.])(System\.IO\.)?File\.(Copy|Replace)\(");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
            if (Path.GetFileName(file) == "EncryptionSafeFile.cs") continue;
            if (raw.IsMatch(File.ReadAllText(file))) offenders.Add(Path.GetRelativePath(src, file));
        }
        if (offenders.Count > 0) throw new InvalidOperationException("Raw File.Copy/File.Replace (fails on NTFS-encrypted folders, issue 164): use EncryptionSafeFile in " + string.Join(", ", offenders));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EncryptionSafeFileCopiesAndReplaces()
    {
        var dir = Path.Combine(Path.GetTempPath(), "esf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var a = Path.Combine(dir, "a.txt"); var b = Path.Combine(dir, "b.txt"); var t = Path.Combine(dir, "t.tmp"); var bk = Path.Combine(dir, "bk.txt");
            File.WriteAllText(a, "one");
            EncryptionSafeFile.Copy(a, b, false);
            if (File.ReadAllText(b) != "one") throw new InvalidOperationException("copy content");
            File.WriteAllText(t, "two");
            EncryptionSafeFile.Replace(t, b, bk);
            if (File.ReadAllText(b) != "two" || File.ReadAllText(bk) != "one" || File.Exists(t)) throw new InvalidOperationException("replace result");
            File.WriteAllText(t, "three");
            EncryptionSafeFile.Replace(t, Path.Combine(dir, "new.txt"), null);
            if (File.ReadAllText(Path.Combine(dir, "new.txt")) != "three") throw new InvalidOperationException("replace to new");
            // real encrypted file when the volume supports EFS (skipped quietly otherwise)
            try
            {
                var e = Path.Combine(dir, "e.txt"); File.WriteAllText(e, "enc"); File.Encrypt(e);
                if ((File.GetAttributes(e) & FileAttributes.Encrypted) != 0)
                {
                    var c = Path.Combine(dir, "c.txt");
                    EncryptionSafeFile.Copy(e, c, false);
                    File.WriteAllText(t, "new-enc");
                    EncryptionSafeFile.Replace(t, e, Path.Combine(dir, "ebk.txt"));
                    if (File.ReadAllText(c) != "enc" || File.ReadAllText(e) != "new-enc" || File.Exists(t)) throw new InvalidOperationException("encrypted case");
                }
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException) { }
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
