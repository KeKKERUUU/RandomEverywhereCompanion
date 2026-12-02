using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>A screen-language file the mission repository publishes, compared with the one the program uses now.</summary>
public sealed record MissionLanguageUpdate(string Code, string File, long Size, string Sha256, int Keys, string? InstalledSha256, int InstalledKeys, string Version = "", string InstalledVersion = "")
{
    public bool IsNew => InstalledSha256 is null;
}

/// <summary>
/// The screen languages (uitexts/DE.json, FR.json, IT.json) follow the mission, not the program (issue 95). The mission repository publishes them and
/// lists them in the "updates.languages" block of ui-texts.json; this service offers the ones that differ from the file in use and installs them in
/// the Languages folder of the program data, which already wins over the files shipped with the program. The shipped files stay the offline fallback.
/// Identity of a file: SHA-256 of its text without the byte order mark and with LF line ends, so a checkout with CRLF is the same file.
/// </summary>
public sealed class MissionTextLanguageUpdateService(MissionTextService texts, HttpClient? client = null) : IDisposable
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private readonly HttpClient _client = client ?? new HttpClient(new GuardedHttpClientHandler { AllowAutoRedirect = true, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly bool _ownsClient = client is null;
    private readonly Uri _root = new("https://raw.githubusercontent.com/" + UpdateIndexService.Repository + "/main/");

    /// <summary>SHA-256 (lower case hex) of the text of a language file as the mission publishes it: no BOM, LF line ends.</summary>
    public static string ContentHash(ReadOnlySpan<byte> content)
    {
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF) content = content[3..];
        var text = Encoding.UTF8.GetString(content).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string Text(byte[] content) => Encoding.UTF8.GetString(content).TrimStart('\uFEFF');

    /// <summary>The language file in use for a code: the one the user or an update put in Languages, else the one shipped with the program.</summary>
    public string? FileInUse(string code, string? shippedFolder = null)
    {
        var own = Path.Combine(texts.LanguagesFolder, code + ".json");
        if (File.Exists(own)) return own;
        var shipped = Path.Combine(shippedFolder ?? Path.Combine(AppContext.BaseDirectory, "uitexts"), code + ".json");
        return File.Exists(shipped) ? shipped : null;
    }

    /// <summary>The published languages that differ from the file in use. A file the program has with more keys than the published one is newer than the repository and is not replaced.</summary>
    public IReadOnlyList<MissionLanguageUpdate> Pending(UpdateIndex? index, string? shippedFolder = null)
    {
        var pending = new List<MissionLanguageUpdate>();
        if (index?.Languages is not { Count: > 0 } published) return pending;
        foreach (var language in published)
        {
            string? installedHash = null; var installedKeys = 0;
            if (FileInUse(language.Code, shippedFolder) is { } path)
            {
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    installedHash = ContentHash(bytes);
                    installedKeys = MissionTextPatcher.ParseLanguageFile(Text(bytes)).Texts.Count;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException) { installedHash = null; installedKeys = 0; }
            }
            if (installedHash == language.Sha256) continue;
            if (installedHash is not null && language.Keys > 0 && installedKeys > language.Keys) continue;
            pending.Add(new(language.Code, language.File, language.Size, language.Sha256, language.Keys, installedHash, installedKeys, language.Version, installedHash is null ? string.Empty : RecordedVersion(language.Code, installedHash)));
        }
        return pending;
    }

    /// <summary>Downloads, verifies and installs one language file. Nothing is written unless size, hash, format and language code are right.</summary>
    public async Task InstallAsync(MissionLanguageUpdate update, CancellationToken token)
    {
        var uri = new Uri(_root, update.File);
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes) throw new InvalidDataException("The language file is too large.");
        await using var stream = await ResponseBody.OpenAsync(response.Content, token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaximumBytes) throw new InvalidDataException("The language file is too large.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (!ContentHash(bytes).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(update.Code + ": the downloaded language file does not match its published SHA-256.");
        var parsed = MissionTextPatcher.ParseLanguageFile(Text(bytes));
        if (!parsed.Language.Equals(update.Code, StringComparison.Ordinal) || parsed.Texts.Count == 0)
            throw new InvalidDataException(update.Code + ": the language file is not the published language.");
        Directory.CreateDirectory(texts.LanguagesFolder);
        var target = Path.Combine(texts.LanguagesFolder, update.Code + ".json");
        var temporary = target + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
        File.Move(temporary, target, true);
        RecordVersion(update.Code, update.Sha256, update.Version);
    }

    private string VersionsFile => Path.Combine(texts.LanguagesFolder, "versions.json");

    private Dictionary<string, string[]> ReadVersions()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(VersionsFile)) ?? []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>The mission build an installed language file was published with: known only for a file this program installed (the version is kept with the hash of that file).</summary>
    private string RecordedVersion(string code, string hash) =>
        ReadVersions().TryGetValue(code, out var entry) && entry is { Length: 2 } && entry[0] == hash && entry[1] is not null ? entry[1] : string.Empty;

    private void RecordVersion(string code, string hash, string version)
    {
        try
        {
            var all = ReadVersions(); all[code] = [hash, version];
            File.WriteAllText(VersionsFile, JsonSerializer.Serialize(all));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* the version is a label only: the translation itself is installed */ }
    }

    /// <summary>The version of every published language: installed (the file in use is the published one, or one this program installed) and published. An index without versions gives empty ones.</summary>
    public IReadOnlyList<(string Code, string Installed, string Published)> Versions(UpdateIndex? index, string? shippedFolder = null)
    {
        var list = new List<(string, string, string)>();
        if (index?.Languages is not { Count: > 0 } published) return list;
        foreach (var language in published)
        {
            var installed = string.Empty;
            if (FileInUse(language.Code, shippedFolder) is { } path)
            {
                try
                {
                    var hash = ContentHash(File.ReadAllBytes(path));
                    installed = hash == language.Sha256 ? language.Version : RecordedVersion(language.Code, hash);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { installed = string.Empty; }
            }
            list.Add((language.Code, installed, language.Version));
        }
        return list;
    }

    public void Dispose() { if (_ownsClient) _client.Dispose(); }
}
