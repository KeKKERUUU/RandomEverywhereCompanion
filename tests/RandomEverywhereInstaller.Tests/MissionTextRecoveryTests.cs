using System.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private sealed class MissionCopyFixture : IDisposable
    {
        internal string Root { get; } = CreateTemporaryDirectory();
        internal string Data => Path.Combine(Root, "data");
        internal string Script => Path.Combine(Root, "pkg", "hpgmission", "mission", MissionTextService.ScriptName);
        internal string Clone => MissionTextService.CopyPath(Script, "IT");
        internal string State => Path.Combine(Data, "UiTexts", "copies.json");
        internal byte[] OriginalClone { get; }
        internal byte[] OriginalState { get; }
        internal MissionCopyFixture()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Script)!);
            File.WriteAllText(Script, TextScript);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Script)!, MissionTextService.ManifestName), TextManifest);
            var service = new MissionTextService(Data);
            Equal(MissionTextOutcome.Applied, service.Create(Script, "IT", TextLanguage(("UI.1", "Prima {0}"))).Outcome);
            OriginalClone = File.ReadAllBytes(Clone); OriginalState = File.ReadAllBytes(State);
        }
        internal void CheckOriginals()
        {
            True(File.ReadAllBytes(Clone).SequenceEqual(OriginalClone), "Previous clone was lost");
            True(File.ReadAllBytes(State).SequenceEqual(OriginalState), "Previous copy state was lost");
            Equal(TextScript, File.ReadAllText(Script));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private static void MissionCopyLegacyIndexerFolding()
    {
        using var f = new MissionCopyFixture();
        var service = new MissionTextService(f.Data);
        var language = TextLanguage(("UI.1", "Cœur ému {0}"));
        Equal(MissionTextOutcome.Applied, service.Create(f.Script, "IT", language).Outcome);
        var corrected = File.ReadAllText(f.Clone);
        True(corrected.Contains("Coeur emu {0}", StringComparison.Ordinal), "Expected folded ligature and preserved accent");
        var receipt = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(f.State))!;
        var copy = receipt["Copies"]![0]!.AsObject();
        copy.Remove("IndexerFoldingApplied");
        File.WriteAllText(f.State, receipt.ToJsonString());
        True(service.Copies(f.Script, [language]).Single().Current, "Compatible legacy copy should remain current");

        File.WriteAllText(f.Clone, corrected.Replace("Coeur", "Cœur", StringComparison.Ordinal));
        copy["PatchedSha256"] = MissionTextPatcher.Sha256(File.ReadAllBytes(f.Clone));
        File.WriteAllText(f.State, receipt.ToJsonString());
        True(!service.Copies(f.Script, [language]).Single().Current, "Matching legacy hashes hid an incompatible translation");
        Equal(MissionTextOutcome.Applied, service.UpdateAll(f.Script, _ => language, [language]).Single().Outcome);
        Equal(corrected, File.ReadAllText(f.Clone));
        Equal(TextScript, File.ReadAllText(f.Script));
        Equal(0, service.UpdateAll(f.Script, _ => language, [language]).Count);
    }

    private static void MissionCopyRecoveryBoundaries()
    {
        foreach (var boundary in new[] { "prepared:clone-IT", "prepared:state", "intent:clone-IT", "written:clone-IT", "written:state", "before-commit" })
        {
            using var f = new MissionCopyFixture();
            var service = new MissionTextService(f.Data) { CopyCheckpoint = point => { if (point == boundary) throw new IOException("injected " + point); } };
            Equal(MissionTextOutcome.WriteFailed, service.Create(f.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
            f.CheckOriginals();
            True(new MissionTextService(f.Data).Copies(f.Script).Single().Current, "Recovered pair is not current");
            var backups = Directory.EnumerateFiles(Path.Combine(f.Data, "UiTexts", "Recovery"), "*.bin", SearchOption.AllDirectories).ToArray();
            True(backups.Any(path => File.ReadAllBytes(path).SequenceEqual(f.OriginalClone)), "Previous clone backup was not retained");
        }
        using var corrupt = new MissionCopyFixture();
        File.WriteAllText(corrupt.State, "{");
        var failed = new MissionTextService(corrupt.Data).Create(corrupt.Script, "IT", TextLanguage(("UI.1", "Dopo {0}")));
        Equal(MissionTextOutcome.WriteFailed, failed.Outcome);
        Equal("{", File.ReadAllText(corrupt.State));
        True(File.ReadAllBytes(corrupt.Clone).SequenceEqual(corrupt.OriginalClone), "Corrupt state overwrote a valid clone");
        using var fresh = new MissionCopyFixture();
        var create = new MissionTextService(fresh.Data);
        Equal(MissionTextOutcome.Removed, create.Remove(fresh.Script, "IT").Outcome);
        var removedState = File.ReadAllBytes(fresh.State);
        create.CopyCheckpoint = point => { if (point == "written:clone-IT") throw new IOException("new clone interrupted"); };
        Equal(MissionTextOutcome.WriteFailed, create.Create(fresh.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
        True(!File.Exists(fresh.Clone) && File.ReadAllBytes(fresh.State).SequenceEqual(removedState), "Failed new clone left an untracked file");
        using var firstMission = new MissionCopyFixture();
        using var secondMission = new MissionCopyFixture();
        var shared = new MissionTextService(firstMission.Data);
        Equal(MissionTextOutcome.Applied, shared.Create(secondMission.Script, "IT", TextLanguage(("UI.1", "Seconda {0}"))).Outcome);
        Equal(firstMission.Clone, shared.Copies(firstMission.Script).Single().Path);
        Equal(secondMission.Clone, shared.Copies(secondMission.Script).Single().Path);
        Equal(MissionTextOutcome.Removed, shared.Remove(secondMission.Script, "IT").Outcome);
        True(shared.Copies(firstMission.Script).Single().Current && File.ReadAllBytes(firstMission.Clone).SequenceEqual(firstMission.OriginalClone), "Second mission overwrote first mission copy ownership");
        using var changedSource = new MissionCopyFixture();
        var newerEnglish = TextScript.Replace("0.997", "0.998", StringComparison.Ordinal);
        var sourceService = new MissionTextService(changedSource.Data) { CopyCheckpoint = point =>
        {
            if (point == "written:clone-IT") File.WriteAllText(changedSource.Script, newerEnglish);
        } };
        Equal(MissionTextOutcome.WriteFailed, sourceService.Create(changedSource.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
        Equal(newerEnglish, File.ReadAllText(changedSource.Script));
        True(File.ReadAllBytes(changedSource.Clone).SequenceEqual(changedSource.OriginalClone) && File.ReadAllBytes(changedSource.State).SequenceEqual(changedSource.OriginalState), "Concurrent English update was mixed with stale translated state");
        using var index = new MissionCopyFixture();
        var indexService = new MissionTextService(index.Data) { IndexRefreshForTest = _ => "locked index" };
        True(indexService.NeedsIndexRefresh(index.Script), "Committed clone lost pending index bookkeeping");
        Equal("locked index", indexService.RefreshIndex(index.Script));
        True(new MissionTextService(index.Data).NeedsIndexRefresh(index.Script), "Failed index was acknowledged");
        indexService.IndexRefreshForTest = _ => null;
        indexService.CopyCheckpoint = point => { if (point == "written:state") throw new IOException("index acknowledgement interrupted"); };
        True(indexService.RefreshIndex(index.Script) is not null && new MissionTextService(index.Data).NeedsIndexRefresh(index.Script), "Interrupted acknowledgement lost retry state");
        indexService.CopyCheckpoint = null;
        True(indexService.RefreshIndex(index.Script) is null && !indexService.NeedsIndexRefresh(index.Script), "Successful index retry was not acknowledged");
        using var inPlace = new MissionCopyFixture();
        var oldPatched = TextScript.Replace("Hello", "Ciao", StringComparison.Ordinal);
        File.WriteAllText(inPlace.Script, oldPatched);
        File.WriteAllText(Path.Combine(inPlace.Data, "UiTexts", "everywhere_all.pristine.json"), TextScript);
        File.WriteAllText(Path.Combine(inPlace.Data, "UiTexts", "state.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Language = "IT", PristineSha256 = MissionTextPatcher.Sha256(System.Text.Encoding.UTF8.GetBytes(TextScript)),
            PatchedSha256 = MissionTextPatcher.Sha256(System.Text.Encoding.UTF8.GetBytes(oldPatched)), Mission = "m", Applied = 1, Untranslated = 0, Rejected = 0, CopyPath = (string?)null
        }));
        var migration = new MissionTextService(inPlace.Data) { CopyCheckpoint = point => { if (point == "written:legacy-english") throw new IOException("legacy English restore interrupted"); } };
        Equal(MissionTextOutcome.WriteFailed, migration.Create(inPlace.Script, "IT", TextLanguage(("UI.1", "Nuovo {0}"))).Outcome);
        Equal(oldPatched, File.ReadAllText(inPlace.Script));
        migration.CopyCheckpoint = null;
        Equal(MissionTextOutcome.Applied, migration.Create(inPlace.Script, "IT", TextLanguage(("UI.1", "Nuovo {0}"))).Outcome);
        Equal(TextScript, File.ReadAllText(inPlace.Script));
        True(Directory.EnumerateFiles(Path.Combine(inPlace.Data, "UiTexts", "Recovery"), "*.bin", SearchOption.AllDirectories)
            .Any(path => File.ReadAllText(path) == oldPatched), "Legacy in-place content was not retained in a verified backup");
    }

    private static void MissionCopyRecoveryLockedState()
    {
        using var locked = new MissionCopyFixture();
        using (new FileStream(locked.State, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Equal(MissionTextOutcome.WriteFailed, new MissionTextService(locked.Data).Create(locked.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
            locked.CheckOriginals();
        }
    }

    private static void MissionCopyRecoveryLinkedCommunity()
    {
        using var linked = new MissionCopyFixture();
        var linkRoot = CreateTemporaryDirectory();
        var alias = Path.Combine(linkRoot, "Community");
        try
        {
            CreateTestJunction(alias, linked.Root);
            var logicalScript = Path.Combine(alias, "pkg", "hpgmission", "mission", MissionTextService.ScriptName);
            var linkedService = new MissionTextService(linked.Data);
            Equal(MissionTextOutcome.Applied, linkedService.Create(logicalScript, "IT", TextLanguage(("UI.1", "Alias {0}"))).Outcome);
            True(linkedService.Copies(logicalScript).Single().Current, "Approved Community junction no longer supports mission copies");
            Equal(TextScript, File.ReadAllText(linked.Script));
            using var retarget = new MissionCopyFixture();
            var priorBytes = File.ReadAllBytes(linked.Clone);
            Directory.Delete(alias);
            CreateTestJunction(alias, retarget.Root);
            Equal(MissionTextOutcome.Applied, linkedService.Create(logicalScript, "IT", TextLanguage(("UI.1", "Nuovo {0}"))).Outcome);
            True(File.ReadAllBytes(linked.Clone).SequenceEqual(priorBytes), "Completed journal wrote to the previous Community target");
            Directory.Delete(alias);
            CreateTestJunction(alias, linked.Root);
        }
        finally { if (Directory.Exists(alias)) Directory.Delete(alias); Directory.Delete(linkRoot, true); }
    }

    private static int MissionCopyCrashChild(string root, string boundary)
    {
        if (!File.Exists(Path.Combine(root, "mission-copy-test.marker"))) return 91;
        var service = new MissionTextService(Path.Combine(root, "data")) { CopyCheckpoint = point =>
        {
            if (point != boundary) return;
            Console.WriteLine("COPY_CHECKPOINT"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite);
        } };
        _ = service.Create(Path.Combine(root, "pkg", "hpgmission", "mission", MissionTextService.ScriptName), "IT", TextLanguage(("UI.1", "Dopo {0}")));
        return 92;
    }

    private static void KillMissionCopyChild(MissionCopyFixture f, string boundary)
    {
        File.WriteAllText(Path.Combine(f.Root, "mission-copy-test.marker"), "isolated fixture");
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--mission-copy-crash"); start.ArgumentList.Add(f.Root); start.ArgumentList.Add(boundary);
        using var child = Process.Start(start)!;
        try
        {
            var line = child.StandardOutput.ReadLineAsync();
            True(line.Wait(TimeSpan.FromSeconds(20)) && line.Result == "COPY_CHECKPOINT", "Copy child missed boundary " + boundary);
            Equal(MissionTextOutcome.WriteFailed, new MissionTextService(f.Data).Create(f.Script, "IT", TextLanguage(("UI.1", "Concurrent {0}"))).Outcome);
            child.Kill(entireProcessTree: true);
            True(child.WaitForExit(5000), "Copy fixture did not terminate");
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); } }
    }

    private static void MissionCopyRecoveryProcessDeath()
    {
        foreach (var boundary in new[] { "written:clone-IT", "written:state", "before-commit", "committed" })
        {
            using var f = new MissionCopyFixture();
            KillMissionCopyChild(f, boundary);
            var restarted = new MissionTextService(f.Data);
            True(restarted.Copies(f.Script).Single().Current, "Restart did not reconcile clone/state pair");
            if (boundary == "committed") True(File.ReadAllText(f.Clone).Contains("Dopo {0}", StringComparison.Ordinal), "Committed copy rolled back");
            else f.CheckOriginals();
            True(restarted.Copies(f.Script).Single().Current, "Recovery was not idempotent");
        }
        using var conflict = new MissionCopyFixture();
        KillMissionCopyChild(conflict, "written:clone-IT");
        File.WriteAllText(conflict.Clone, "user edit");
        var service = new MissionTextService(conflict.Data);
        Equal(MissionTextOutcome.WriteFailed, service.Create(conflict.Script, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
        Equal("user edit", File.ReadAllText(conflict.Clone));
        True(Directory.EnumerateFiles(Path.Combine(conflict.Data, "UiTexts", "Recovery"), "operations.jsonl", SearchOption.AllDirectories).Any(), "Conflict erased recovery evidence");
        var other = Path.Combine(conflict.Root, "other", "hpgmission", "mission", MissionTextService.ScriptName);
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, TextScript);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(other)!, MissionTextService.ManifestName), TextManifest);
        Equal(MissionTextOutcome.WriteFailed, service.Create(other, "IT", TextLanguage(("UI.1", "Dopo {0}"))).Outcome);
        True(!File.Exists(MissionTextService.CopyPath(other, "IT")), "Another mission wrote shared state while recovery was unresolved");
        using var legacy = new MissionCopyFixture();
        var oldFolder = Directory.CreateDirectory(Path.Combine(legacy.Root, "pkg", "hpgmission", "IT mission")).FullName;
        var oldCopy = Path.Combine(oldFolder, MissionTextService.ScriptName);
        File.WriteAllText(oldCopy, "legacy bytes");
        var oldState = Path.Combine(legacy.Data, "UiTexts", "state.json");
        File.WriteAllText(oldState, System.Text.Json.JsonSerializer.Serialize(new { Language = "IT", PristineSha256 = "x", PatchedSha256 = "y", Mission = "m", Applied = 1, Untranslated = 0, Rejected = 0, CopyPath = oldCopy }));
        KillMissionCopyChild(legacy, "written:legacy-IT");
        True(new MissionTextService(legacy.Data).Copies(legacy.Script).Single().Current, "Legacy cleanup interrupted a valid new pair");
        Equal("legacy bytes", File.ReadAllText(oldCopy));
        True(File.Exists(oldState), "Legacy cleanup recovery lost its state");
    }
}
