using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>Downloads only a bounded public MP3 sample, never a model or executable.</summary>
internal static partial class PiperPreviewSample
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    [GeneratedRegex(@"^([a-z]{2,3})_([A-Z]{2})-([A-Za-z0-9_]+)-(x_low|low|medium|high)$", RegexOptions.CultureInvariant)]
    private static partial Regex VoiceKey();

    internal static Uri? Address(string? key)
    {
        if (key is null || key.Length > 160) return null;
        var match = VoiceKey().Match(key);
        if (!match.Success) return null;
        return new Uri($"https://rhasspy.github.io/piper-samples/samples/{match.Groups[1].Value}/{match.Groups[1].Value}_{match.Groups[2].Value}/{match.Groups[3].Value}/{match.Groups[4].Value}/speaker_0.mp3");
    }

    internal static async Task<byte[]> DownloadAsync(string key, CancellationToken token, HttpMessageHandler? handler = null)
    {
        var uri = Address(key) ?? throw new InvalidDataException("Invalid preview key.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        token = deadline.Token;
        using var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if ((int)response.StatusCode is < 200 or >= 300 || response.Content.Headers.ContentLength > MaximumBytes)
            throw new InvalidDataException("Preview response exceeds its limit or redirects elsewhere.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > MaximumBytes) throw new InvalidDataException("Preview exceeds its size limit.");
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        if (bytes.Length < 3 || !(bytes.AsSpan(0, 3).SequenceEqual("ID3"u8) || (bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0)))
            throw new InvalidDataException("The server did not return an MP3 sample.");
        return bytes;
    }
}
