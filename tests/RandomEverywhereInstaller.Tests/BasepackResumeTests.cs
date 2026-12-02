using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunBasepackResumeTests()
    {
        RunWindows("Basepack resumes interrupted bytes across new installer caches and service instances", BasepackResumeAcrossInstallAttempts);
        RunWindows("Basepack ignores unsupported ranges safely without redownloading verified files", BasepackResumeServerFallback);
        RunWindows("Basepack rejects invalid range responses and preserves the retry prefix", BasepackResumeRejectsRanges);
        RunWindows("Basepack cache rechecks complete and partial hashes before publication", BasepackResumeRejectsCorruption);
        RunWindows("Basepack cancellation retains bytes but never publishes partial archives", BasepackResumeCancellation);
        RunWindows("Basepack cache preserves foreign data and excludes concurrent owners", BasepackResumeOwnership);
        RunWindows("Basepack cache pins source and revision and rejects linked data", BasepackResumeIdentityAndLinks);
        RunWindows("Basepack resumes materialized bytes after owned process termination", BasepackResumeAfterProcessTermination);
    }

    private sealed class ResumeFixture : IDisposable
    {
        internal string Root { get; }
        private readonly bool _ownsRoot;
        internal string Data => Path.Combine(Root, "data");
        internal string Community => Path.Combine(Root, "Community");
        internal ResumeHandler Handler { get; } = new();
        internal HttpClient Client { get; }
        internal ResumeFixture(string? root = null) { Root = root ?? CreateTemporaryDirectory(); _ownsRoot = root is null; Directory.CreateDirectory(Community); Client = new(Handler); }
        internal BasepackSoundUpdateService Service() => new(Client, "https://resume.test/tree/{commit}", "https://resume.test/raw/", "https://resume.test/commit");
        internal string Download()
        {
            using var input = MissionDownloadCache.Create(Community, 2, Data);
            File.WriteAllText(input.FilePath, "{}");
            Service().DownloadPackageAsync(input.FilePath, input.PackageArchivePath, null, CancellationToken.None, Data).GetAwaiter().GetResult();
            var saved = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".zip");
            File.Move(input.PackageArchivePath, saved);
            return saved;
        }
        internal string Partial => Directory.GetFiles(Path.Combine(Data, "MissionDownloads", "BasepackResume"), "bytes.part", SearchOption.AllDirectories)
            .OrderByDescending(path => new FileInfo(path).Length).First();
        public void Dispose() { Client.Dispose(); if (_ownsRoot) Directory.Delete(Root, true); }
    }

    private sealed class ResumeHandler : HttpMessageHandler
    {
        internal string Commit = new('c', 40);
        internal readonly byte[] Large = Enumerable.Range(0, 300000).Select(index => (byte)(index % 251)).ToArray();
        internal readonly List<(string File, long? From)> Requests = [];
        internal int BreakAfter, PauseAfter;
        internal bool IgnoreRange, BadRange, BadLength, BadTotal, WrongEncoding, FailHttp;
        internal Dictionary<string, byte[]> Files => new(StringComparer.Ordinal)
        {
            ["manifest.json"] = "{\"package_version\":\"1.0\",\"title\":\"Resume fixture\"}"u8.ToArray(),
            ["Simobjects/Airplanes/model/Sound/large.wav"] = Large,
            ["notice.txt"] = "preserved authored notice"u8.ToArray()
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/commit", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { sha = Commit })));
            if (url.Contains("/tree/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { tree = Files.Select(pair => new
                { path = "basepack/" + pair.Key, type = "blob", mode = "100644", size = pair.Value.Length, sha = GitBlob(pair.Value) }) })));
            var prefix = "https://resume.test/raw/" + Commit + "/basepack/";
            if (!url.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected fixture URL: " + url);
            var name = Uri.UnescapeDataString(url[prefix.Length..]);
            var from = request.Headers.Range?.Ranges.Single().From;
            Requests.Add((name, from));
            if (FailHttp) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var bytes = Files[name];
            var offset = from is not null && !IgnoreRange ? checked((int)from.Value) : 0;
            var response = new HttpResponseMessage(from is not null && !IgnoreRange ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
            var sliced = bytes[offset..];
            response.Content = BreakAfter > 0 && name.EndsWith("large.wav", StringComparison.Ordinal)
                ? new StreamContent(new InterruptedBytes(sliced, BreakAfter)) : PauseAfter > 0 && name.EndsWith("large.wav", StringComparison.Ordinal)
                    ? new StreamContent(new PausedBytes(sliced, PauseAfter)) : new ByteArrayContent(sliced);
            response.Content.Headers.ContentLength = sliced.Length + (BadLength ? 1 : 0);
            if (from is not null && !IgnoreRange)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset + (BadRange ? 1 : 0), bytes.Length - 1, bytes.Length + (BadTotal ? 1 : 0));
            if (WrongEncoding) response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        }
    }

    private sealed class InterruptedBytes(byte[] bytes, int stop) : MemoryStream(bytes, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Position >= stop) throw new IOException("Injected connection interruption");
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, checked(stop - (int)Position))], cancellationToken);
        }
    }

    private sealed class PausedBytes(byte[] bytes, int stop) : MemoryStream(bytes, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= stop) { Console.WriteLine("RESUME-READY"); Console.Out.Flush(); Thread.Sleep(Timeout.Infinite); }
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, checked(stop - (int)Position))], cancellationToken);
        }
    }

    private static void ExpectDownloadFailure(ResumeFixture f)
    {
        var failed = false;
        try { f.Download(); } catch (IOException) { failed = true; } catch (InvalidDataException) { failed = true; } catch (HttpRequestException) { failed = true; }
        True(failed, "Interrupted/invalid download unexpectedly succeeded");
        Equal(0, Directory.GetFiles(f.Data, "*.zip", SearchOption.AllDirectories).Length);
        Equal(0, Directory.GetFiles(f.Data, "*.partial", SearchOption.AllDirectories).Length);
    }

    private static void BasepackResumeAcrossInstallAttempts()
    {
        using var f = new ResumeFixture(); f.Handler.BreakAfter = 65536;
        ExpectDownloadFailure(f);
        Equal(65536L, new FileInfo(f.Partial).Length);
        f.Handler.BreakAfter = 0;
        var archive = f.Download();
        Equal(65536L, f.Handler.Requests.Last(value => value.File.EndsWith("large.wav", StringComparison.Ordinal)).From!.Value);
        Equal(1, f.Handler.Requests.Count(value => value.File == "manifest.json"));
        using (var zip = ZipFile.OpenRead(archive))
        using (var input = zip.GetEntry(MissionSoundCheck.PackFolder + "/Simobjects/Airplanes/model/Sound/large.wav")!.Open())
        using (var copy = new MemoryStream())
        {
            input.CopyTo(copy);
            True(copy.ToArray().SequenceEqual(f.Handler.Large), "Resumed archive has different bytes");
        }
        var before = f.Handler.Requests.Count;
        File.Delete(archive); f.Download();
        Equal(before, f.Handler.Requests.Count);
    }

    private static void BasepackResumeServerFallback()
    {
        using var f = new ResumeFixture(); f.Handler.BreakAfter = 32768; ExpectDownloadFailure(f);
        f.Handler.BreakAfter = 0; f.Handler.IgnoreRange = true;
        var archive = f.Download();
        Equal(32768L, f.Handler.Requests.Last(value => value.File.EndsWith("large.wav", StringComparison.Ordinal)).From!.Value);
        Equal(1, f.Handler.Requests.Count(value => value.File == "manifest.json"));
        True(File.Exists(archive), "Full-response fallback did not produce an archive");
    }

    private static void BasepackResumeRejectsRanges()
    {
        foreach (var mode in new[] { "range", "length", "total", "encoding", "http" })
        {
            using var f = new ResumeFixture(); f.Handler.BreakAfter = 32768; ExpectDownloadFailure(f);
            f.Handler.BreakAfter = 0;
            f.Handler.BadRange = mode == "range"; f.Handler.BadLength = mode == "length";
            f.Handler.BadTotal = mode == "total"; f.Handler.WrongEncoding = mode == "encoding"; f.Handler.FailHttp = mode == "http";
            ExpectDownloadFailure(f); Equal(32768L, new FileInfo(f.Partial).Length);
            f.Handler.BadRange = f.Handler.BadLength = f.Handler.BadTotal = f.Handler.WrongEncoding = f.Handler.FailHttp = false;
            True(File.Exists(f.Download()), "A rejected range destroyed safe retry");
        }
    }

    private static void BasepackResumeRejectsCorruption()
    {
        using (var f = new ResumeFixture())
        {
            f.Handler.BreakAfter = 32768; ExpectDownloadFailure(f);
            var path = f.Partial; var bytes = File.ReadAllBytes(path); bytes[0] ^= 42; File.WriteAllBytes(path, bytes);
            f.Handler.BreakAfter = 0; ExpectDownloadFailure(f);
            True(Directory.GetFiles(f.Data, "*.rejected-*", SearchOption.AllDirectories).Length > 0, "Rejected bytes were deleted instead of retained");
            True(File.Exists(f.Download()), "Rejected prefix permanently blocked a new verified download");
        }
        using (var f = new ResumeFixture())
        {
            f.Download(); var before = f.Handler.Requests.Count;
            var path = f.Partial; var bytes = File.ReadAllBytes(path); bytes[0] ^= 42; File.WriteAllBytes(path, bytes);
            f.Download();
            Equal(before + 1, f.Handler.Requests.Count);
            True(Directory.GetFiles(f.Data, "*.rejected-*", SearchOption.AllDirectories).Length > 0, "Tampered complete cache was not quarantined");
        }
    }

    private static void BasepackResumeCancellation()
    {
        using var f = new ResumeFixture();
        var file = new BasepackSoundFile("large.wav", f.Handler.Large.Length, GitBlob(f.Handler.Large)) { SourcePath = "basepack/large.wav" };
        using var cancel = new CancellationTokenSource();
        using (var cache = new BasepackDownloadCache(f.Data, "https://resume.test/raw/", f.Handler.Commit))
        using (var client = new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(f.Handler.Large) })))
        {
            var cancelled = false;
            try { cache.OpenVerifiedAsync(client, "https://resume.test/file", file, count => { if (count >= 81920) cancel.Cancel(); }, cancel.Token).GetAwaiter().GetResult().Dispose(); }
            catch (OperationCanceledException) { cancelled = true; }
            True(cancelled, "Download ignored cancellation");
        }
        True(new FileInfo(f.Partial).Length > 0, "Cancelled owned bytes were removed");
    }

    private static void BasepackResumeOwnership()
    {
        using var f = new ResumeFixture();
        string root;
        using (var cache = new BasepackDownloadCache(f.Data, "https://resume.test/raw/", f.Handler.Commit))
        {
            root = cache.Root;
            var blocked = false; try { using var other = new BasepackDownloadCache(f.Data, "https://resume.test/raw/", f.Handler.Commit); } catch (IOException) { blocked = true; }
            True(blocked, "Concurrent cache owner was admitted");
        }
        var owner = Path.Combine(root, "owner.txt"); var original = File.ReadAllBytes(owner);
        File.WriteAllText(owner, "foreign metadata");
        var rejected = false; try { using var other = new BasepackDownloadCache(f.Data, "https://resume.test/raw/", f.Handler.Commit); } catch (IOException) { rejected = true; }
        True(rejected && File.ReadAllText(owner) == "foreign metadata", "Foreign owner metadata was overwritten");
        File.WriteAllBytes(owner, original);
        File.WriteAllText(Path.Combine(root, "user.txt"), "preserve");
        f.Download();
        Equal("preserve", File.ReadAllText(Path.Combine(root, "user.txt")));
        var existing = Path.Combine(f.Root, "existing.zip.partial"); File.WriteAllText(existing, "foreign partial");
        var json = Path.Combine(f.Root, "input.json"); File.WriteAllText(json, "{}");
        rejected = false;
        try { f.Service().DownloadPackageAsync(json, existing[..^8], null, CancellationToken.None, f.Data).GetAwaiter().GetResult(); } catch (IOException) { rejected = true; }
        True(rejected && File.ReadAllText(existing) == "foreign partial", "Existing ZIP partial was overwritten or removed");
    }

    private static void BasepackResumeIdentityAndLinks()
    {
        using var f = new ResumeFixture(); f.Download(); var before = f.Handler.Requests.Count;
        f.Handler.Commit = new string('d', 40); f.Download();
        Equal(before * 2, f.Handler.Requests.Count);
        using var one = new BasepackDownloadCache(f.Data, "origin-one", f.Handler.Commit);
        using var two = new BasepackDownloadCache(f.Data, "origin-two", f.Handler.Commit);
        True(one.Root != two.Root, "Different origins shared resume bytes");
        var outside = Path.Combine(f.Root, "outside"); Directory.CreateDirectory(outside);
        var linkedData = Path.Combine(f.Root, "linked-data");
        CreateTestJunction(linkedData, outside);
        try
        {
            var rejected = false; try { using var cache = new BasepackDownloadCache(linkedData, "source", f.Handler.Commit); } catch (IOException) { rejected = true; }
            True(rejected && !Directory.EnumerateFileSystemEntries(outside).Any(), "Linked cache wrote outside its storage root");
        }
        finally { Directory.Delete(linkedData); }
    }

    private static int BasepackResumeCrashChild(string root)
    {
        if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(root, "basepack-resume.fixture"))) return 3;
        using var f = new ResumeFixture(root); f.Handler.PauseAfter = 163840;
        f.Download(); return 4;
    }

    private static void BasepackResumeAfterProcessTermination()
    {
        using var f = new ResumeFixture(); File.WriteAllText(Path.Combine(f.Root, "basepack-resume.fixture"), "owned download fixture");
        var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
        info.ArgumentList.Add(typeof(Program).Assembly.Location); info.ArgumentList.Add("--basepack-resume-crash"); info.ArgumentList.Add(f.Root);
        using (var child = System.Diagnostics.Process.Start(info)!)
        {
            try
            {
                var ready = child.StandardOutput.ReadLineAsync();
                True(ready.Wait(TimeSpan.FromSeconds(30)) && ready.Result == "RESUME-READY", "Resume child did not reach download boundary");
                child.Kill(true); True(child.WaitForExit(10000), "Owned resume child did not terminate");
            }
            finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(10000); } }
        }
        var length = new FileInfo(f.Partial).Length;
        True(length > 0 && length < f.Handler.Large.Length, "No materialized download prefix survived termination");
        True(File.Exists(f.Download()), "Restarted installer did not finish the retained download");
        Equal(length, f.Handler.Requests.Single(value => value.File.EndsWith("large.wav", StringComparison.Ordinal)).From!.Value);
        Equal(0, f.Handler.Requests.Count(value => value.File == "manifest.json"));
    }
}
