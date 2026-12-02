using System.Buffers;

namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>
/// Bodies of HTTP responses read after ResponseHeadersRead are not covered by HttpClient.Timeout. Every body read of an update, download or metadata
/// check goes through here: each read has its own inactivity deadline, so a server that sends the headers and then stalls ends the operation with an
/// <see cref="HttpRequestException"/> (inner <see cref="TimeoutException"/>) while a cancellation by the caller stays an <see cref="OperationCanceledException"/>.
/// </summary>
internal static class ResponseBody
{
    internal static TimeSpan DefaultInactivity { get; set; } = TimeSpan.FromSeconds(30); // settable for the stall tests

    internal static async Task<Stream> OpenAsync(HttpContent content, CancellationToken token, TimeSpan? inactivity = null)
        => new DeadlineStream(await content.ReadAsStreamAsync(token).ConfigureAwait(false), inactivity ?? DefaultInactivity, token);

    /// <summary>Reads exactly <paramref name="expected"/> bytes: a declared or received size above it (or above <paramref name="cap"/>) is rejected as soon as it is seen, at most one read buffer later.</summary>
    internal static async Task<byte[]> ReadExactSizeAsync(HttpResponseMessage response, long expected, long cap, CancellationToken token, TimeSpan? inactivity = null)
    {
        if (expected <= 0 || expected > cap) throw new InvalidDataException("The expected size is not valid.");
        if (response.Content.Headers.ContentLength is { } declared && declared != expected) throw new InvalidDataException("The declared size does not match the published size.");
        await using var body = await OpenAsync(response.Content, token, inactivity).ConfigureAwait(false);
        var result = new byte[expected];
        var filled = 0;
        var probe = new byte[1];
        while (filled < expected)
        {
            var read = await body.ReadAsync(result.AsMemory(filled, (int)Math.Min(81920, expected - filled)), token).ConfigureAwait(false);
            if (read == 0) throw new InvalidDataException("The response is shorter than the published size.");
            filled += read;
        }
        if (await body.ReadAsync(probe.AsMemory(), token).ConfigureAwait(false) != 0) throw new InvalidDataException("The response is longer than the published size.");
        return result;
    }

    private sealed class DeadlineStream(Stream inner, TimeSpan inactivity, CancellationToken caller) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, caller);
            linked.CancelAfter(inactivity);
            try { return await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !caller.IsCancellationRequested)
            { throw new HttpRequestException("The server stopped sending data.", new TimeoutException("No data for " + inactivity.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s.")); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
