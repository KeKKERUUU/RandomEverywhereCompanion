using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Recovery;
using RandomEverywhereInstaller.Infrastructure.WorldData;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Program.cs: call RunDurableRecoveryTests() in the full suite. Optional focused mode:
    // if (args.Length == 1 && args[0] == "--durable-recovery-tests")
    // { RunDurableRecoveryTests(); return ReportTestResults(); }
    // Child dispatch must precede all test registrations:
    // if (args.Length == 4 && args[0] == "--durable-recovery-crash-fixture")
    //     return DurableRecoveryCrashChild(args[1], args[2], args[3]);
    private static void RunDurableRecoveryTests()
    {
        Run("Durable journal restores every write boundary and preserves committed data", DurableJournalWriteBoundaries);
        Run("Durable journal survives process death during writes, commit and recovery", DurableJournalProcessDeath);
        Run("Durable journal rejects corrupt originals and log without losing evidence", DurableJournalCorruptEvidence);
        Run("Durable journal preserves external modifications and retries locked targets", DurableJournalConflictsAndLocks);
        Run("Durable journal obeys cancellation and rechecks availability before mutation", DurableJournalAvailability);
        Run("Durable journal recovers repeated-write intentions without losing the first original", DurableJournalRepeatedWriteRecovery);
        Run("World recovery restores databases, metadata and state at every boundary", WorldRecoveryWriteBoundaries);
        Run("World recovery survives process death before and after durable commit", WorldRecoveryProcessDeath);
        Run("World recovery resumes a process-killed partial rollback idempotently", WorldRecoveryInterruptedRollback);
        Run("World cancellation restores originals at database metadata and state boundaries", WorldRecoveryCancellationBoundaries);
        Run("World recovery waits for MSFS and blocks new database mutations", WorldRecoverySimulatorBoundaries);
        Run("World recovery stops when MSFS starts during restoration and retries safely", WorldRecoverySimulatorDuringRestore);
        Run("World recovery retains conflicts locks and corrupt originals for retry", WorldRecoveryConflictsLocksAndCorruption);
        Run("World recovery rejects corrupt logs and wrong Community without writes", WorldRecoveryScopeAndLogGuards);
        Run("World terminal journals permit Community changes but unknown recovery remains visible", WorldRecoveryTerminalAndUnknownScopes);
        RunWindows("Package merge and replacement recover after process death at every mutation class", PackageRecoveryProcessDeath);
        RunWindows("Installer cumulative metadata and index updates survive process death", PackageEngineRecoveryProcessDeath);
        RunWindows("Package recovery resumes killed rollback and preserves new user files", PackageRecoveryInterruptedRestore);
        RunWindows("Package recovery blocks running simulator conflicts locks and corrupt originals", PackageRecoveryGuards);
        RunWindows("Engine receipts and overrides recover atomically with package files", PackageEngineStateRecovery);
        RunWindows("Engine restores or blocks pending operations before the next patch", PackageEngineRecoversBeforeNextPatch);
        RunWindows("Package recovery rejects a different Community or data-root owner", PackageRecoveryOwnerGuards);
        RunWindows("A pending session of another Community does not block this one", ForeignCommunitySessionDoesNotBlock);
    }

    private sealed record RecoveryOriginal(byte[] Bytes, DateTime Stamp);

    private static Dictionary<string, RecoveryOriginal> RecoverySnapshot(string root)
        => Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), path => new RecoveryOriginal(File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path)), StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);

    private static void AssertRecoverySnapshot(string root, Dictionary<string, RecoveryOriginal> expected)
    {
        var actual = RecoverySnapshot(root);
        Equal(expected.Count, actual.Count);
        foreach (var (key, before) in expected)
        {
            True(actual.TryGetValue(key, out var after), "Recovery lost original file " + key);
            True(before.Bytes.AsSpan().SequenceEqual(after!.Bytes), "Recovery changed bytes for " + key);
            Equal(before.Stamp, after.Stamp);
        }
    }

    private static void RecoveryFailure(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or AggregateException)
        { return; }
        throw new InvalidOperationException("The injected recovery failure was accepted.");
    }

    private sealed class JournalRecoveryFixture : IDisposable
    {
        internal string Root { get; }
        internal string Owner => Path.Combine(Root, "owner");
        internal string Journal => Path.Combine(Root, "journal");
        internal Dictionary<string, RecoveryOriginal> Originals { get; }
        private readonly bool _ownsRoot;

        internal JournalRecoveryFixture(string? existing = null)
        {
            Root = existing ?? CreateTemporaryDirectory(); _ownsRoot = existing is null;
            if (_ownsRoot)
            {
                Directory.CreateDirectory(Owner);
                File.WriteAllText(Path.Combine(Owner, "existing.txt"), "original bytes");
                File.WriteAllText(Path.Combine(Owner, "deleted.txt"), "original deleted bytes");
                File.WriteAllText(Path.Combine(Owner, "unrelated.txt"), "user-owned data");
                foreach (var file in Directory.EnumerateFiles(Owner))
                    File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            }
            Originals = RecoverySnapshot(Owner);
        }

        internal string Resolve(string key, bool directory)
            => DurableFileJournal.Scoped(Owner, Path.Combine(Owner, key.Replace('/', Path.DirectorySeparatorChar)));
        internal DurableFileJournal Create() => DurableFileJournal.Create(Journal, "RecoveryFixture", Owner, Resolve);
        internal DurableFileJournal Open() => DurableFileJournal.Open(Journal, "RecoveryFixture", Owner, Resolve);
        internal static void Apply(DurableFileJournal journal, Action? available = null)
        {
            available ??= static () => { };
            journal.WriteBytes("existing.txt", "replacement one"u8.ToArray(), available);
            journal.WriteBytes("nested/new.txt", "new data"u8.ToArray(), available);
            journal.DeleteFile("deleted.txt", available);
            journal.WriteBytes("existing.txt", "replacement two"u8.ToArray(), available);
            journal.Commit(available);
        }
        internal void AssertOriginals()
        {
            AssertRecoverySnapshot(Owner, Originals);
            False(Directory.Exists(Path.Combine(Owner, "nested")), "Recovery retained an owned empty directory.");
        }
        internal void AssertCommitted()
        {
            Equal("replacement two", File.ReadAllText(Path.Combine(Owner, "existing.txt")));
            Equal("new data", File.ReadAllText(Path.Combine(Owner, "nested", "new.txt")));
            False(File.Exists(Path.Combine(Owner, "deleted.txt")), "Committed deletion was undone.");
            Equal("user-owned data", File.ReadAllText(Path.Combine(Owner, "unrelated.txt")));
        }
        public void Dispose() { if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private static string[] JournalRecoveryCheckpoints =>
    [
        "prepared:existing.txt", "intent:existing.txt", "before-write:existing.txt", "written:existing.txt",
        "intent:nested/new.txt", "before-write:nested/new.txt", "written:nested/new.txt",
        "intent:deleted.txt", "written:deleted.txt", "before-commit", "committed"
    ];

    private static void DurableJournalWriteBoundaries()
    {
        foreach (var boundary in JournalRecoveryCheckpoints)
        {
            using var fixture = new JournalRecoveryFixture(); var journal = fixture.Create(); var reached = false;
            journal.Checkpoint = point => { if (point == boundary) { reached = true; throw new IOException("Injected " + point); } };
            RecoveryFailure(() => JournalRecoveryFixture.Apply(journal));
            True(reached, "Did not exercise " + boundary);
            var reopened = fixture.Open(); reopened.Restore(static () => { });
            if (boundary == "committed") fixture.AssertCommitted(); else fixture.AssertOriginals();
            var terminal = RecoverySnapshot(fixture.Owner);
            fixture.Open().Restore(static () => throw new IOException("Terminal restore must do no work."));
            AssertRecoverySnapshot(fixture.Owner, terminal);
            False(DurableFileJournal.IsPending(fixture.Journal), "Completed recovery still blocks new work.");
            True(File.Exists(Path.Combine(fixture.Journal, "transaction.json")) && File.Exists(Path.Combine(fixture.Journal, "operations.jsonl")), "Terminal recovery discarded its evidence.");
            True(Directory.EnumerateFiles(Path.Combine(fixture.Journal, "originals")).Any(), "Recovery discarded originals.");
        }
    }

    private static void DurableJournalProcessDeath()
    {
        foreach (var boundary in JournalRecoveryCheckpoints)
        {
            using var fixture = new JournalRecoveryFixture();
            KillRecoveryChild(fixture.Root, "journal", boundary);
            Equal(boundary != "committed", DurableFileJournal.IsPending(fixture.Journal));
            fixture.Open().Restore(static () => { });
            if (boundary == "committed") fixture.AssertCommitted(); else fixture.AssertOriginals();
            fixture.Open().Restore(static () => { });
        }
        using var interrupted = new JournalRecoveryFixture();
        KillRecoveryChild(interrupted.Root, "journal", "before-commit");
        KillRecoveryChild(interrupted.Root, "journal-restore", "restored:deleted.txt");
        True(DurableFileJournal.IsPending(interrupted.Journal), "Process-killed recovery lost its active state.");
        interrupted.Open().Restore(static () => { }); interrupted.AssertOriginals();
        interrupted.Open().Restore(static () => { }); interrupted.AssertOriginals();
    }

    private static void DurableJournalCorruptEvidence()
    {
        foreach (var damage in new[] { "original", "log", "partial-log", "header" })
        {
            using var fixture = new JournalRecoveryFixture(); var journal = fixture.Create();
            journal.WriteBytes("existing.txt", "replacement one"u8.ToArray(), static () => { });
            var path = damage == "original" ? Directory.EnumerateFiles(Path.Combine(fixture.Journal, "originals")).Single()
                : Path.Combine(fixture.Journal, damage == "header" ? "transaction.json" : "operations.jsonl");
            var good = File.ReadAllBytes(path); var before = RecoverySnapshot(fixture.Owner);
            if (damage == "partial-log") File.AppendAllText(path, "{\"Op\":");
            else File.WriteAllText(path, damage == "log" ? "{not-json}\n" : "corrupt evidence");
            var corrupt = File.ReadAllBytes(path);
            RecoveryFailure(() => fixture.Open().Restore(static () => { }));
            AssertRecoverySnapshot(fixture.Owner, before);
            True(corrupt.AsSpan().SequenceEqual(File.ReadAllBytes(path)), "Failure destroyed evidence: " + damage);
            File.WriteAllBytes(path, good);
            fixture.Open().Restore(static () => { }); fixture.AssertOriginals();
        }
    }

    private static void DurableJournalConflictsAndLocks()
    {
        using var fixture = new JournalRecoveryFixture(); var journal = fixture.Create();
        journal.WriteBytes("existing.txt", "replacement one"u8.ToArray(), static () => { });
        journal.WriteBytes("nested/new.txt", "new data"u8.ToArray(), static () => { });
        var target = Path.Combine(fixture.Owner, "existing.txt");
        File.WriteAllText(target, "external edit"); var conflict = RecoverySnapshot(fixture.Owner);
        RecoveryFailure(() => fixture.Open().Restore(static () => { }));
        AssertRecoverySnapshot(fixture.Owner, conflict);
        True(DurableFileJournal.IsPending(fixture.Journal), "External edits were silently accepted as restored.");
        File.WriteAllText(target, "replacement one");
        var beforeLock = RecoverySnapshot(fixture.Owner);
        using (var held = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            RecoveryFailure(() => fixture.Open().Restore(static () => { }));
        AssertRecoverySnapshot(fixture.Owner, beforeLock);
        fixture.Open().Restore(static () => { }); fixture.AssertOriginals();
    }

    private static void DurableJournalAvailability()
    {
        using (var fixture = new JournalRecoveryFixture())
        using (var cancellation = new CancellationTokenSource())
        {
            var journal = fixture.Create();
            journal.Checkpoint = point => { if (point == "before-write:existing.txt") cancellation.Cancel(); };
            RecoveryFailure(() => journal.WriteBytes("existing.txt", "replacement one"u8.ToArray(), cancellation.Token.ThrowIfCancellationRequested));
            Equal("original bytes", File.ReadAllText(Path.Combine(fixture.Owner, "existing.txt")));
            fixture.Open().Restore(static () => { }); fixture.AssertOriginals();
        }
        using var interrupted = new JournalRecoveryFixture(); var pending = interrupted.Create();
        pending.WriteBytes("existing.txt", "replacement one"u8.ToArray(), static () => { });
        var available = true;
        pending.Checkpoint = point => { if (point == "before-restore:existing.txt") available = false; };
        RecoveryFailure(() => pending.Restore(() => { if (!available) throw new IOException("Simulator started."); }));
        Equal("replacement one", File.ReadAllText(Path.Combine(interrupted.Owner, "existing.txt")));
        True(DurableFileJournal.IsPending(interrupted.Journal), "Unavailable recovery was marked terminal.");
        interrupted.Open().Restore(static () => { }); interrupted.AssertOriginals();
    }

    private static void DurableJournalRepeatedWriteRecovery()
    {
        foreach (var boundary in new[] { "intent:existing.txt", "before-write:existing.txt", "written:existing.txt" })
        {
            using var fixture = new JournalRecoveryFixture(); var journal = fixture.Create();
            journal.WriteBytes("existing.txt", "replacement one"u8.ToArray(), static () => { }); var reached = false;
            journal.Checkpoint = point => { if (point == boundary) { reached = true; throw new IOException("Interrupted second rewrite."); } };
            RecoveryFailure(() => journal.WriteBytes("existing.txt", "replacement two"u8.ToArray(), static () => { }));
            True(reached, "Repeated-write boundary was not reached: " + boundary);
            fixture.Open().Restore(static () => { }); fixture.AssertOriginals();
            Equal(1, Directory.EnumerateFiles(Path.Combine(fixture.Journal, "originals")).Count());
        }
    }

    private const string RecoveryDatabaseKey = "community/hpg-airbus-h145/html_ui/HPGH145-System/db/airport.json";
    private const string RecoverySecondDatabaseKey = "community/hpg-airbus-h145-ap/html_ui/HPGH145-System/db/apron.json";
    private const string RecoveryLayoutKey = "community/hpg-airbus-h145/layout.json";
    private const string RecoveryManifestKey = "community/hpg-airbus-h145/manifest.json";
    private const string RecoveryStateKey = "data/database-state.json";

    private sealed class WorldRecoveryFixture : IDisposable
    {
        internal string Root { get; }
        internal string Community => Path.Combine(Root, "Community");
        internal string Storage => Path.Combine(Root, "storage");
        internal string State => Path.Combine(Storage, "database-state.json");
        internal string Database => Path.Combine(Community, RecoveryDatabaseKey["community/".Length..].Replace('/', Path.DirectorySeparatorChar));
        internal readonly Dictionary<string, RecoveryOriginal> Originals;
        internal readonly RecoveryOriginal? OriginalState;
        internal readonly WorldDataService Service;
        internal readonly WorldDatabasePlan? Plan;
        internal Action<string>? Checkpoint;
        internal bool Running;
        private readonly bool _ownsRoot;

        internal WorldRecoveryFixture(string? existing = null, bool existingState = true)
        {
            Root = existing ?? CreateTemporaryDirectory(); _ownsRoot = existing is null;
            if (_ownsRoot)
            {
                Directory.CreateDirectory(Storage);
                foreach (var (package, kind, content) in new[]
                {
                    ("hpg-airbus-h145", "airport", "[[46.9,7.5,\"Old Airport\",\"OLD\",\"OD\"]]"),
                    ("hpg-airbus-h145-ap", "apron", "[[46,7,\"Old Apron\"]]")
                })
                {
                    var directory = Path.Combine(Community, package); var db = Path.Combine(directory, "html_ui", "HPGH145-System", "db");
                    Directory.CreateDirectory(db); File.WriteAllText(Path.Combine(db, kind + ".json"), content);
                    File.WriteAllText(Path.Combine(directory, "layout.json"), "{\"content\":[]}");
                    File.WriteAllText(Path.Combine(directory, "manifest.json"), "{\"total_package_size\":\"0\",\"custom\":\"preserve\"}");
                    File.WriteAllText(Path.Combine(directory, "user-note.txt"), "unrelated user content");
                }
                if (existingState) File.WriteAllText(State, "{ }");
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 2, 3, 4, 8, DateTimeKind.Utc));
            }
            Originals = RecoverySnapshot(Community);
            OriginalState = File.Exists(State) ? new(File.ReadAllBytes(State), File.GetLastWriteTimeUtc(State)) : null;
            Service = new(Storage, ensureClosed: () => { if (Running) throw new IOException("MSFS running in isolated fixture."); })
            { TransactionCheckpoint = point => Checkpoint?.Invoke(point) };
            if (_ownsRoot)
            {
                Service.SaveAsync(new("airport", false, "[47.2,8.3,\"New Airport\",\"NEW\",\"NW\"]", "New Airport")).GetAwaiter().GetResult();
                Service.SaveAsync(new("apron", false, "[47,8,\"New Apron\"]", "New Apron")).GetAwaiter().GetResult();
                Plan = Service.Plan(Community, false); Equal(2, Plan.Changes.Count);
            }
        }

        internal void Apply(CancellationToken token = default)
            => Service.ApplyAsync(Plan ?? Service.Plan(Community, false), token).GetAwaiter().GetResult();
        internal WorldDataService Restart() => new(Storage, ensureClosed: () => { if (Running) throw new IOException("MSFS running in isolated fixture."); });
        internal string Journal => Directory.EnumerateDirectories(Path.Combine(Storage, "recovery")).Single();
        internal void AssertOriginals()
        {
            AssertRecoverySnapshot(Community, Originals);
            if (OriginalState is null) False(File.Exists(State), "Recovery left a newly-created state file.");
            else
            {
                True(File.Exists(State) && OriginalState.Bytes.AsSpan().SequenceEqual(File.ReadAllBytes(State)), "Recovery did not restore database state bytes.");
                Equal(OriginalState.Stamp, File.GetLastWriteTimeUtc(State));
            }
        }
        internal void LeavePending(string boundary = "written:" + RecoveryDatabaseKey)
        {
            var reached = false;
            Checkpoint = point => { if (point == boundary) { reached = true; Running = true; } };
            RecoveryFailure(() => Apply());
            True(reached, "Pending fixture did not reach " + boundary);
            True(WorldDataService.HasPendingRecovery(Storage), "Failure retained no pending journal.");
            Checkpoint = null; Running = false;
        }
        public void Dispose() { if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private static string[] WorldRecoveryCheckpoints =>
    [
        "prepared:" + RecoveryDatabaseKey, "intent:" + RecoveryDatabaseKey,
        "before-write:" + RecoveryDatabaseKey, "written:" + RecoveryDatabaseKey,
        "written:" + RecoverySecondDatabaseKey, "before-write:" + RecoveryLayoutKey,
        "written:" + RecoveryLayoutKey, "before-write:" + RecoveryManifestKey,
        "written:" + RecoveryManifestKey, "before-write:" + RecoveryStateKey,
        "written:" + RecoveryStateKey, "before-commit", "committed"
    ];

    private static void WorldRecoveryWriteBoundaries()
    {
        foreach (var existingState in new[] { false, true })
        foreach (var boundary in WorldRecoveryCheckpoints)
        {
            using var fixture = new WorldRecoveryFixture(existingState: existingState); var reached = false;
            fixture.Checkpoint = point => { if (point == boundary) { reached = true; throw new IOException("Injected " + point); } };
            RecoveryFailure(() => fixture.Apply()); True(reached, "World write boundary was not reached: " + boundary);
            fixture.Checkpoint = null;
            False(WorldDataService.HasPendingRecovery(fixture.Storage), "Automatic rollback/commit remains pending.");
            Equal(0, fixture.Restart().RecoverPending(fixture.Community));
            if (boundary != "committed") fixture.AssertOriginals();
            else
            {
                True(File.ReadAllText(fixture.Database).Contains("New Airport", StringComparison.Ordinal), "Post-commit failure rolled back database.");
                Equal(fixture.Plan!.StateJson, File.ReadAllText(fixture.State));
            }
        }
    }

    private static void WorldRecoveryProcessDeath()
    {
        foreach (var boundary in WorldRecoveryCheckpoints)
        {
            using var fixture = new WorldRecoveryFixture();
            KillRecoveryChild(fixture.Root, "world", boundary);
            Equal(boundary != "committed", WorldDataService.HasPendingRecovery(fixture.Storage));
            var before = RecoverySnapshot(fixture.Community); var state = File.Exists(fixture.State) ? File.ReadAllBytes(fixture.State) : null;
            Equal(boundary == "committed" ? 0 : 1, fixture.Restart().RecoverPending(fixture.Community));
            if (boundary == "committed")
            {
                AssertRecoverySnapshot(fixture.Community, before);
                True(state!.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.State)), "Committed state was reverted after process death.");
                True(File.ReadAllText(fixture.Database).Contains("New Airport", StringComparison.Ordinal), "Child did not commit new database.");
            }
            else fixture.AssertOriginals();
            Equal(0, fixture.Restart().RecoverPending(fixture.Community));
            False(WorldDataService.HasPendingRecovery(fixture.Storage), "Restart recovery did not become terminal.");
        }
    }

    private static void WorldRecoveryInterruptedRollback()
    {
        foreach (var boundary in new[] { "restored:" + RecoveryStateKey, "restored:" + RecoveryLayoutKey, "restored:" + RecoverySecondDatabaseKey, "restored" })
        {
            using var fixture = new WorldRecoveryFixture();
            KillRecoveryChild(fixture.Root, "world", "before-commit");
            KillRecoveryChild(fixture.Root, "world-restore", boundary);
            Equal(boundary == "restored" ? 0 : 1, fixture.Restart().RecoverPending(fixture.Community));
            fixture.AssertOriginals(); Equal(0, fixture.Restart().RecoverPending(fixture.Community));
        }
    }

    private static void WorldRecoveryCancellationBoundaries()
    {
        foreach (var boundary in WorldRecoveryCheckpoints.Where(point => !point.StartsWith("prepared:", StringComparison.Ordinal) && point != "committed"))
        {
            using var fixture = new WorldRecoveryFixture(); using var cancel = new CancellationTokenSource(); var reached = false;
            fixture.Checkpoint = point => { if (point == boundary) { reached = true; cancel.Cancel(); } };
            RecoveryFailure(() => fixture.Apply(cancel.Token));
            True(reached, "Cancellation boundary was not reached: " + boundary);
            fixture.AssertOriginals(); False(WorldDataService.HasPendingRecovery(fixture.Storage), "Cancelled operation did not restore.");
            Equal(0, fixture.Restart().RecoverPending(fixture.Community));
        }
        using var preCancelled = new WorldRecoveryFixture();
        RecoveryFailure(() => preCancelled.Apply(new CancellationToken(true))); preCancelled.AssertOriginals();
        False(Directory.Exists(Path.Combine(preCancelled.Storage, "recovery")), "Pre-cancelled work created a recovery operation.");
    }

    private static void WorldRecoverySimulatorBoundaries()
    {
        foreach (var boundary in WorldRecoveryCheckpoints.Where(point => point != "committed"))
        {
            using var fixture = new WorldRecoveryFixture(); fixture.LeavePending(boundary);
            var before = RecoverySnapshot(fixture.Community); var state = File.ReadAllBytes(fixture.State);
            fixture.Running = true;
            RecoveryFailure(() => fixture.Restart().RecoverPending(fixture.Community));
            RecoveryFailure(() => fixture.Service.Plan(fixture.Community, false));
            RecoveryFailure(() => fixture.Apply());
            AssertRecoverySnapshot(fixture.Community, before);
            True(state.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.State)), "Running simulator did not block state mutation.");
            fixture.Running = false;
            Equal(1, fixture.Restart().RecoverPending(fixture.Community)); fixture.AssertOriginals();
            Equal(0, fixture.Restart().RecoverPending(fixture.Community));
        }
    }

    private static void WorldRecoverySimulatorDuringRestore()
    {
        using var fixture = new WorldRecoveryFixture(); fixture.LeavePending("before-commit");
        var state = File.ReadAllBytes(fixture.State); var reached = false;
        fixture.Checkpoint = point =>
        {
            if (point == "before-restore:" + RecoveryStateKey) { reached = true; fixture.Running = true; }
        };
        RecoveryFailure(() => fixture.Service.RecoverPending(fixture.Community));
        True(reached, "Recovery availability race was not exercised.");
        True(state.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.State)), "Recovery wrote after MSFS became active.");
        True(WorldDataService.HasPendingRecovery(fixture.Storage), "Interrupted recovery was marked terminal.");
        fixture.Running = false; fixture.Checkpoint = null;
        Equal(1, fixture.Restart().RecoverPending(fixture.Community)); fixture.AssertOriginals();
    }

    private static void WorldRecoveryConflictsLocksAndCorruption()
    {
        foreach (var problem in new[] { "external", "locked", "original" })
        {
            using var fixture = new WorldRecoveryFixture(); fixture.LeavePending("before-commit");
            var installed = File.ReadAllBytes(fixture.Database); byte[]? original = null; string? backup = null;
            if (problem == "external") File.WriteAllText(fixture.Database, "external database update");
            if (problem == "original")
            {
                backup = Directory.EnumerateFiles(Path.Combine(fixture.Journal, "originals")).First();
                original = File.ReadAllBytes(backup); File.WriteAllText(backup, "damaged original");
            }
            var before = RecoverySnapshot(fixture.Community); var state = File.ReadAllBytes(fixture.State);
            using (var held = problem == "locked" ? new FileStream(fixture.Database, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                RecoveryFailure(() => fixture.Restart().RecoverPending(fixture.Community));
            AssertRecoverySnapshot(fixture.Community, before);
            True(state.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.State)), "Failed recovery modified state before validating all evidence.");
            True(WorldDataService.HasPendingRecovery(fixture.Storage), "Failed recovery lost its journal.");
            if (problem == "external")
            {
                RecoveryFailure(() => fixture.Service.Plan(fixture.Community, false));
                Equal("external database update", File.ReadAllText(fixture.Database));
                File.WriteAllBytes(fixture.Database, installed);
            }
            if (backup is not null) File.WriteAllBytes(backup, original!);
            Equal(1, fixture.Restart().RecoverPending(fixture.Community)); fixture.AssertOriginals();
            Equal(0, fixture.Restart().RecoverPending(fixture.Community));
        }
    }

    private static void WorldRecoveryScopeAndLogGuards()
    {
        using var fixture = new WorldRecoveryFixture(); fixture.LeavePending("before-commit");
        var wrongCommunity = Path.Combine(fixture.Root, "another-community"); Directory.CreateDirectory(wrongCommunity);
        File.WriteAllText(Path.Combine(wrongCommunity, "user.txt"), "leave alone");
        var before = RecoverySnapshot(fixture.Community); var state = File.ReadAllBytes(fixture.State);
        RecoveryFailure(() => fixture.Restart().RecoverPending(wrongCommunity));
        Equal("leave alone", File.ReadAllText(Path.Combine(wrongCommunity, "user.txt")));
        AssertRecoverySnapshot(fixture.Community, before);
        var log = Path.Combine(fixture.Journal, "operations.jsonl"); var good = File.ReadAllBytes(log);
        File.AppendAllText(log, "{\"Op\":\"Intent\"");
        RecoveryFailure(() => fixture.Service.Plan(fixture.Community, false));
        RecoveryFailure(() => fixture.Apply());
        AssertRecoverySnapshot(fixture.Community, before);
        True(state.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.State)), "Corrupt recovery changed state.");
        File.WriteAllBytes(log, good);
        // Planning is itself a restart entry point; it must recover before presenting fresh mutations.
        Equal(2, fixture.Restart().Plan(fixture.Community, false).Changes.Count);
        fixture.AssertOriginals(); False(WorldDataService.HasPendingRecovery(fixture.Storage), "Planning did not complete pending recovery.");
    }

    private static void WorldRecoveryTerminalAndUnknownScopes()
    {
        using (var fixture = new WorldRecoveryFixture())
        {
            fixture.Apply(); var committed = RecoverySnapshot(fixture.Community);
            var different = Path.Combine(fixture.Root, "different-community");
            foreach (var (path, original) in fixture.Originals)
            {
                var destination = Path.Combine(different, path); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, original.Bytes);
            }
            var service = fixture.Restart(); var plan = service.Plan(different, false);
            Equal(2, plan.Changes.Count);
            service.ApplyAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
            AssertRecoverySnapshot(fixture.Community, committed);
            Equal(0, service.RecoverPending(fixture.Community));
            Equal(0, service.RecoverPending(different));
            False(WorldDataService.HasPendingRecovery(fixture.Storage), "Terminal journals from another Community block later use.");
        }
        using var unknown = new WorldRecoveryFixture();
        var evidence = Path.Combine(unknown.Storage, "recovery", "unrecognized-operation"); Directory.CreateDirectory(evidence);
        File.WriteAllText(Path.Combine(evidence, "retained.txt"), "unknown recovery evidence");
        True(WorldDataService.HasPendingRecovery(unknown.Storage), "Unknown recovery directory is hidden from lifecycle guards.");
        RecoveryFailure(() => unknown.Service.Plan(unknown.Community, false));
        unknown.AssertOriginals();
        Equal("unknown recovery evidence", File.ReadAllText(Path.Combine(evidence, "retained.txt")));
    }

    private const string RecoveryMissionPackage = "hpg-airbus-h145-z-andrew-mission-pack";
    private const string RecoveryMissionKey = RecoveryMissionPackage + "/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json";
    private const string RecoveryIndexKey = "hpg-airbus-h145/html_ui/HPGH145-System/GeneratedMissionIndex.json";

    private sealed class PackageRecoveryFixture : IDisposable
    {
        internal string Root { get; }
        internal string Community => Path.Combine(Root, "Community");
        internal string Data => Path.Combine(Root, "data");
        internal string Stage => Path.Combine(Root, "stage");
        internal string Update => Path.Combine(Root, "everywhere_all.json");
        internal string StableArchive => Path.Combine(Root, "andrew-stable.zip");
        internal string Integrity => Path.Combine(Data, "PackageIntegrity");
        internal string IntegrityKey(bool receipts) => "@state/PackageIntegrity/" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Community).ToUpperInvariant()))) + (receipts ? ".receipts.json" : ".json");
        internal string Backup => Path.Combine(Data, "RandomAndEverywhereInstaller", "Sessions", "isolated-recovery", "Backup");
        internal Dictionary<string, RecoveryOriginal> Originals { get; }
        internal Dictionary<string, RecoveryOriginal> OriginalIntegrity { get; }
        internal Action<string>? Checkpoint;
        internal bool Running;
        private readonly bool _ownsRoot;

        internal PackageRecoveryFixture(string? existing = null, bool existingIntegrity = false)
        {
            Root = existing ?? CreateTemporaryDirectory(); _ownsRoot = existing is null;
            if (_ownsRoot)
            {
                var package = Path.Combine(Community, RecoveryMissionPackage);
                Directory.CreateDirectory(Path.GetDirectoryName(PathFor(RecoveryMissionKey))!);
                Directory.CreateDirectory(Path.GetDirectoryName(PathFor(RecoveryIndexKey))!);
                Directory.CreateDirectory(Path.Combine(Community, "hpg-airbus-h145-ap"));
                File.WriteAllText(PathFor("hpg-airbus-h145/Version_500.txt"), "");
                File.WriteAllText(PathFor(RecoveryIndexKey), "{\"oldIndex\":true}");
                File.WriteAllText(Path.Combine(package, "existing.txt"), "original package data");
                File.WriteAllText(Path.Combine(package, "obsolete.txt"), "original obsolete data");
                File.WriteAllText(Path.Combine(package, "manifest.json"), "{\"package_version\":\"1.0\",\"total_package_size\":\"0\"}");
                File.WriteAllText(Path.Combine(package, "layout.json"), "{\"content\":[]}");
                File.WriteAllText(PathFor(RecoveryMissionKey), MissionJson("1.0"));
                File.WriteAllText(Update, MissionJson("2.0"));
                Directory.CreateDirectory(Path.Combine(Stage, "hpgmission", "RANDOM AND EVERYWHERE"));
                File.WriteAllText(Path.Combine(Stage, "existing.txt"), "updated package data");
                File.WriteAllText(Path.Combine(Stage, "new.txt"), "new package data");
                File.Copy(Path.Combine(package, "manifest.json"), Path.Combine(Stage, "manifest.json"));
                File.Copy(Path.Combine(package, "layout.json"), Path.Combine(Stage, "layout.json"));
                File.Copy(Update, Path.Combine(Stage, "hpgmission", "RANDOM AND EVERYWHERE", "everywhere_all.json"));
                using (var archive = ZipFile.Open(StableArchive, ZipArchiveMode.Create))
                    foreach (var path in Directory.EnumerateFiles(Stage, "*", SearchOption.AllDirectories))
                        archive.CreateEntryFromFile(path, RecoveryMissionPackage + "/" + Path.GetRelativePath(Stage, path).Replace('\\', '/'));
                foreach (var file in Directory.EnumerateFiles(Community, "*", SearchOption.AllDirectories))
                    File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 2, 3, 4, 10, DateTimeKind.Utc));
                if (existingIntegrity)
                {
                    var obsoleteMapping = Path.Combine(package, "old-sounds", "sound.xml");
                    Directory.CreateDirectory(Path.GetDirectoryName(obsoleteMapping)!); File.WriteAllText(obsoleteMapping, "<SoundList/>");
                    PackageInstallReceipts.Record(Data, Community, "ANDREW_MISSION_PACK", PackageFileInventory.HashTree(RecoveryMissionPackage, package));
                    PackageIntegrityOverrides.Record(Data, Community, [PathFor(RecoveryMissionKey), Path.Combine(package, "layout.json"), Path.Combine(package, "manifest.json"), obsoleteMapping]);
                    foreach (var file in Directory.EnumerateFiles(Integrity))
                        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 2, 3, 4, 12, DateTimeKind.Utc));
                }
            }
            Originals = RecoverySnapshot(Community);
            OriginalIntegrity = RecoverySnapshot(Integrity);
        }

        private static string MissionJson(string version) => $$$"""
            {"macros":{"version check":[
              {"set":{"local":"MISSION_VERSION"},"value":"0.99634"},
              {"set":{"local":"DEV_VERSION"},"value":"{{{version}}}"},
              {"set":{"local":"DEV_TYPE"},"value":"(BETA)"},
              {"set":{"local":"MINIMUM_VERSION"},"value":479}
            ]}}
            """;
        internal string PathFor(string key) => Path.Combine(Community, key.Replace('/', Path.DirectorySeparatorChar));
        private void Available() { if (Running) throw new IOException("MSFS running in package fixture."); }
        internal InstallerEngine Engine() => new()
        {
            DataStorageRoot = Data, MutationGuard = Available,
            TransactionCheckpoint = point => Checkpoint?.Invoke(point)
        };
        internal void ApplyTransaction(bool replacement)
        {
            var transaction = new InstallTransaction(Community, Backup, new InstallerLog("RecoveryFixture"), available: Available, recoverable: Available, dataRoot: Data)
            { Checkpoint = point => Checkpoint?.Invoke(point) };
            if (replacement) transaction.ReplacePackage(Stage, RecoveryMissionPackage);
            else transaction.MergePackage(Stage, RecoveryMissionPackage);
            var layout = PathFor(RecoveryMissionPackage + "/layout.json");
            var metadata = InstallerEngine.GenerateLayoutMetadata(layout);
            transaction.WriteBytes(layout, metadata.Layout);
            transaction.WriteBytes(PathFor(RecoveryMissionPackage + "/manifest.json"), metadata.Manifest!);
            MissionIndexGenerator.Generate(Community, CancellationToken.None, activate: transaction.WriteFile, stagingDirectory: transaction.StagingDirectory);
            transaction.Commit();
        }
        internal void ApplyEngine(bool stable = false)
        {
            using var engine = Engine();
            var inspected = engine.InspectAndrewUpdate(stable ? StableArchive : Update);
            var result = engine.InstallAndrewUpdateAsync(new(Community, inspected), new SilentRecoveryProgress(), CancellationToken.None).GetAwaiter().GetResult();
            True(result.Success, "Fixture engine update did not succeed.");
        }
        internal void AssertOriginals()
        {
            AssertRecoverySnapshot(Community, Originals);
            AssertRecoverySnapshot(Integrity, OriginalIntegrity);
        }
        public void Dispose() { if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private sealed class SilentRecoveryProgress : IProgress<InstallerProgress>
    { public void Report(InstallerProgress value) { } }

    private static void PackageRecoveryProcessDeath()
    {
        foreach (var mode in new[] { "package-merge", "package-replace" })
        foreach (var boundary in new[]
        {
            "before-write:" + RecoveryMissionPackage + "/existing.txt", "written:" + RecoveryMissionPackage + "/existing.txt",
            "written:" + RecoveryMissionPackage + "/new.txt", "written:" + RecoveryMissionPackage + "/layout.json",
            "written:" + RecoveryMissionPackage + "/manifest.json", "written:" + RecoveryIndexKey, "before-commit", "committed"
        }.Concat(mode == "package-replace" ? ["written:" + RecoveryMissionPackage + "/obsolete.txt"] : Array.Empty<string>()))
        {
            using var fixture = new PackageRecoveryFixture();
            KillRecoveryChild(fixture.Root, mode, boundary);
            Equal(boundary != "committed", InstallerEngine.HasPendingPackageRecovery(fixture.Data));
            var applied = RecoverySnapshot(fixture.Community);
            using var restarted = fixture.Engine();
            Equal(boundary == "committed" ? 0 : 1, restarted.RecoverPendingPackages(fixture.Community));
            if (boundary == "committed") AssertRecoverySnapshot(fixture.Community, applied); else fixture.AssertOriginals();
            Equal(0, restarted.RecoverPendingPackages(fixture.Community));
            False(InstallerEngine.HasPendingPackageRecovery(fixture.Data), "Recovered package remains pending.");
            True(File.Exists(Path.Combine(fixture.Backup, "operations.jsonl")), "Package recovery discarded its write-ahead log.");
            var originals = Path.Combine(fixture.Backup, mode == "package-replace" ? "Packages" : "Files");
            True(Directory.Exists(originals) && Directory.EnumerateFiles(originals, "*", SearchOption.AllDirectories).Any(), "Package originals were discarded.");
        }
    }

    private static void PackageEngineRecoveryProcessDeath()
    {
        foreach (var boundary in new[]
        {
            "before-write:" + RecoveryMissionKey, "written:" + RecoveryMissionKey,
            "written:" + RecoveryMissionPackage + "/layout.json", "written:" + RecoveryMissionPackage + "/manifest.json",
            "written:" + RecoveryIndexKey, "before-commit", "committed"
        })
        {
            using var fixture = new PackageRecoveryFixture();
            KillRecoveryChild(fixture.Root, "package-engine", boundary);
            Equal(boundary != "committed", InstallerEngine.HasPendingPackageRecovery(fixture.Data));
            var applied = RecoverySnapshot(fixture.Community);
            using var restarted = fixture.Engine();
            Equal(boundary == "committed" ? 0 : 1, restarted.RecoverPendingPackages(fixture.Community));
            if (boundary == "committed") AssertRecoverySnapshot(fixture.Community, applied); else fixture.AssertOriginals();
            Equal(0, restarted.RecoverPendingPackages(fixture.Community));
        }
    }

    private static void PackageRecoveryInterruptedRestore()
    {
        foreach (var boundary in new[] { "restored:" + RecoveryIndexKey, "restored:" + RecoveryMissionPackage + "/new.txt", "restored" })
        {
            using var fixture = new PackageRecoveryFixture();
            KillRecoveryChild(fixture.Root, "package-replace", "before-commit");
            var note = fixture.PathFor(RecoveryMissionPackage + "/user-created-after-crash.txt");
            File.WriteAllText(note, "new user data");
            fixture.Originals.Add(Path.GetRelativePath(fixture.Community, note), new(File.ReadAllBytes(note), File.GetLastWriteTimeUtc(note)));
            KillRecoveryChild(fixture.Root, "package-restore", boundary);
            using var restarted = fixture.Engine();
            Equal(boundary == "restored" ? 0 : 1, restarted.RecoverPendingPackages(fixture.Community));
            fixture.AssertOriginals(); Equal(0, restarted.RecoverPendingPackages(fixture.Community));
        }
    }

    private static void PackageRecoveryGuards()
    {
        foreach (var problem in new[] { "simulator", "external", "locked", "original", "log" })
        {
            using var fixture = new PackageRecoveryFixture();
            KillRecoveryChild(fixture.Root, "package-replace", "before-commit");
            var target = fixture.PathFor(RecoveryMissionPackage + "/existing.txt");
            string? damaged = null; byte[]? good = null;
            if (problem == "external") { damaged = target; good = File.ReadAllBytes(target); File.WriteAllText(target, "external package edit"); }
            if (problem is "original" or "log")
            {
                damaged = problem == "original" ? Path.Combine(fixture.Backup, "Packages", RecoveryMissionPackage, "existing.txt")
                    : Path.Combine(fixture.Backup, "operations.jsonl");
                good = File.ReadAllBytes(damaged); File.WriteAllText(damaged, "corrupt retained evidence");
            }
            fixture.Running = problem == "simulator";
            var before = RecoverySnapshot(fixture.Community);
            using var restarted = fixture.Engine();
            using (var held = problem == "locked" ? new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                RecoveryFailure(() => restarted.RecoverPendingPackages(fixture.Community));
            AssertRecoverySnapshot(fixture.Community, before);
            True(InstallerEngine.HasPendingPackageRecovery(fixture.Data), "Blocked package recovery was lost.");
            if (damaged is not null) File.WriteAllBytes(damaged, good!);
            fixture.Running = false;
            Equal(1, restarted.RecoverPendingPackages(fixture.Community)); fixture.AssertOriginals();
            Equal(0, restarted.RecoverPendingPackages(fixture.Community));
        }
    }

    private static readonly string[] PackageStateStages = ["override-before", "override-written", "before-commit", "committed"];
    private static readonly string[] PackageReceiptStages = ["receipt-before", "receipt-written"];

    private static void PackageEngineStateRecovery()
    {
        foreach (var stable in new[] { false, true })
        foreach (var existing in new[] { false, true })
        foreach (var stage in PackageStateStages.Concat(stable ? PackageReceiptStages : Array.Empty<string>()))
        {
            using var fixture = new PackageRecoveryFixture(existingIntegrity: existing);
            var boundary = stage switch
            {
                "override-before" => "before-write:" + fixture.IntegrityKey(false),
                "override-written" => "written:" + fixture.IntegrityKey(false),
                "receipt-before" => "before-write:" + fixture.IntegrityKey(true),
                "receipt-written" => "written:" + fixture.IntegrityKey(true),
                _ => stage
            };
            KillRecoveryChild(fixture.Root, stable ? "package-engine-stable" : "package-engine", boundary);
            var community = RecoverySnapshot(fixture.Community); var state = RecoverySnapshot(fixture.Integrity);
            using var restarted = fixture.Engine();
            Equal(stage == "committed" ? 0 : 1, restarted.RecoverPendingPackages(fixture.Community));
            if (stage != "committed") fixture.AssertOriginals();
            else
            {
                AssertRecoverySnapshot(fixture.Community, community); AssertRecoverySnapshot(fixture.Integrity, state);
                var overrides = PackageIntegrityOverrides.Read(fixture.Data, fixture.Community);
                True(overrides.Count >= 2, "Committed update has no generated metadata identities.");
                foreach (var file in overrides.Values)
                    True(File.Exists(fixture.PathFor(file.Path)) && PackageFileInventory.Matches(fixture.PathFor(file.Path), file), $"Committed override does not identify installed bytes (stable={stable}, existingIntegrity={existing}, checkpoint={boundary}): " + file.Path);
                if (stable)
                {
                    var receipt = PackageInstallReceipts.Read(fixture.Data, fixture.Community)["ANDREW_MISSION_PACK"];
                    True(receipt.Any(file => file.Path.EndsWith("/new.txt", StringComparison.Ordinal)) &&
                        receipt.All(file => !file.Path.EndsWith("/obsolete.txt", StringComparison.Ordinal)), "Receipt still describes the replaced package.");
                    foreach (var file in receipt.Where(file => !PackageIntegrityOverrides.CanOverride(file.Path)))
                        True(PackageFileInventory.Matches(fixture.PathFor(file.Path), file), "Committed receipt does not identify installed bytes: " + file.Path);
                }
            }
            Equal(0, restarted.RecoverPendingPackages(fixture.Community));
        }
    }

    private static void PackageEngineRecoversBeforeNextPatch()
    {
        foreach (var blocked in new[] { false, true })
        {
            using var fixture = new PackageRecoveryFixture(existingIntegrity: true);
            KillRecoveryChild(fixture.Root, "package-engine-stable", "before-commit");
            var target = fixture.PathFor(RecoveryMissionPackage + "/existing.txt");
            if (blocked) File.WriteAllText(target, "external change after interruption");
            var before = RecoverySnapshot(fixture.Community); var state = RecoverySnapshot(fixture.Integrity);
            using var engine = fixture.Engine(); var recovering = 0; var writing = 0;
            fixture.Checkpoint = point =>
            {
                if (point == "restored") { recovering++; fixture.AssertOriginals(); }
                if (point.StartsWith("written:", StringComparison.Ordinal))
                {
                    writing++;
                    True(recovering == 1, "The next patch wrote before recovery completed.");
                }
            };
            var update = engine.InspectAndrewUpdate(fixture.Update);
            if (blocked)
            {
                RecoveryFailure(() => engine.InstallAndrewUpdateAsync(new(fixture.Community, update), new SilentRecoveryProgress(), CancellationToken.None).GetAwaiter().GetResult());
                Equal(0, writing); Equal(0, recovering);
                AssertRecoverySnapshot(fixture.Community, before); AssertRecoverySnapshot(fixture.Integrity, state);
                True(engine.HasPendingTransactions, "External conflict no longer blocks the next patch.");
            }
            else
            {
                var result = engine.InstallAndrewUpdateAsync(new(fixture.Community, update), new SilentRecoveryProgress(), CancellationToken.None).GetAwaiter().GetResult();
                True(result.Success && recovering == 1 && writing > 0, "New update did not resume after recovering the old transaction.");
                False(engine.HasPendingTransactions, "Completed retry still has pending recovery.");
            }
        }
    }

    private static void PackageRecoveryOwnerGuards()
    {
        foreach (var foreignData in new[] { false, true })
        {
            using var fixture = new PackageRecoveryFixture();
            KillRecoveryChild(fixture.Root, "package-engine-stable", "before-commit");
            var community = RecoverySnapshot(fixture.Community); var state = RecoverySnapshot(fixture.Integrity);
            var foreign = Path.Combine(fixture.Root, foreignData ? "foreign-data" : "foreign-community"); Directory.CreateDirectory(foreign);
            using var engine = fixture.Engine();
            var backup = Directory.EnumerateDirectories(engine.SessionDirectory).Select(session => Path.Combine(session, "Backup")).Single();
            RecoveryFailure(() => InstallTransaction.Recover(foreignData ? fixture.Community : foreign, backup, static () => { }, dataRoot: foreignData ? foreign : fixture.Data));
            AssertRecoverySnapshot(fixture.Community, community); AssertRecoverySnapshot(fixture.Integrity, state);
            False(Directory.EnumerateFileSystemEntries(foreign).Any(), "Wrong owner scope received recovery writes.");
            True(engine.HasPendingTransactions, "Wrong owner marked recovery terminal.");
            Equal(1, engine.RecoverPendingPackages(fixture.Community)); fixture.AssertOriginals();
        }
    }

    private static void ForeignCommunitySessionDoesNotBlock()
    {
        using var fixture = new PackageRecoveryFixture();
        KillRecoveryChild(fixture.Root, "package-engine-stable", "before-commit");
        var other = Path.Combine(fixture.Root, "other-community"); Directory.CreateDirectory(other);
        using var engine = fixture.Engine();
        True(engine.HasPendingTransactionsFor(fixture.Community), "Owner Community must see its pending session.");
        False(engine.HasPendingTransactionsFor(other), "A foreign pending session blocked another Community.");
        Equal(0, engine.RecoverPendingPackages(other));
        True(engine.HasPendingTransactions, "Foreign recovery discarded the session.");
        Equal(1, engine.RecoverPendingPackages(fixture.Community)); fixture.AssertOriginals();
    }

    private static int DurableRecoveryCrashChild(string suppliedRoot, string mode, string checkpoint)
    {
        var root = Path.GetFullPath(suppliedRoot);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(root, "durable-recovery-fixture.marker"))) return 91;
        WorldDataService.Guard(root);
        void Stop(string point)
        {
            if (point != checkpoint) return;
            Console.WriteLine("DURABLE_RECOVERY_CHECKPOINT"); Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite); // Only the parent-owned synthetic child is terminated.
        }
        if (mode is "journal" or "journal-restore")
        {
            using var fixture = new JournalRecoveryFixture(root);
            var journal = mode == "journal" ? fixture.Create() : fixture.Open(); journal.Checkpoint = Stop;
            if (mode == "journal") JournalRecoveryFixture.Apply(journal); else journal.Restore(static () => { });
        }
        else if (mode is "world" or "world-restore")
        {
            using var fixture = new WorldRecoveryFixture(root); fixture.Checkpoint = Stop;
            if (mode == "world") fixture.Apply(); else fixture.Service.RecoverPending(fixture.Community);
        }
        else if (mode is "package-merge" or "package-replace" or "package-engine" or "package-engine-stable" or "package-restore")
        {
            using var fixture = new PackageRecoveryFixture(root); fixture.Checkpoint = Stop;
            if (mode is "package-engine" or "package-engine-stable") fixture.ApplyEngine(mode == "package-engine-stable");
            else if (mode == "package-restore") { using var engine = fixture.Engine(); engine.RecoverPendingPackages(fixture.Community); }
            else fixture.ApplyTransaction(mode == "package-replace");
        }
        else return 93;
        return 92;
    }

    private static void KillRecoveryChild(string root, string mode, string checkpoint)
    {
        File.WriteAllText(Path.Combine(root, "durable-recovery-fixture.marker"), "isolated tests only");
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Test host missing.");
        var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--durable-recovery-crash-fixture"); start.ArgumentList.Add(root); start.ArgumentList.Add(mode); start.ArgumentList.Add(checkpoint);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start recovery fixture.");
        try
        {
            var output = child.StandardOutput.ReadLineAsync(); var error = child.StandardError.ReadToEndAsync();
            True(output.Wait(TimeSpan.FromSeconds(20)) && output.Result == "DURABLE_RECOVERY_CHECKPOINT",
                "Child missed " + mode + " checkpoint " + checkpoint + (child.HasExited ? ": " + error.GetAwaiter().GetResult() : " (timeout)"));
            child.Kill(entireProcessTree: true);
            True(child.WaitForExit(5000), "Killed fixture process did not exit.");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); }
        }
    }
}
