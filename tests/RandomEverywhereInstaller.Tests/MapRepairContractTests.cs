using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void MapFailure(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected a rejected map repair.");
    }
    private static void RunMapRepairContracts()
    {
        Run("Map JSON changes only recognized source tokens, never quoted braces or unrelated fields", MapJsonTokenContract);
        RunWindows("Map repair preserves both aircraft and refuses unknown roots and malformed files", MapDestinationContract);
        RunWindows("Map repair restores files and absent metadata after each failure or cancellation", MapRollbackContract);
        RunWindows("Map recovery waits for MSFS and preserves external changes and locked files", MapPendingRecoveryContract);
        RunWindows("Map repair uses Store physical Community and refuses nested links", MapStorePathContract, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
    }
    private sealed class MapFixtureState : IDisposable
    {
        internal string Root = CreateTemporaryDirectory();
        internal string Community => Path.Combine(Root, "Community");
        internal string Backups => Path.Combine(Root, "Data", "Backups", "Maps");
        internal string First => Path.Combine(Community, "hpg-airbus-h145", "html_ui", "HPG", "DMAP.json");
        internal string Key => Path.GetRelativePath(Community, First).Replace('\\', '/');
        internal Dictionary<string, RecoveryOriginal> Originals;
        internal MapFixtureState()
        {
            foreach (var package in new[] { "hpg-airbus-h145", "hpg-airbus-h160", "hpg-airbus-h145-user-livery" })
            {
                var dir = Directory.CreateDirectory(Path.Combine(Community, package, "html_ui", "HPG")).FullName;
                File.WriteAllText(Path.Combine(dir, "DMAP.json"), MapFixture, new UTF8Encoding(true));
                File.WriteAllText(Path.Combine(Community, package, "layout.json"), "{\"content\":[]}");
                File.WriteAllText(Path.Combine(Community, package, "manifest.json"), "{\"total_package_size\":\"0\"}");
                File.WriteAllText(Path.Combine(dir, "foreign.json"), MapFixture);
            }
            Originals = RecoverySnapshot(Community);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private static void MapJsonTokenContract()
    {
        var text = "{\"label\":\"braces } { and url " + MapTilePatchService.OldStreetUrl + "\",\"source\":{\"url\":\"" +
            MapTilePatchService.OldStreetUrl + "\",\"attributions\":\"old\",\"nested\":{\"attributions\":\"keep\"}}}";
        var expected = text.Replace("\"url\":\"" + MapTilePatchService.OldStreetUrl, "\"url\":\"" + MapTilePatchService.NewStreetUrl, StringComparison.Ordinal)
            .Replace("\"attributions\":\"old\"", "\"attributions\":\"&copy; Google Inc\"", StringComparison.Ordinal);
        Equal(expected, MapTilePatchService.Patch(text));
        Equal(expected, MapTilePatchService.Patch(expected));
        foreach (var bad in new[] { "{", "{\"url\":\"" + MapTilePatchService.OldStreetUrl + "\"}",
            "{\"url\":\"" + MapTilePatchService.OldStreetUrl + "\",\"url\":\"other\",\"attributions\":\"old\"}" })
            MapFailure(() => MapTilePatchService.Patch(bad));
        Equal("{\"url\":\"https://unknown.test/tiles\"}", MapTilePatchService.Patch("{\"url\":\"https://unknown.test/tiles\"}"));
    }
    private static void MapDestinationContract()
    {
        using var f = new MapFixtureState();
        Equal(2, MapTilePatchService.Find(f.Community).Count);
        File.WriteAllText(f.First, "{");
        MapFailure(() => MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, null, CancellationToken.None));
        Equal("{", File.ReadAllText(f.First));
        False(Directory.Exists(Path.Combine(f.Backups, "Recovery")), "Malformed input created a transaction.");
        File.WriteAllBytes(f.First, [0xff, 0xfe, 0x7b, 0x00]);
        MapFailure(() => MapTilePatchService.Find(f.Community));
        True(File.ReadAllBytes(f.First).SequenceEqual(new byte[] { 0xff, 0xfe, 0x7b, 0x00 }), "Invalid UTF-8 was rewritten.");
        File.WriteAllBytes(f.First, f.Originals[Path.GetRelativePath(f.Community, f.First)].Bytes);
        var result = MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, null, CancellationToken.None);
        Equal(2, result.Files); Equal(2, result.Packages);
        True(File.Exists(result.BackupDirectory!), "Map backup is missing.");
        True(File.ReadAllBytes(f.First).AsSpan().StartsWith(new byte[] { 239, 187, 191 }), "Map BOM was lost.");
        Equal(0, MapTilePatchService.Find(f.Community).Count);
        Equal(0, MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, null, CancellationToken.None).Files);
        foreach (var original in f.Originals.Where(pair => pair.Key.Contains("user-livery", StringComparison.Ordinal) || pair.Key.EndsWith("foreign.json", StringComparison.Ordinal)))
            True(File.ReadAllBytes(Path.Combine(f.Community, original.Key)).SequenceEqual(original.Value.Bytes), "Unrelated map content was modified.");
    }
    private static void MapRollbackContract()
    {
        foreach (var stage in new[] { "map", "layout", "manifest", "commit", "cancel", "absent" })
        {
            using var f = new MapFixtureState(); using var token = new CancellationTokenSource();
            if (stage == "absent")
            {
                File.Delete(Path.Combine(f.Community, "hpg-airbus-h145", "layout.json"));
                File.Delete(Path.Combine(f.Community, "hpg-airbus-h145", "manifest.json"));
                f.Originals = RecoverySnapshot(f.Community);
            }
            var point = stage switch
            {
                "map" or "cancel" => "written:" + f.Key,
                "layout" or "absent" => "written:hpg-airbus-h145/layout.json",
                "manifest" => "written:hpg-airbus-h145/manifest.json",
                _ => "before-commit"
            };
            var hit = false;
            MapFailure(() => MapTilePatchService.ApplyCore(f.Community, f.Backups, () => false, current =>
            {
                if (current != point || hit) return;
                hit = true; if (stage == "cancel") token.Cancel(); else throw new IOException("Injected map failure.");
            }, token.Token));
            True(hit, "Map boundary was not exercised: " + stage);
            AssertRecoverySnapshot(f.Community, f.Originals);
            False(MapTilePatchService.HasPendingRecovery(f.Backups), "Successful rollback still blocks retry.");
        }
    }
    private static void MapPendingRecoveryContract()
    {
        using var f = new MapFixtureState(); var running = false;
        MapFailure(() => MapTilePatchService.ApplyCore(f.Community, f.Backups, () => running, point =>
        { if (point == "written:" + f.Key) running = true; }, CancellationToken.None));
        True(MapTilePatchService.HasPendingRecovery(f.Backups), "MSFS start discarded recovery.");
        ExpectInstallerCode(() => MapTilePatchService.RecoverPending(f.Community, f.Backups, () => running), "SIM-004");
        running = false;
        var written = File.ReadAllBytes(f.First); File.WriteAllText(f.First, "external edit");
        MapFailure(() => MapTilePatchService.RecoverPending(f.Community, f.Backups, () => running));
        Equal("external edit", File.ReadAllText(f.First));
        File.WriteAllBytes(f.First, written);
        using (var held = new FileStream(f.First, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            MapFailure(() => MapTilePatchService.RecoverPending(f.Community, f.Backups, () => running));
        Equal(1, MapTilePatchService.RecoverPending(f.Community, f.Backups, () => running));
        Equal(0, MapTilePatchService.RecoverPending(f.Community, f.Backups, () => running));
        AssertRecoverySnapshot(f.Community, f.Originals);
        True(Directory.EnumerateFiles(Path.Combine(f.Backups, "Recovery"), "operations.jsonl", SearchOption.AllDirectories).Any(), "Recovery evidence lost.");
    }
    private static void MapStorePathContract()
    {
        using var f = new MapFixtureState();
        var parent = Directory.CreateDirectory(Path.Combine(f.Root, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe")).FullName;
        var link = Path.Combine(parent, "LocalCache"); CreateTestJunction(link, f.Root);
        var nested = Path.Combine(f.Community, "hpg-airbus-h145", "html_ui", "linked");
        try
        {
            Equal(2, MapTilePatchService.Find(Path.Combine(link, "Community")).Count);
            CreateTestJunction(nested, Path.Combine(f.Community, "hpg-airbus-h160", "html_ui"));
            MapFailure(() => MapTilePatchService.Find(f.Community));
            Directory.Delete(nested);
            AssertRecoverySnapshot(f.Community, f.Originals);
        }
        finally { if (Directory.Exists(nested)) Directory.Delete(nested); Directory.Delete(link); }
    }
}
