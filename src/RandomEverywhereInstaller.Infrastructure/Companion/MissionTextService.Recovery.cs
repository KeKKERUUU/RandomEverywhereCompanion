using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed partial class MissionTextService
{
    internal Action<string>? CopyCheckpoint { get; set; }
    internal Func<string, string?>? IndexRefreshForTest { get; set; }

    private static CopyState WithPendingIndex(CopyState state, string missionFile) => state with
    {
        PendingIndexes = (state.PendingIndexes ?? []).Append(Path.GetFullPath(missionFile)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
    };

    public bool NeedsIndexRefresh(string missionFile)
    {
        using var lease = AcquireCopies();
        RecoverCopies(missionFile);
        return (ReadState().PendingIndexes ?? []).Contains(Path.GetFullPath(missionFile), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Index publication is retryable bookkeeping: acknowledge it only after successful generation.</summary>
    public string? RefreshIndex(string missionFile)
    {
        try
        {
            using var lease = AcquireCopies();
            RecoverCopies(missionFile);
            var pinned = PhysicalScript(missionFile);
            var error = IndexRefreshForTest is { } refresh ? refresh(missionFile) : RefreshMissionIndex(missionFile);
            if (error is not null) return error;
            var state = ReadState();
            if (state.PendingIndexes?.RemoveAll(path => path.Equals(Path.GetFullPath(missionFile), StringComparison.OrdinalIgnoreCase)) > 0)
                RunCopyTransaction(missionFile, pinned, null, (journal, available) => journal.WriteBytes("state", JsonSerializer.SerializeToUtf8Bytes(state), available));
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.Message; }
    }

    private FileStream AcquireCopies()
    {
        CompanionStoragePaths.RejectLinks(_folder);
        Directory.CreateDirectory(_folder);
        return new FileStream(CompanionStoragePaths.ManagedPath(_folder, "copies.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static string PhysicalScript(string missionFile)
    {
        var full = Path.GetFullPath(missionFile);
        if (!Path.GetFileName(full).Equals(ScriptName, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected mission script name.");
        var mission = Directory.GetParent(full)!;
        var hpg = mission.Parent;
        if (hpg?.Name.Equals("hpgmission", StringComparison.OrdinalIgnoreCase) == true && hpg.Parent?.Parent is { } community)
        {
            // Andrew permits the explicitly selected Community root to be a
            // junction. Pin its destination, while nested write targets remain guarded.
            var package = Paths.CommunityPackagePaths.Package(community.FullName, hpg.Parent.Name).PhysicalPath;
            return CompanionStoragePaths.ManagedPath(package, Path.GetRelativePath(hpg.Parent.FullName, full));
        }
        CompanionStoragePaths.RejectLinks(full);
        return full;
    }

    private string RecoveryFolder(string missionFile) => CompanionStoragePaths.ManagedPath(_folder,
        "Recovery/" + MissionTextPatcher.Sha256(Encoding.UTF8.GetBytes(Path.GetFullPath(missionFile).ToUpperInvariant())));

    private string ResolveCopyTarget(string missionFile, string pinned, string key, bool directory)
    {
        VerifyMissionTarget(missionFile, pinned, PhysicalScript(missionFile));
        if (!directory && key == "state") return CompanionStoragePaths.ManagedPath(_folder, "copies.json");
        if (!directory && key == "legacy-state") return CompanionStoragePaths.ManagedPath(_folder, "state.json");
        if (!directory && key == "legacy-english") return pinned;
        if (key.StartsWith("legacy-", StringComparison.Ordinal))
        {
            var code = key[7..];
            _ = CopyPath(pinned, code);
            var mission = Directory.GetParent(pinned)!;
            var folder = CompanionStoragePaths.ManagedPath(mission.Parent!.FullName, code + " " + mission.Name);
            return directory ? folder : CompanionStoragePaths.ManagedPath(folder, ScriptName);
        }
        if (!directory && key.StartsWith("clone-", StringComparison.Ordinal))
        {
            var target = CopyPath(pinned, key[6..]);
            return CompanionStoragePaths.ManagedPath(Path.GetDirectoryName(pinned)!, Path.GetFileName(target));
        }
        throw new IOException("Unknown mission-copy recovery target.");
    }

    private static void VerifyMissionTarget(string missionFile, string previous, string current)
    {
        // The journal owns the full English script. Report the package junction to the user.
        if (string.Equals(previous, current, StringComparison.OrdinalIgnoreCase)) return;
        static DirectoryInfo? PackageOf(string script)
        {
            var hpg = Directory.GetParent(script)?.Parent;
            return hpg is not null && hpg.Name.Equals("hpgmission", StringComparison.OrdinalIgnoreCase) ? hpg.Parent : null;
        }
        if (PackageOf(missionFile) is { } logical && PackageOf(previous) is { } oldRoot && PackageOf(current) is { } newRoot)
            PackagePathException.RequireSameTarget(logical.FullName, oldRoot.FullName, newRoot.FullName);
        PackagePathException.RequireSameTarget(missionFile, previous, current);
    }

    private void RecoverCopies(string missionFile)
    {
        var root = RecoveryFolder(missionFile);
        var all = Path.GetDirectoryName(root)!;
        if (Directory.Exists(all))
        {
            foreach (var other in Directory.EnumerateDirectories(all))
            {
                CompanionStoragePaths.RejectLinks(other);
                if (other.Equals(root, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var operation in Directory.EnumerateDirectories(other))
                {
                    if (Path.GetFileName(operation).StartsWith(".preparing-", StringComparison.Ordinal)) continue;
                    if (DurableFileJournal.IsPending(operation)) throw new IOException("Another mission has pending copy recovery; reopen that mission before changing shared copy state.");
                }
            }
        }
        if (!Directory.Exists(root)) return;
        var pinned = PhysicalScript(missionFile);
        foreach (var operation in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(operation);
            if (name.StartsWith(".preparing-", StringComparison.Ordinal)) continue; // Cannot have activated files; retain it.
            if (!Guid.TryParseExact(name, "N", out _)) throw new IOException("Unknown mission-copy recovery data; retained.");
            CompanionStoragePaths.RejectLinks(operation);
            if (!DurableFileJournal.IsPending(operation)) continue; // A completed backup does not pin future user selections.
            var journal = DurableFileJournal.Open(operation, "MissionTextCopy", pinned,
                (key, directory) => ResolveCopyTarget(missionFile, pinned, key, directory), _folder,
                previous => VerifyMissionTarget(missionFile, previous, pinned));
            if (!journal.Terminal)
            {
                journal.Checkpoint = CopyCheckpoint;
                journal.Restore(() => { _ = ResolveCopyTarget(missionFile, pinned, "state", false); });
            }
        }
    }

    private void ChangeCopy(string missionFile, string pinned, string language, byte[]? content, CopyState state, string? sourceHash)
    {
        var cloneKey = "clone-" + language.ToUpperInvariant();
        RunCopyTransaction(missionFile, pinned, sourceHash, (journal, available) =>
        {
            journal.Capture(cloneKey);
            journal.Capture("state");
            if (content is null) journal.DeleteFile(cloneKey, available);
            else journal.WriteBytes(cloneKey, content, available);
            journal.WriteBytes("state", JsonSerializer.SerializeToUtf8Bytes(state), available);
        });
    }

    private void CompleteLegacyMigration(string missionFile, string pinned, string? removedLanguage = null)
    {
        if (!File.Exists(LegacyStatePath)) return;
        LegacyState? old;
        try { old = JsonSerializer.Deserialize<LegacyState>(File.ReadAllText(LegacyStatePath)); }
        catch (JsonException error) { throw new IOException("Corrupt legacy mission-copy state; retained.", error); }
        if (old is null) throw new IOException("Invalid legacy mission-copy state; retained.");
        if (!string.Equals(old.Language, removedLanguage, StringComparison.OrdinalIgnoreCase) &&
            !ReadState().Copies.Any(copy => copy.Language.Equals(old.Language, StringComparison.OrdinalIgnoreCase) && BelongsTo(copy, missionFile) &&
                File.Exists(copy.Path) && MissionTextPatcher.Sha256(File.ReadAllBytes(copy.Path)) == copy.PatchedSha256)) return;
        string? oldPath = null;
        var key = "legacy-" + old.Language.ToUpperInvariant();
        if (old.CopyPath is not null)
        {
            oldPath = ResolveCopyTarget(missionFile, pinned, key, false);
            var logicalMission = Directory.GetParent(Path.GetFullPath(missionFile))!;
            var expected = Path.Combine(logicalMission.Parent!.FullName, old.Language.ToUpperInvariant() + " " + logicalMission.Name, ScriptName);
            if (!Path.GetFullPath(old.CopyPath).Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFullPath(old.CopyPath).Equals(oldPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Legacy copy is outside its expected mission folder; retained.");
        }
        RunCopyTransaction(missionFile, pinned, null, (journal, available) =>
        {
            journal.Capture("legacy-state");
            if (oldPath is not null && File.Exists(oldPath)) journal.DeleteFile(key, available);
            journal.DeleteFile("legacy-state", available);
        });
        if (oldPath is not null)
        {
            VerifyMissionTarget(missionFile, pinned, PhysicalScript(missionFile));
            var folder = Path.GetDirectoryName(oldPath)!;
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
    }

    private void RunCopyTransaction(string missionFile, string pinned, string? sourceHash, Action<DurableFileJournal, Action> change)
    {
        VerifyMissionTarget(missionFile, pinned, PhysicalScript(missionFile));
        var root = RecoveryFolder(missionFile);
        Directory.CreateDirectory(root);
        var id = Guid.NewGuid().ToString("N");
        var preparing = CompanionStoragePaths.ManagedPath(root, ".preparing-" + id);
        var operation = CompanionStoragePaths.ManagedPath(root, id);
        _ = DurableFileJournal.Create(preparing, "MissionTextCopy", pinned,
            (key, directory) => ResolveCopyTarget(missionFile, pinned, key, directory), _folder);
        Directory.Move(preparing, operation);
        var journal = DurableFileJournal.Open(operation, "MissionTextCopy", pinned,
            (key, directory) => ResolveCopyTarget(missionFile, pinned, key, directory), _folder);
        journal.Checkpoint = CopyCheckpoint;
        void Available()
        {
            _ = ResolveCopyTarget(missionFile, pinned, "state", false);
            if (sourceHash is not null && MissionTextPatcher.Sha256(File.ReadAllBytes(pinned)) != sourceHash)
                throw new IOException("English mission changed while its translation was prepared.");
        }
        try
        {
            change(journal, Available);
            journal.Commit(Available);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Restoration deliberately does not require the old English hash: only the
            // owned clone/state versions are restored, never the updated English file.
            try { journal.Checkpoint = null; journal.Restore(() => { _ = ResolveCopyTarget(missionFile, pinned, "state", false); }); }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            { throw new IOException("Mission-copy restoration remains pending: " + restore.Message, new AggregateException(error, restore)); }
            throw;
        }
        // Originals, terminal journal and log remain as backups. No automatic deletion.
    }
}
