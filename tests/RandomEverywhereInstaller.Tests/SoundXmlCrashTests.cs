using System.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static int SoundCrashChild(string suppliedRoot)
    {
        var root = Path.GetFullPath(suppliedRoot);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(root, "sound-crash-fixture.marker"))) return 91;
        var sound = Path.Combine(root, "sound.xml");
        var layout = Path.Combine(root, "layout.json");
        var plan = new[]
        {
            new SoundXmlPatchFile(sound, SoundXmlPatchTransaction.Hash(File.ReadAllBytes(sound)), "changed sound"u8.ToArray()),
            new SoundXmlPatchFile(layout, SoundXmlPatchTransaction.Hash(File.ReadAllBytes(layout)), "changed layout"u8.ToArray())
        };
        SoundXmlPatchTransaction.Apply(Path.Combine(root, "data"), plan, p => p == sound || p == layout,
            () => false, CancellationToken.None, index =>
            {
                if (index != 0) return;
                Console.WriteLine("PATCH_WRITTEN"); Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite); // Parent owns and terminates this isolated test process.
            });
        return 92;
    }

    private static void SoundXmlProcessCrashRecovery()
    {
        var root = CreateTemporaryDirectory();
        Process? child = null;
        try
        {
            File.WriteAllText(Path.Combine(root, "sound-crash-fixture.marker"), "isolated test");
            var sound = Path.Combine(root, "sound.xml");
            var layout = Path.Combine(root, "layout.json");
            File.WriteAllText(sound, "original sound"); File.WriteAllText(layout, "original layout");
            var originalDate = File.GetLastWriteTimeUtc(sound);
            var host = Environment.ProcessPath ?? throw new InvalidOperationException("Test host missing.");
            var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--sound-crash-fixture"); start.ArgumentList.Add(root);
            child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated crash fixture.");
            var ready = child.StandardOutput.ReadLineAsync();
            True(ready.Wait(TimeSpan.FromSeconds(15)) && ready.Result == "PATCH_WRITTEN", "Child did not reach the crash checkpoint.");
            child.Kill(entireProcessTree: true);
            True(child.WaitForExit(5000), "Terminated fixture did not exit.");
            Equal("changed sound", File.ReadAllText(sound));
            Equal("original layout", File.ReadAllText(layout));
            var pending = SoundXmlPatchTransaction.Pending(Path.Combine(root, "data"));
            Equal(1, pending.Count);
            SoundXmlPatchTransaction.Recover(pending[0], p => p == sound || p == layout, () => false);
            Equal("original sound", File.ReadAllText(sound));
            Equal("original layout", File.ReadAllText(layout));
            Equal(originalDate, File.GetLastWriteTimeUtc(sound));
            Equal(0, SoundXmlPatchTransaction.Pending(Path.Combine(root, "data")).Count);
            True(File.Exists(Path.Combine(pending[0], "0.original")), "Recovery removed its backup evidence.");
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); }
                child.Dispose();
            }
            Directory.Delete(root, true);
        }
    }
}
