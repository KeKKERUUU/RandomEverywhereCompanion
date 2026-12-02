using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundXmlRecovery()
    {
        var root = CreateTemporaryDirectory();
        FileStream? locked = null;
        try
        {
            var sound = Path.Combine(root, "sound.xml");
            var layout = Path.Combine(root, "layout.json");
            var soundBytes = System.Text.Encoding.UTF8.GetBytes("original sound");
            var layoutBytes = System.Text.Encoding.UTF8.GetBytes("original layout");
            File.WriteAllBytes(sound, soundBytes);
            File.WriteAllBytes(layout, layoutBytes);
            var originalDate = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var patchedDate = originalDate.AddDays(1);
            File.SetLastWriteTimeUtc(sound, originalDate);
            bool Allowed(string path) => path == sound || path == layout;
            var plans = new[]
            {
                new SoundXmlPatchFile(sound, SoundXmlPatchTransaction.Hash(soundBytes), "new sound"u8.ToArray(), patchedDate),
                new SoundXmlPatchFile(layout, SoundXmlPatchTransaction.Hash(layoutBytes), "new layout"u8.ToArray())
            };
            var data = Path.Combine(root, "data");
            var failed = false;
            try
            {
                SoundXmlPatchTransaction.Apply(data, plans, Allowed, () => false, CancellationToken.None,
                    index => { if (index == 1) throw new IOException("injected after layout write"); });
            }
            catch (IOException) { failed = true; }
            True(failed, "Injected sound patch failure was swallowed.");
            True(File.ReadAllBytes(sound).SequenceEqual(soundBytes) && File.ReadAllBytes(layout).SequenceEqual(layoutBytes), "Whole operation was not restored.");
            Equal(originalDate, File.GetLastWriteTimeUtc(sound));
            var simulatorStarted = false;
            failed = false;
            try
            {
                SoundXmlPatchTransaction.Apply(data, plans, Allowed, () => simulatorStarted, CancellationToken.None,
                    _ => simulatorStarted = true);
            }
            catch (IOException) { failed = true; }
            True(failed && File.ReadAllBytes(sound).SequenceEqual(soundBytes) && File.ReadAllBytes(layout).SequenceEqual(layoutBytes),
                "External MSFS start did not interrupt and restore the operation.");
            failed = false;
            try
            {
                SoundXmlPatchTransaction.Apply(data, plans, Allowed, () => false, CancellationToken.None,
                    index =>
                    {
                        if (index != 0) return;
                        locked = new FileStream(sound, FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("injected with locked sound");
                    });
            }
            catch (AggregateException) { failed = true; }
            True(failed, "Incomplete rollback was not reported.");
            var sessions = Directory.GetDirectories(Path.Combine(data, "SoundXmlRecovery"));
            var pending = sessions.Single(p => File.ReadAllText(Path.Combine(p, "journal.json")).Contains("Applying", StringComparison.Ordinal));
            True(File.Exists(Path.Combine(pending, "0.original")), "Recovery evidence was deleted.");
            locked!.Dispose(); locked = null;
            failed = false;
            try { SoundXmlPatchTransaction.Apply(data, plans, Allowed, () => false, CancellationToken.None); }
            catch (IOException) { failed = true; }
            True(failed, "New patch ignored incomplete recovery.");
            failed = false;
            try { SoundXmlPatchTransaction.Recover(pending, Allowed, () => true); }
            catch (IOException) { failed = true; }
            True(failed, "Recovery ran with MSFS open.");
            SoundXmlPatchTransaction.Recover(pending, Allowed, () => false);
            SoundXmlPatchTransaction.Recover(pending, Allowed, () => false);
            True(File.ReadAllBytes(sound).SequenceEqual(soundBytes), "Restart recovery did not restore sound.");
            var committed = SoundXmlPatchTransaction.Apply(data, plans, Allowed, () => false, CancellationToken.None);
            True(File.ReadAllText(Path.Combine(committed, "journal.json")).Contains("Committed", StringComparison.Ordinal), "Successful operation did not commit.");
            Equal("new sound", File.ReadAllText(sound));
            Equal(patchedDate, File.GetLastWriteTimeUtc(sound));
            Equal("new layout", File.ReadAllText(layout));
            True(File.Exists(Path.Combine(committed, "0.original")), "Committed backup was discarded.");
        }
        finally { locked?.Dispose(); Directory.Delete(root, true); }
    }
}
