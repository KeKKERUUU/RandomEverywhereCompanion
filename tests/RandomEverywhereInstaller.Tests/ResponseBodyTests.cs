using System.Net;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

// Issues 132-135: body reads end on a service deadline, and train.json is streamed with a hard size limit.
internal static partial class Program
{
    private sealed class StallingContent(byte[] first) : HttpContent
    {
        public bool Disposed;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallStream(first, this));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => CreateContentReadStreamAsync();
        private sealed class StallStream(byte[] first, StallingContent owner) : Stream
        {
            private int _sent;
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                if (_sent < first.Length) { var n = Math.Min(buffer.Length, first.Length - _sent); first.AsMemory(_sent, n).CopyTo(buffer); _sent += n; return n; }
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                return 0;
            }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { owner.Disposed = true; base.Dispose(disposing); }
        }
    }

    private sealed class EndlessContent : HttpContent
    {
        public long Produced;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Endless(this));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => CreateContentReadStreamAsync();
        private sealed class Endless(EndlessContent owner) : Stream
        {
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            { buffer.Span.Fill((byte)'x'); owner.Produced += buffer.Length; return ValueTask.FromResult(buffer.Length); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private static void ResponseBodyDeadlines()
    {
        // 132-134 C01/C03: a body that stalls after one byte ends on the service deadline, with no caller deadline.
        var stalling = new StallingContent([1]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var stream = ResponseBody.OpenAsync(stalling, CancellationToken.None, TimeSpan.FromMilliseconds(300)).GetAwaiter().GetResult();
            using var sink = new MemoryStream();
            stream.CopyToAsync(sink).GetAwaiter().GetResult();
            throw new InvalidOperationException("A stalled body was accepted");
        }
        catch (HttpRequestException error) { True(error.InnerException is TimeoutException, "132 C02: the stall is classified as an internal timeout"); }
        True(clock.ElapsedMilliseconds < 3000, "132 C03: the stalled body ended on the service deadline");
        True(stalling.Disposed, "132 C04: the response stream is released on timeout");
        // C02: a cancellation by the caller stays a cancellation.
        using (var cancel = new CancellationTokenSource(150))
        {
            try
            {
                using var stream = ResponseBody.OpenAsync(new StallingContent([1]), cancel.Token, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                stream.CopyToAsync(Stream.Null, cancel.Token).GetAwaiter().GetResult();
                throw new InvalidOperationException("A cancelled read finished");
            }
            catch (OperationCanceledException) { }
        }
        // C05: a normal body is read completely.
        var data = new byte[200_000]; new Random(1).NextBytes(data);
        using (var normal = ResponseBody.OpenAsync(new ByteArrayContent(data), CancellationToken.None).GetAwaiter().GetResult())
        using (var copy = new MemoryStream()) { normal.CopyToAsync(copy).GetAwaiter().GetResult(); True(copy.ToArray().AsSpan().SequenceEqual(data), "132 C05: an ordinary body is delivered unchanged"); }
    }

    private static void TrainDownloadIsBoundedAndStreamed()
    {
        var root = Path.Combine(Path.GetTempPath(), "re-train-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var destination = Path.Combine(root, "train.json");
            File.WriteAllText(destination, "original");
            var good = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}");
            var info = new TrainScriptInfo(new string('a', 40), TrainScriptService.BlobSha(good), good.Length);
            EndlessContent? endless = null;
            using (var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = endless = new EndlessContent() })), "https://x/c", "https://x/d", "https://x/r/"))
            {
                try { service.DownloadAsync(info, destination, null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Oversized response accepted"); }
                catch (InvalidDataException) { }
                True(endless!.Produced <= good.Length + 81920 + 1, "135 C02/C03: an oversized chunked response stops at the published size plus one read buffer (read " + endless.Produced + ")");
                True(File.ReadAllText(destination) == "original" && Directory.GetFiles(root).Length == 1, "135 C04: the original file is kept and no temporary file is left");
                foreach (var bad in new[] { 0L, -5L, TrainScriptService.MaximumBytes + 1 })
                {
                    try { service.DownloadAsync(info with { Size = bad }, destination, null, CancellationToken.None).GetAwaiter().GetResult(); throw new InvalidOperationException("Invalid size accepted"); }
                    catch (InvalidDataException) { }
                }
                True(endless.Produced <= good.Length + 81920 + 1, "135 C01: an invalid published size is rejected before any request");
            }
            using (var service = new TrainScriptService(new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(good) })), "https://x/c", "https://x/d", "https://x/r/"))
            {
                service.DownloadAsync(info, destination, null, CancellationToken.None).GetAwaiter().GetResult();
                True(File.ReadAllBytes(destination).AsSpan().SequenceEqual(good), "135: the exact published file is still installed");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
