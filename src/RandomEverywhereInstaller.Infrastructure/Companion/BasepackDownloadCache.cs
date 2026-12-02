using RandomEverywhereInstaller.Infrastructure.Updates;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>Owned, source-pinned download bytes, independent of disposable installer inputs.
/// Only fully rehashed blobs leave this cache. Partial files survive cancellation/restart.</summary>
internal sealed class BasepackDownloadCache : IDisposable
{
    private readonly FileStream _lease;
    internal string Root { get; }

    internal BasepackDownloadCache(string dataRoot, string rawSource, string commit)
    {
        var storage = CompanionStoragePaths.ValidateRoot(dataRoot);
        var parent = CompanionStoragePaths.ManagedPath(storage, "MissionDownloads/BasepackResume");
        Directory.CreateDirectory(parent);
        var identity = Digest(rawSource + "\n" + commit);
        Root = OwnedDirectory(parent, identity, "RE-Basepack-Resume-1\n" + identity, ".lease");
        var leasePath = CompanionStoragePaths.ManagedPath(Root, ".lease");
        _lease = new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (_lease.Length != 0) { _lease.Dispose(); throw new IOException("Unexpected Basepack cache lease; existing data was preserved."); }
    }

    internal long RemainingBytes(IEnumerable<BasepackSoundFile> files)
    {
        long remaining = 0;
        foreach (var file in files)
        {
            var path = Entry(file);
            var length = File.Exists(path) ? new FileInfo(path).Length : 0;
            remaining = checked(remaining + file.Size - Math.Min(file.Size, length));
        }
        return remaining;
    }

    internal async Task<FileStream> OpenVerifiedAsync(HttpClient client, string url, BasepackSoundFile file,
        Action<long> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Entry(file);
        FileStream? output = OpenBytes(path);
        try
        {
            if (output.Length > file.Size || output.Length == file.Size && !await MatchesAsync(output, file, token).ConfigureAwait(false))
            {
                output.Dispose(); output = null;
                Quarantine(path);
                output = OpenBytes(path);
            }
            if (output.Length == file.Size)
            {
                output.Position = 0; progress(file.Size);
                var complete = output; output = null; return complete;
            }
            var offset = output.Length;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Encoded Basepack response cannot be resumed safely.");
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.From != offset || range.To != file.Size - 1 || range.Length != file.Size)
                    throw new InvalidDataException("Basepack Content-Range does not match the pinned file.");
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                // A server may ignore Range. Restart only this owned partial blob, not completed assets.
                offset = 0;
            }
            else throw new InvalidDataException("Unexpected Basepack download response.");
            if (response.Content.Headers.ContentLength is { } size && size != file.Size - offset)
                throw new InvalidDataException("Basepack response length differs from the pinned file.");
            CompanionStoragePaths.RejectLinks(path);
            if (offset == 0) output.SetLength(0);
            using var hash = NewBlobHash(file.Size);
            output.Position = 0;
            var buffer = new byte[81920]; int read;
            while ((read = await output.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
            long total = offset;
            progress(total);
            using var input = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (read > file.Size - total) throw new InvalidDataException("Basepack download exceeds its pinned size.");
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read); total += read; progress(total);
            }
            if (total != file.Size) throw new IOException("Basepack download ended early; partial bytes were retained for retry.");
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(true);
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.BlobSha, StringComparison.OrdinalIgnoreCase))
            {
                output.Dispose(); output = null;
                Quarantine(path);
                throw new InvalidDataException("Basepack download hash mismatch; rejected cache bytes were preserved.");
            }
            output.Position = 0;
            var verified = output; output = null; return verified;
        }
        finally { if (output is not null) await output.DisposeAsync().ConfigureAwait(false); }
    }

    private string Entry(BasepackSoundFile file)
    {
        BasepackSoundUpdateService.ValidatePackagePath(file.Name);
        if (file.SourcePath != "basepack/" + file.Name || file.Size < 0 || file.Size > BasepackSoundUpdateService.MaximumFileBytes ||
            file.BlobSha.Length != 40 || file.BlobSha.Any(value => !Uri.IsHexDigit(value)))
            throw new InvalidDataException("Invalid resumable Basepack identity.");
        var identity = file.SourcePath + "\n" + file.Size.ToString(CultureInfo.InvariantCulture) + "\n" + file.BlobSha.ToLowerInvariant();
        var directory = OwnedDirectory(Root, Digest(identity), "RE-Basepack-Blob-1\n" + identity, "bytes.part");
        return CompanionStoragePaths.ManagedPath(directory, "bytes.part");
    }

    private static FileStream OpenBytes(string path)
    {
        CompanionStoragePaths.RejectLinks(path);
        var stream = new FileStream(path, File.Exists(path) ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
        try { CompanionStoragePaths.RejectLinks(path); return stream; }
        catch { stream.Dispose(); throw; }
    }

    private static async Task<bool> MatchesAsync(FileStream input, BasepackSoundFile file, CancellationToken token)
    {
        using var hash = NewBlobHash(file.Size);
        input.Position = 0;
        var buffer = new byte[81920]; int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(file.BlobSha, StringComparison.OrdinalIgnoreCase);
    }

    private static IncrementalHash NewBlobHash(long size)
    {
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + size.ToString(CultureInfo.InvariantCulture) + "\0"));
        return hash;
    }

    private static void Quarantine(string path)
    {
        CompanionStoragePaths.RejectLinks(path);
        File.Move(path, path + ".rejected-" + Guid.NewGuid().ToString("N"));
    }

    private static string OwnedDirectory(string parent, string name, string identity, string payload)
    {
        var directory = CompanionStoragePaths.ManagedPath(parent, name);
        var expected = Encoding.UTF8.GetBytes(identity);
        if (!Directory.Exists(directory))
        {
            var preparing = CompanionStoragePaths.ManagedPath(parent, ".preparing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(preparing);
            try
            {
                using (var marker = new FileStream(Path.Combine(preparing, "owner.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { marker.Write(expected); marker.Flush(true); }
                using (File.Create(Path.Combine(preparing, payload))) { }
                CompanionStoragePaths.RejectLinks(preparing);
                Directory.Move(preparing, directory);
            }
            finally
            {
                // Never recursively delete a directory, even during interrupted initialization.
                if (Directory.Exists(preparing))
                {
                    CompanionStoragePaths.RejectLinks(preparing);
                    File.Delete(CompanionStoragePaths.ManagedPath(preparing, "owner.txt"));
                    File.Delete(CompanionStoragePaths.ManagedPath(preparing, payload));
                    try { Directory.Delete(preparing, false); } catch (IOException) { }
                }
            }
        }
        var owner = CompanionStoragePaths.ManagedPath(directory, "owner.txt");
        using var input = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != expected.Length) throw new IOException("Foreign Basepack cache metadata was preserved.");
        var actual = new byte[expected.Length]; input.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(expected)) throw new IOException("Basepack cache belongs to another source; existing bytes were preserved.");
        return directory;
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    public void Dispose() => _lease.Dispose();
}
