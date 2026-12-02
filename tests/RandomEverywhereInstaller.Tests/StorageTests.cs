using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void StoragePreflightPreservesFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var storage = Path.Combine(root, "audio");
            Directory.CreateDirectory(storage);
            var existing = Path.Combine(storage, "personal.wav");
            File.WriteAllText(existing, "original recording");
            CompanionStoragePaths.PreflightDownloads(storage);
            Equal("original recording", File.ReadAllText(existing));
            Equal(1, Directory.GetFiles(storage).Length);
            Equal(Path.Combine(storage, "voices", "piper", "en_US-ryan-high.onnx"),
                CompanionStoragePaths.ManagedPath(storage, @"voices\piper\en_US-ryan-high.onnx"));
            True(!CompanionStoragePaths.DefaultRoot.Contains(".RandomEverywhereCompanion", StringComparison.Ordinal), "Default points to legacy MSFS storage");
            var legacySibling = Path.Combine(root, ".RandomEverywhereCompanion", "Audio");
            Equal(legacySibling, CompanionStoragePaths.ValidateRoot(legacySibling, Path.Combine(root, "Community")));
            CompanionStoragePaths.PreflightDownloads(legacySibling);
            True(Directory.Exists(legacySibling), "Safe legacy sibling storage was rejected by runtime preflight");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void StorageRejectsUnsafeLocations()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            foreach (var relative in new[] { "../outside", @"..\outside", "file:stream", "CON", "voice.", "voice ", @"nested\..\escape" })
                RejectWorld(() => CompanionStoragePaths.ManagedPath(root, relative));
            foreach (var location in new[] {
                Path.Combine(root, "Community", "audio"),
                Path.Combine(root, "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "Packages", ".RandomEverywhereCompanion", "Audio"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "REAudio"),
                @"C:\", @"C:relative", @"\\server\audio" })
                RejectWorld(() => CompanionStoragePaths.ValidateRoot(location));
            RejectWorld(() => CompanionStoragePaths.ValidateRoot(Path.Combine(root, "renamed-community", "audio"), Path.Combine(root, "renamed-community")));
            True(!Directory.Exists(Path.Combine(root, "Community")), "Validation created a forbidden location");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void StorageRejectsLinksWithPreciseDiagnostics()
    {
        var root = CreateTemporaryDirectory();
        var storage = Path.Combine(root, "audio");
        var outside = Path.Combine(root, "outside");
        var link = Path.Combine(storage, "piper");
        Directory.CreateDirectory(storage); Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "untouched");
        try
        {
            CreateTestJunction(link, outside);
            try { CompanionStoragePaths.PreflightDownloads(storage); throw new InvalidOperationException("Linked Piper directory accepted"); }
            catch (IOException error) { True(error.Message.Contains(link, StringComparison.Ordinal), "Offending junction was not reported"); }
            RejectWorld(() => CompanionStoragePaths.ManagedPath(storage, @"piper\new\child.onnx"));
            RejectWorld(() => CompanionStoragePaths.Prepare(Path.Combine(link, "new")));
            Equal("untouched", File.ReadAllText(sentinel));
            True(!Directory.Exists(Path.Combine(outside, "new")), "Preflight wrote through a junction");
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }
}
