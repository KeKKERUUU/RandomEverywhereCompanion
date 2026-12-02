using RandomEverywhereInstaller.Infrastructure.Paths;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

public sealed partial class InstallerEngine
{
    internal Action<string>? TransactionCheckpoint { get; init; }
    internal Action? MutationGuard { get; init; }
    internal Func<string, Stream> OpenPackageOriginal { get; init; } = File.OpenRead;
    private void CheckMutation() { if (MutationGuard is { } check) check(); else EnsureSimulatorClosed(); }
    private void Available(CancellationToken token, bool missionOnly = false)
    { token.ThrowIfCancellationRequested(); if (missionOnly) MutationGuard?.Invoke(); else CheckMutation(); token.ThrowIfCancellationRequested(); }
    private InstallTransaction NewTransaction(string community, SessionPaths session, CancellationToken token, bool missionOnly = false) =>
        new(community, session.Backup, Log, available: () => Available(token, missionOnly),
            recoverable: missionOnly ? () => MutationGuard?.Invoke() : CheckMutation, dataRoot: DataStorageRoot)
        { Checkpoint = TransactionCheckpoint, OpenOriginal = OpenPackageOriginal, AllowedFile = missionOnly ? IsMissionOnlyFile : null };

    private static bool IsMissionOnlyFile(string key) =>
        key.Equals(AndrewPackageFolder + "/" + AndrewCumulativeRelativePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
        key.Equals(AndrewPackageFolder + "/layout.json", StringComparison.OrdinalIgnoreCase) ||
        key.Equals(AndrewPackageFolder + "/manifest.json", StringComparison.OrdinalIgnoreCase) ||
        key.Equals(H145BasePackageFolder + "/html_ui/HPGH145-System/GeneratedMissionIndex.json", StringComparison.OrdinalIgnoreCase);

    private FileStream BeginOperation(string community, CancellationToken token, bool missionOnly = false)
    {
        Available(token, missionOnly);
        var root = CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(DataStorageRoot), _runtimeDirectoryName);
        Directory.CreateDirectory(root);
        var lease = new FileStream(CompanionStoragePaths.ManagedPath(root, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { RecoverPackagesCore(community); return lease; }
        catch { lease.Dispose(); throw; }
    }

    public int RecoverPendingPackages(string community)
    {
        community = ValidateCommunityPath(community, requireWrite: false);
        var before = PendingBackups(SessionDirectory, community).Count();
        using var lease = BeginOperation(community, CancellationToken.None);
        return before;
    }

    public static bool HasPendingPackageRecovery(string dataRoot, string runtimeName = "RandomAndEverywhereInstaller") =>
        PendingBackups(CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(dataRoot), Path.Combine(runtimeName, "Sessions"))).Any();
    public bool HasPendingTransactions => PendingBackups(SessionDirectory).Any();
    /// <summary>Pending transactions of this Community. A transaction journaled for another Community (a path the user left, or a folder that no longer exists) is kept untouched and does not block this one.</summary>
    public bool HasPendingTransactionsFor(string community) => PendingBackups(SessionDirectory, community).Any();
    public bool HasUnresolvedSessionEvidence => Directory.Exists(SessionDirectory) &&
        Directory.EnumerateDirectories(SessionDirectory).Any(session =>
        {
            var backup = CompanionStoragePaths.ManagedPath(session, "Backup");
            return !File.Exists(Path.Combine(backup, "transaction.json")) || DurableFileJournal.IsPending(backup);
        });

    private static IEnumerable<string> PendingBackups(string sessions, string? community = null)
    {
        CompanionStoragePaths.RejectLinks(sessions);
        if (!Directory.Exists(sessions)) yield break;
        foreach (var session in Directory.EnumerateDirectories(sessions))
        {
            var backup = CompanionStoragePaths.ManagedPath(session, "Backup");
            if (!Directory.Exists(backup) || !Directory.EnumerateFileSystemEntries(backup).Any()) continue;
            if (!DurableFileJournal.IsPending(backup)) continue;
            if (community is not null && CommunityOperationPaths.OwnerOf(backup) is { } owner &&
                !owner.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(community)), StringComparison.OrdinalIgnoreCase)) continue;
            yield return backup;
        }
    }

    private void RecoverPackagesCore(string community)
    {
        foreach (var backup in PendingBackups(SessionDirectory, community).ToArray())
        {
            CheckMutation();
            InstallTransaction.Recover(community, backup, CheckMutation, TransactionCheckpoint, DataStorageRoot);
            Log.Success("INST-RECOVERED", "Interrupted package transaction restored; originals and journal retained.", backup);
        }
    }
}
