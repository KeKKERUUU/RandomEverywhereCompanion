using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunBasepackSoundTests()
    {
        RunBasepackSourceTests();
        Run("Basepack sound update follows the repository", BasepackSoundUpdateFollowsTheRepository);
        Run("Basepack failure restores WAVs and metadata byte for byte", BasepackRollbackRestoresSoundsAndMetadata);
        Run("Basepack cancellation and simulator restart retain recoverable state", BasepackCancellationAndSimulatorRestart);
        Run("Basepack recovery preserves external edits and rejects corrupt originals", BasepackRecoveryPreservesExternalEditsAndCorruptBackups);
        Run("Basepack recovery rejects foreign Community and tampered journal paths", BasepackRecoveryRejectsForeignAndTamperedJournal);
        Run("Basepack activation detects user edits made during download", BasepackDetectsChangesDuringDownload);
        Run("Basepack revalidates recovery originals before activation", BasepackRejectsChangedRecoveryOriginals);
        Run("Basepack revalidates previously verified downloads before activation", BasepackRejectsChangedVerifiedDownload);
        Run("Basepack locked rollback retains originals for an idempotent retry", BasepackLockedRollbackCanRetry);
        Run("Basepack rejects invalid plans and interrupted downloads before mutation", BasepackRejectsInvalidPlansBeforeMutation);
        Run("Basepack durable commit is not rolled back after caller failure", BasepackCommittedUpdateIsNotRolledBack);
        Run("Basepack recovery survives process termination after sound and metadata writes", BasepackProcessCrashRecovery);
    }

    private sealed class BasepackFixture : IDisposable
    {
        internal string Root { get; }
        internal string Community => Path.Combine(Root, "community");
        internal string Package => Path.Combine(Community, MissionSoundCheck.PackFolder);
        internal string Sound => Path.Combine(Package, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
        internal string Data => Path.Combine(Root, "data");
        internal string Backups => Path.Combine(Data, "Backups", "Sounds");
        internal string OldSound => Path.Combine(Sound, "old.wav");
        internal string NewSound => Path.Combine(Sound, "new.wav");
        internal readonly byte[] NewBytes = "new recording"u8.ToArray();
        internal readonly byte[] ChangedBytes = "updated recording"u8.ToArray();
        internal readonly Dictionary<string, (byte[] Bytes, DateTime Stamp)> Originals = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HttpClient Client;
        internal readonly BasepackSoundUpdateService Service;
        internal readonly BasepackSoundPlan Plan;
        internal Func<string, HttpContent>? ContentFactory;
        internal bool Running;
        internal int Requests;
        private readonly bool _ownsRoot;

        internal BasepackFixture(string? existingRoot = null, bool metadata = true)
        {
            Root = existingRoot ?? CreateTemporaryDirectory();
            _ownsRoot = existingRoot is null;
            Directory.CreateDirectory(Sound);
            if (existingRoot is null)
            {
                File.WriteAllText(OldSound, "original recording");
                File.WriteAllText(Path.Combine(Sound, "unrelated.wav"), "user recording");
                File.WriteAllText(Path.Combine(Sound, "SoundMappings.xml"), "<SoundList><Sound FileName=\"old\"/></SoundList>");
                if (metadata)
                {
                    File.WriteAllText(Path.Combine(Package, "layout.json"), "{\"content\":[]}");
                    File.WriteAllText(Path.Combine(Package, "manifest.json"), "{ \"total_package_size\":\"00000000000000000001\", \"custom\":\"keep\" }");
                }
                foreach (var file in Directory.EnumerateFiles(Package, "*", SearchOption.AllDirectories))
                    File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            }
            foreach (var file in Directory.EnumerateFiles(Package, "*", SearchOption.AllDirectories))
                Originals.Add(file, (File.ReadAllBytes(file), File.GetLastWriteTimeUtc(file)));
            Plan = new(new string('a', 40), [new("new.wav", NewBytes.Length, GitBlob(NewBytes))],
                [new("old.wav", ChangedBytes.Length, GitBlob(ChangedBytes))]);
            Client = new(new BasepackHandler(request =>
            {
                Requests++;
                var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
                return ContentFactory?.Invoke(name) ?? new ByteArrayContent(name == "new.wav" ? NewBytes : ChangedBytes);
            }));
            Service = new(Client, "https://fixture.test/tree", "https://fixture.test/", "https://fixture.test/commit")
            { SimulatorRunning = () => Running };
        }

        internal BasepackSoundResult Apply(BasepackSoundPlan? plan = null, CancellationToken token = default)
            => Service.ApplyAsync(Community, plan ?? Plan, Backups, Data, true, token).GetAwaiter().GetResult();

        internal void AssertOriginals()
        {
            foreach (var (path, original) in Originals)
            {
                True(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original.Bytes), "Original bytes were not restored: " + path);
                Equal(original.Stamp, File.GetLastWriteTimeUtc(path));
            }
            False(File.Exists(NewSound), "Originally missing WAV was not removed by recovery.");
            foreach (var name in new[] { "layout.json", "manifest.json" })
                if (!Originals.ContainsKey(Path.Combine(Package, name)))
                    False(File.Exists(Path.Combine(Package, name)), "Originally missing metadata was created during recovery: " + name);
            False(Directory.EnumerateFiles(Package, "*", SearchOption.AllDirectories).Any(path => !Originals.ContainsKey(path)),
                "Recovery left an unowned temporary or new file in the package.");
        }

        public void Dispose() { Client.Dispose(); if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private sealed class BasepackHandler(Func<HttpRequestMessage, HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(request) });
    }

    private sealed class InterruptedSoundStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        private bool _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read) throw new IOException("Injected interrupted download.");
            _read = true;
            return _inner.Read(buffer, offset, Math.Min(2, count));
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read) throw new IOException("Injected interrupted download.");
            _read = true;
            return _inner.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }

    private static void ExpectBasepackFailure(Action operation)
    {
        var failed = false;
        try { operation(); }
        catch (Exception error) when (error is IOException or InvalidDataException or AggregateException or OperationCanceledException or InstallerException or UnauthorizedAccessException)
        { failed = true; }
        True(failed, "The injected failure or invalid update was accepted.");
    }

    private static void BasepackRollbackRestoresSoundsAndMetadata()
    {
        foreach (var checkpoint in new[] { "prepared", "sound:0", "sound:1", "layout", "manifest" })
        {
            using var fixture = new BasepackFixture();
            var reached = false;
            fixture.Service.Checkpoint = point =>
            {
                if (point != checkpoint) return;
                reached = true;
                throw new IOException("Injected failure at " + checkpoint);
            };
            ExpectBasepackFailure(() => fixture.Apply());
            True(reached, "The expected write checkpoint was not exercised: " + checkpoint);
            fixture.AssertOriginals();
            False(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Successful rollback remains pending.");
            Equal(0, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        }
        using var absent = new BasepackFixture(metadata: false);
        absent.Service.Checkpoint = point => { if (point == "sound:1") throw new IOException("Fail without metadata."); };
        ExpectBasepackFailure(() => absent.Apply());
        absent.AssertOriginals();
    }

    private static void BasepackCancellationAndSimulatorRestart()
    {
        using (var cancelled = new BasepackFixture())
        using (var cancellation = new CancellationTokenSource())
        {
            cancelled.Service.Checkpoint = point => { if (point == "sound:0") cancellation.Cancel(); };
            ExpectBasepackFailure(() => cancelled.Apply(token: cancellation.Token));
            cancelled.AssertOriginals();
            False(BasepackSoundUpdateService.HasPendingRecovery(cancelled.Data), "Cancellation did not finish rollback.");
        }
        using var fixture = new BasepackFixture();
        fixture.Service.Checkpoint = point => { if (point == "sound:0") fixture.Running = true; };
        ExpectBasepackFailure(() => fixture.Apply());
        True(File.ReadAllBytes(fixture.NewSound).SequenceEqual(fixture.NewBytes), "Running simulator caused rollback writes.");
        Equal("original recording", File.ReadAllText(fixture.OldSound));
        True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Interrupted update has no durable recovery record.");
        ExpectBasepackFailure(() => BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => true));
        True(File.Exists(fixture.NewSound), "Recovery changed files while simulator is running.");
        fixture.Running = false;
        Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        fixture.AssertOriginals();
        Equal(0, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        fixture.Service.Checkpoint = null;
        var result = fixture.Apply();
        True(result.Added == 1 && result.Replaced == 1, "Recovered update cannot be retried.");
        False(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Committed retry remains pending.");
    }

    private static void BasepackRecoveryPreservesExternalEditsAndCorruptBackups()
    {
        using (var fixture = new BasepackFixture())
        {
            fixture.Service.Checkpoint = point =>
            {
                if (point != "sound:0") return;
                File.WriteAllText(fixture.NewSound, "later user recording");
                throw new IOException("Fail after outside edit.");
            };
            ExpectBasepackFailure(() => fixture.Apply());
            Equal("later user recording", File.ReadAllText(fixture.NewSound));
            True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "External conflict lost the recovery journal.");
            var requests = fixture.Requests;
            fixture.Service.Checkpoint = null;
            ExpectBasepackFailure(() => fixture.Apply());
            Equal(requests, fixture.Requests);
            Equal("later user recording", File.ReadAllText(fixture.NewSound));
            File.WriteAllBytes(fixture.NewSound, fixture.NewBytes);
            Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
            fixture.AssertOriginals();
        }
        using var corrupt = new BasepackFixture();
        corrupt.Service.Checkpoint = point => { if (point == "sound:1") corrupt.Running = true; };
        ExpectBasepackFailure(() => corrupt.Apply());
        var original = Directory.EnumerateFiles(Path.Combine(corrupt.Data, "BasepackSoundRecovery"), "*.original", SearchOption.AllDirectories)
            .Single(path => File.ReadAllBytes(path).SequenceEqual(corrupt.Originals[corrupt.OldSound].Bytes));
        var bytes = File.ReadAllBytes(original);
        File.WriteAllText(original, "corrupt backup");
        corrupt.Running = false;
        ExpectBasepackFailure(() => BasepackSoundUpdateService.RecoverPending(corrupt.Community, corrupt.Data, () => false));
        True(BasepackSoundUpdateService.HasPendingRecovery(corrupt.Data), "Corrupt recovery original was ignored.");
        True(File.ReadAllBytes(corrupt.OldSound).SequenceEqual(corrupt.ChangedBytes), "Corrupt backup replaced installed audio.");
        File.WriteAllBytes(original, bytes);
        Equal(1, BasepackSoundUpdateService.RecoverPending(corrupt.Community, corrupt.Data, () => false));
        corrupt.AssertOriginals();
        Equal(0, BasepackSoundUpdateService.RecoverPending(corrupt.Community, corrupt.Data, () => false));
    }

    private static void BasepackRejectsInvalidPlansBeforeMutation()
    {
        using var fixture = new BasepackFixture();
        var valid = fixture.Plan.Missing[0];
        var invalid = new List<BasepackSoundPlan>
        {
            fixture.Plan with { Commit = "main" },
            fixture.Plan with { Missing = [valid with { Size = -1 }] },
            fixture.Plan with { Missing = [valid with { Size = 0 }] },
            fixture.Plan with { Missing = [valid with { Size = 256L * 1024 * 1024 + 1 }] },
            fixture.Plan with { Missing = [valid with { BlobSha = new string('g', 40) }] },
            fixture.Plan with { Missing = [valid, valid with { Name = "NEW.wav" }] },
            fixture.Plan with { Changed = [valid] }
        };
        foreach (var name in new[] { "../escape.wav", "nested/file.wav", "nested\\file.wav", "C:escape.wav", "CON.wav", "bad.wav ", "not-a-wave.txt" })
            invalid.Add(fixture.Plan with { Missing = [valid with { Name = name }] });
        foreach (var plan in invalid)
        {
            ExpectBasepackFailure(() => fixture.Apply(plan: plan));
            fixture.AssertOriginals();
            Equal(0, fixture.Requests);
            False(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "An invalid plan created pending work.");
        }
        fixture.ContentFactory = name => new StreamContent(new InterruptedSoundStream(name == "new.wav" ? fixture.NewBytes : fixture.ChangedBytes));
        ExpectBasepackFailure(() => fixture.Apply());
        fixture.AssertOriginals();
        False(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Failed download left an unresolvable pending transaction.");
    }

    private static void BasepackRecoveryRejectsForeignAndTamperedJournal()
    {
        using var fixture = new BasepackFixture();
        fixture.Service.Checkpoint = point => { if (point == "sound:0") fixture.Running = true; };
        ExpectBasepackFailure(() => fixture.Apply());
        fixture.Running = false;
        var foreign = Directory.CreateDirectory(Path.Combine(fixture.Root, "other-community")).FullName;
        ExpectBasepackFailure(() => BasepackSoundUpdateService.RecoverPending(foreign, fixture.Data, () => false));
        True(File.ReadAllBytes(fixture.NewSound).SequenceEqual(fixture.NewBytes), "Foreign Community recovery touched the selected package.");
        var journalPath = Directory.EnumerateFiles(Path.Combine(fixture.Data, "BasepackSoundRecovery"), "journal.json", SearchOption.AllDirectories).Single();
        var originalJournal = File.ReadAllText(journalPath);
        var journal = JsonNode.Parse(originalJournal)!.AsObject();
        journal["Files"]![0]!["RelativePath"] = "../outside.wav";
        var outside = Path.Combine(fixture.Community, "outside.wav");
        File.WriteAllText(outside, "do not touch");
        File.WriteAllText(journalPath, journal.ToJsonString());
        ExpectBasepackFailure(() => BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        Equal("do not touch", File.ReadAllText(outside));
        True(File.ReadAllBytes(fixture.NewSound).SequenceEqual(fixture.NewBytes), "Malformed journal caused partial restoration.");
        File.WriteAllText(journalPath, originalJournal);
        Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        fixture.AssertOriginals();
    }

    private static void BasepackDetectsChangesDuringDownload()
    {
        using (var appeared = new BasepackFixture())
        {
            var path = Path.Combine(appeared.Sound, "appeared.wav");
            File.WriteAllText(path, "user file created after planning");
            appeared.Originals.Add(path, (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path)));
            var stalePlan = appeared.Plan with
            {
                Missing = [.. appeared.Plan.Missing, new("appeared.wav", appeared.NewBytes.Length, GitBlob(appeared.NewBytes))]
            };
            ExpectBasepackFailure(() => appeared.Apply(plan: stalePlan));
            Equal(0, appeared.Requests);
            appeared.AssertOriginals();
            False(BasepackSoundUpdateService.HasPendingRecovery(appeared.Data), "Stale missing-file plan left an unresolved operation without writes.");
        }
        using var fixture = new BasepackFixture();
        fixture.ContentFactory = name =>
        {
            if (name == "new.wav") File.WriteAllText(fixture.OldSound, "edited while downloading");
            return new ByteArrayContent(name == "new.wav" ? fixture.NewBytes : fixture.ChangedBytes);
        };
        ExpectBasepackFailure(() => fixture.Apply());
        Equal("edited while downloading", File.ReadAllText(fixture.OldSound));
        True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Concurrent user edit lost pending recovery.");
        File.WriteAllBytes(fixture.OldSound, fixture.Originals[fixture.OldSound].Bytes);
        Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        fixture.AssertOriginals();
    }

    private static void BasepackLockedRollbackCanRetry()
    {
        using var fixture = new BasepackFixture();
        FileStream? locked = null;
        fixture.Service.Checkpoint = point =>
        {
            if (point != "sound:1") return;
            locked = new FileStream(fixture.OldSound, FileMode.Open, FileAccess.Read, FileShare.None);
            throw new IOException("Injected failure with a locked rollback target.");
        };
        try
        {
            ExpectBasepackFailure(() => fixture.Apply());
            True(locked is not null, "Locked rollback fixture never reached the intended checkpoint.");
            True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Locked rollback did not preserve a pending journal.");
            ExpectBasepackFailure(() => BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
            True(Directory.EnumerateFiles(Path.Combine(fixture.Data, "BasepackSoundRecovery"), "*.original", SearchOption.AllDirectories).Any(),
                "Locked rollback discarded recovery originals.");
        }
        finally { locked?.Dispose(); }
        Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        fixture.AssertOriginals();
        Equal(0, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
    }

    private static void BasepackRejectsChangedRecoveryOriginals()
    {
        using (var fixture = new BasepackFixture())
        {
            string? backup = null;
            byte[]? original = null;
            fixture.ContentFactory = name =>
            {
                if (backup is null)
                {
                    backup = Directory.EnumerateFiles(Path.Combine(fixture.Data, "BasepackSoundRecovery"), "*.original", SearchOption.AllDirectories)
                        .Single(path => File.ReadAllBytes(path).SequenceEqual(fixture.Originals[fixture.OldSound].Bytes));
                    original = File.ReadAllBytes(backup);
                    File.WriteAllText(backup, "changed recovery original");
                }
                return new ByteArrayContent(name == "new.wav" ? fixture.NewBytes : fixture.ChangedBytes);
            };
            ExpectBasepackFailure(() => fixture.Apply());
            True(backup is not null && original is not null, "Fixture did not alter the prepared original.");
            fixture.AssertOriginals();
            True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Corrupted original was discarded instead of retaining recovery.");
            File.WriteAllBytes(backup!, original!);
            Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
            fixture.AssertOriginals();
        }
    }

    private static void BasepackRejectsChangedVerifiedDownload()
    {
        using var changedDownload = new BasepackFixture();
        var changed = false;
        changedDownload.ContentFactory = name =>
        {
            if (name == "old.wav")
            {
                var earlier = Directory.EnumerateFiles(Path.Combine(changedDownload.Data, "BasepackSoundRecovery"), "0.download", SearchOption.AllDirectories).Single();
                File.WriteAllText(earlier, "changed previously verified download");
                changed = true;
            }
            return new ByteArrayContent(name == "new.wav" ? changedDownload.NewBytes : changedDownload.ChangedBytes);
        };
        ExpectBasepackFailure(() => changedDownload.Apply());
        True(changed, "Fixture did not alter the earlier verified download.");
        changedDownload.AssertOriginals();
        False(BasepackSoundUpdateService.HasPendingRecovery(changedDownload.Data), "A rejected download did not finish restoring unchanged targets.");
    }

    private static void BasepackCommittedUpdateIsNotRolledBack()
    {
        using var fixture = new BasepackFixture();
        var reached = false;
        fixture.Service.Checkpoint = point =>
        {
            if (point != "committed") return;
            reached = true;
            throw new IOException("Caller disconnected after commit.");
        };
        ExpectBasepackFailure(() => fixture.Apply());
        True(reached, "Commit checkpoint was not exercised.");
        True(File.ReadAllBytes(fixture.NewSound).SequenceEqual(fixture.NewBytes) && File.ReadAllBytes(fixture.OldSound).SequenceEqual(fixture.ChangedBytes),
            "An acknowledged committed update was rolled back.");
        False(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "A durable commit remains pending.");
        Equal(0, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
        True(File.ReadAllText(Path.Combine(fixture.Package, "layout.json")).Contains("new.wav", StringComparison.Ordinal), "Committed layout omits the new recording.");
    }

    private static int BasepackCrashChild(string suppliedRoot, string checkpoint)
    {
        var root = Path.GetFullPath(suppliedRoot);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(root, "basepack-crash-fixture.marker"))) return 91;
        using var fixture = new BasepackFixture(root);
        fixture.Service.Checkpoint = point =>
        {
            if (point != checkpoint) return;
            Console.WriteLine("BASEPACK_WRITTEN"); Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite); // Parent terminates only its own isolated fixture process.
        };
        fixture.Apply();
        return 92;
    }

    private static void BasepackProcessCrashRecovery()
    {
        foreach (var checkpoint in new[] { "sound:0", "layout", "manifest" })
        {
            using var fixture = new BasepackFixture();
            File.WriteAllText(Path.Combine(fixture.Root, "basepack-crash-fixture.marker"), "isolated test");
            Process? child = null;
            try
            {
                var host = Environment.ProcessPath ?? throw new InvalidOperationException("Test host missing.");
                var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(Program).Assembly.Location);
                start.ArgumentList.Add("--basepack-crash-fixture"); start.ArgumentList.Add(fixture.Root); start.ArgumentList.Add(checkpoint);
                child = Process.Start(start) ?? throw new InvalidOperationException("Could not start Basepack crash fixture.");
                var ready = child.StandardOutput.ReadLineAsync();
                True(ready.Wait(TimeSpan.FromSeconds(20)) && ready.Result == "BASEPACK_WRITTEN", "Child did not reach Basepack checkpoint " + checkpoint);
                child.Kill(entireProcessTree: true);
                True(child.WaitForExit(5000), "Killed Basepack fixture did not exit.");
                True(BasepackSoundUpdateService.HasPendingRecovery(fixture.Data), "Process death lost pending recovery.");
                Equal(1, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
                fixture.AssertOriginals();
                Equal(0, BasepackSoundUpdateService.RecoverPending(fixture.Community, fixture.Data, () => false));
            }
            finally
            {
                if (child is not null)
                {
                    if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); }
                    child.Dispose();
                }
            }
        }
    }
}
