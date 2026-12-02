using System.Text.Json;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record MissionTextStatus(string Language, string Mission, int Applied, int Untranslated, int Rejected, string? Detail);

public enum MissionTextOutcome { Applied, Removed, NothingToDo, MissionMissing, ManifestMissing, LanguageMissing, WriteFailed }

/// <param name="Error">The reason when the outcome is <see cref="MissionTextOutcome.WriteFailed"/>: the file or the index could not be written.</param>
public sealed record MissionTextOutcomeResult(MissionTextOutcome Outcome, MissionTextStatus? Status, string? Error = null)
{
    public PackagePathException? TargetChange { get; private init; }

    internal static MissionTextOutcomeResult WriteFailure(Exception error) =>
        new(MissionTextOutcome.WriteFailed, null, error.Message) { TargetChange = PackagePathException.FindTargetChange(error) };
}

/// <summary>A language copy of the mission found beside the English script, and whether it was built from the script as it is now.</summary>
public sealed record MissionTextCopy(string Language, string Path, bool Current);

/// <summary>
/// Builds screen-language clones of the installed mission. The English script is never touched: each clone sits in the same folder with the language code in front of its
/// file name ("IT everywhere_all.json") and of its title, and is built again from the English script whenever that one changes (a mission update).
/// Nothing here depends on the simulator: the files are plain JSON, and a file the simulator holds open is reported as an error, never skipped.
/// </summary>
public sealed partial class MissionTextService(string dataRoot)
{
    private readonly string _folder = Path.Combine(dataRoot, "UiTexts");
    public const string ManifestName = "ui-texts.json";
    public const string ScriptName = "everywhere_all.json";

    /// <summary>Where updated and user-added language files live; they win over the files shipped with the program.</summary>
    public string LanguagesFolder => Path.Combine(_folder, "Languages");

    private string PristinePath => Path.Combine(_folder, "everywhere_all.pristine.json");
    private string LegacyStatePath => Path.Combine(_folder, "state.json");
    private string CopiesPath => Path.Combine(_folder, "copies.json");

    private sealed record Copy(string Language, string SourceSha256, string PatchedSha256, string Mission, int Applied, int Untranslated, int Rejected, string Path, string? TextsSha256 = null, bool IndexerFoldingApplied = false);
    private sealed record CopyState(List<Copy> Copies, List<string>? PendingIndexes = null);
    private sealed record LegacyState(string Language, string PristineSha256, string PatchedSha256, string Mission, int Applied, int Untranslated, int Rejected, string? CopyPath = null);

    /// <summary>Where the clone of a language lives: the mission folder, the file named after the English script with the language code in front.</summary>
    public static string CopyPath(string missionFile, string language)
    {
        var code = language.ToUpperInvariant();
        if (code.Length != 2 || !code.All(c => c is >= 'A' and <= 'Z')) throw new InvalidDataException("The language code must be two letters.");
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(missionFile))!, code + " " + ScriptName);
    }

    /// <summary>The same script with the language code in front of its title and after its id, so the simulator lists it as a second mission.</summary>
    internal static byte[] Retitle(byte[] script, string language)
    {
        var code = System.Text.Encoding.UTF8.GetBytes(language.ToUpperInvariant());
        // Only the "title" and "id" members of the root object, found with the JSON reader (never a nested object that happens to come first);
        // every other byte of the script is kept as it is.
        var offset = script.Length >= 3 && script[0] == 0xEF && script[1] == 0xBB && script[2] == 0xBF ? 3 : 0;
        int titleAt = -1, idEnd = -1;
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(script.AsSpan(offset));
            while (reader.Read())
            {
                if (reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray && reader.CurrentDepth >= 1) { reader.Skip(); continue; }
                if (reader.TokenType != System.Text.Json.JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var name = reader.GetString();
                if (!reader.Read()) break;
                if (reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray) { reader.Skip(); continue; }
                if (name is not ("title" or "id") || reader.TokenType != System.Text.Json.JsonTokenType.String) continue;
                var start = offset + (int)reader.TokenStartIndex + 1; var end = offset + (int)reader.BytesConsumed - 1;
                if (name == "title" && titleAt < 0) titleAt = start;
                else if (name == "id" && idEnd < 0 && end > start) idEnd = end;
                if (titleAt >= 0 && idEnd >= 0) break;
            }
        }
        catch (System.Text.Json.JsonException error) { throw new InvalidDataException("The mission script is not valid JSON.", error); }
        using var output = new MemoryStream(script.Length + 2 * code.Length + 1);
        var inserts = new SortedDictionary<int, byte[]>();
        if (titleAt >= 0) inserts[titleAt] = [.. code, (byte)' '];
        if (idEnd >= 0) inserts[idEnd] = code;
        var position = 0;
        foreach (var (at, bytes) in inserts) { output.Write(script, position, at - position); output.Write(bytes); position = at; }
        output.Write(script, position, script.Length - position);
        return output.ToArray();
    }

    /// <summary>The manifest published by the mission: beside the script first, then the copy kept by the program.</summary>
    public string? FindManifest(string missionFile)
    {
        var beside = Path.Combine(Path.GetDirectoryName(missionFile) ?? "", ManifestName);
        var kept = Path.Combine(_folder, ManifestName);
        return File.Exists(beside) ? beside : File.Exists(kept) ? kept : null;
    }

    public const string ManifestUrl = "https://raw.githubusercontent.com/davierosoft/HEMS-random-everywhere-mission/main/" + ManifestName;

    /// <summary>
    /// The mission package does not carry the manifest, so it is read from the mission repository and kept by the program. A failed download leaves the copy already kept
    /// (or none). Returns whether a usable manifest is now available.
    /// </summary>
    public async Task<bool> RefreshManifestAsync(HttpClient? client = null, string? url = null, CancellationToken token = default)
    {
        var own = client is null;
        client ??= new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var text = await client.GetStringAsync(url ?? ManifestUrl, token).ConfigureAwait(false);
            MissionTextPatcher.ParseManifest(text);
            Directory.CreateDirectory(_folder);
            var kept = Path.Combine(_folder, ManifestName);
            var temporary = kept + ".tmp";
            await File.WriteAllTextAsync(temporary, text, new System.Text.UTF8Encoding(false), token).ConfigureAwait(false);
            File.Move(temporary, kept, true);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException)
        {
            return File.Exists(Path.Combine(_folder, ManifestName));
        }
        finally { if (own) client.Dispose(); }
    }

    /// <summary>Language files shipped with the program and the ones the user added.</summary>
    public IReadOnlyList<MissionTextLanguageFile> Languages(string? shippedFolder = null)
    {
        var found = new Dictionary<string, MissionTextLanguageFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { shippedFolder ?? Path.Combine(AppContext.BaseDirectory, "uitexts"), Path.Combine(_folder, "Languages") })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                try { var language = MissionTextPatcher.ParseLanguageFile(File.ReadAllText(file)); found[language.Language] = language; }
                catch (Exception error) when (error is IOException or InvalidDataException or JsonException or KeyNotFoundException or UnauthorizedAccessException or InvalidOperationException) { }
            }
        }
        return found.Values.OrderBy(language => language.Language, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The clones that exist beside the English script, each marked current when it was built from the script as it is now.</summary>
    public IReadOnlyList<MissionTextCopy> Copies(string missionFile, IEnumerable<MissionTextLanguageFile>? languageFiles = null)
    {
        using var lease = AcquireCopies();
        RecoverCopies(missionFile);
        if (!File.Exists(missionFile)) return [];
        var english = MissionTextPatcher.Sha256(File.ReadAllBytes(missionFile));
        var result = new List<MissionTextCopy>();
        // A clone is also out of date when the language file it was built from has changed (a corrected translation): the file hash is kept with it.
        var languages = (languageFiles ?? []).ToDictionary(language => language.Language, TextsHash, StringComparer.OrdinalIgnoreCase);
        foreach (var copy in ReadState().Copies.Where(item => BelongsTo(item, missionFile)).OrderBy(item => item.Language, StringComparer.Ordinal))
        {
            if (!File.Exists(copy.Path)) continue;
            byte[] bytes;
            try { bytes = File.ReadAllBytes(copy.Path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { result.Add(new(copy.Language, copy.Path, false)); continue; }
            result.Add(new(copy.Language, copy.Path, copy.SourceSha256 == english && copy.PatchedSha256 == MissionTextPatcher.Sha256(bytes)
                // Older receipts can match both hashes even when a translated ligature
                // still breaks btoa. UTF-8 lead bytes C4 and above exceed Latin-1.
                && (copy.IndexerFoldingApplied || bytes.AsSpan().IndexOfAnyInRange((byte)0xC4, byte.MaxValue) < 0)
                && (!languages.TryGetValue(copy.Language, out var texts) || copy.TextsSha256 == texts)));
        }
        return result;
    }

    private static string TextsHash(MissionTextLanguageFile file) =>
        MissionTextPatcher.Sha256(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", file.Texts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))));

    /// <summary>Builds (or builds again) the clone of one language from the English script.</summary>
    public MissionTextOutcomeResult Create(string missionFile, string language, MissionTextLanguageFile? file)
    {
        if (string.IsNullOrWhiteSpace(missionFile)) return new(MissionTextOutcome.MissionMissing, null);
        try
        {
            if (!File.Exists(missionFile) && !Directory.Exists(RecoveryFolder(missionFile)))
                return new(MissionTextOutcome.MissionMissing, null);
            if (file is null) return new(MissionTextOutcome.LanguageMissing, null);
            if (!language.Equals(file.Language, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Requested language differs from the language file.");
            using var lease = AcquireCopies();
            RecoverCopies(missionFile);
            var pinned = PhysicalScript(missionFile);
            if (!File.Exists(pinned)) return new(MissionTextOutcome.MissionMissing, null);
            var manifestPath = FindManifest(pinned);
            if (manifestPath is null) return new(MissionTextOutcome.ManifestMissing, null);
            MigrateLegacy(missionFile, pinned);
            var english = File.ReadAllBytes(pinned);
            var manifest = MissionTextPatcher.ParseManifest(File.ReadAllText(manifestPath));
            var result = MissionTextPatcher.Patch(english, manifest, file);
            var content = Retitle(result.Content, file.Language);
            var path = CopyPath(missionFile, file.Language);
            var state = ReadState();
            state.Copies.RemoveAll(item => item.Language.Equals(file.Language, StringComparison.OrdinalIgnoreCase) && BelongsTo(item, missionFile));
            state.Copies.Add(new(file.Language, MissionTextPatcher.Sha256(english), MissionTextPatcher.Sha256(content), manifest.Mission, result.Applied, result.Untranslated, result.Rejected.Count, path, TextsHash(file), IndexerFoldingApplied: true));
            state = WithPendingIndex(state, missionFile);
            ChangeCopy(missionFile, pinned, file.Language, content, state, MissionTextPatcher.Sha256(english));
            CompleteLegacyMigration(missionFile, pinned);
            return new(MissionTextOutcome.Applied, new(file.Language, manifest.Mission, result.Applied, result.Untranslated, result.Rejected.Count, string.Join(Environment.NewLine, result.Rejected.Take(40))));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException)
        {
            return MissionTextOutcomeResult.WriteFailure(error);
        }
    }

    /// <summary>Deletes the clone of one language; the English script stays as it is.</summary>
    public MissionTextOutcomeResult Remove(string missionFile, string language)
    {
        try
        {
            using var lease = AcquireCopies();
            RecoverCopies(missionFile);
            var pinned = PhysicalScript(missionFile);
            MigrateLegacy(missionFile, pinned);
            var path = CopyPath(missionFile, language);
            var state = ReadState();
            var known = state.Copies.RemoveAll(item => item.Language.Equals(language, StringComparison.OrdinalIgnoreCase) && BelongsTo(item, missionFile)) > 0;
            var existed = File.Exists(path);
            if (existed || known) ChangeCopy(missionFile, pinned, language, null, WithPendingIndex(state, missionFile), null);
            CompleteLegacyMigration(missionFile, pinned, language);
            return new(existed || known ? MissionTextOutcome.Removed : MissionTextOutcome.NothingToDo, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return MissionTextOutcomeResult.WriteFailure(error);
        }
    }

    /// <summary>After a mission update the clones are older than the English script: each one that is not current is built again. Empty when there was nothing to do.</summary>
    public IReadOnlyList<MissionTextOutcomeResult> UpdateAll(string missionFile, Func<string, MissionTextLanguageFile?> find, IEnumerable<MissionTextLanguageFile>? languages = null)
    {
        if (!File.Exists(missionFile)) return [];
        try { using var lease = AcquireCopies(); RecoverCopies(missionFile); MigrateLegacy(missionFile, PhysicalScript(missionFile)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return [MissionTextOutcomeResult.WriteFailure(error)]; }
        // A clone the update removed from the folder is built again too: the program, not the installer, owns these files.
        var current = Copies(missionFile, languages).Where(copy => copy.Current).Select(copy => copy.Language).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ReadState().Copies.Where(copy => BelongsTo(copy, missionFile)).Select(copy => copy.Language).Where(language => !current.Contains(language)).Order(StringComparer.Ordinal)
            .Select(language => Create(missionFile, language, find(language))).ToArray();
    }

    /// <summary>Earlier versions patched the English script in place, or kept one clone in a folder of its own: both are undone so the clones are built beside the script.</summary>
    private void MigrateLegacy(string missionFile, string pinned)
    {
        if (!File.Exists(LegacyStatePath)) return;
        LegacyState? old;
        try { old = JsonSerializer.Deserialize<LegacyState>(File.ReadAllText(LegacyStatePath)); }
        catch (JsonException error) { throw new IOException("Corrupt legacy mission-copy state; retained.", error); }
        if (old is { CopyPath: null } && File.Exists(PristinePath) && File.Exists(pinned) && MissionTextPatcher.Sha256(File.ReadAllBytes(pinned)) == old.PatchedSha256)
        {
            var pristine = File.ReadAllBytes(PristinePath);
            if (MissionTextPatcher.Sha256(pristine) != old.PristineSha256) throw new IOException("Legacy pristine backup is corrupt; files retained.");
            RunCopyTransaction(missionFile, pinned, null, (journal, available) => journal.WriteBytes("legacy-english", pristine, available));
        }
        // Do not remove the old translated copy before its replacement commits.
        // Cleanup gets its own durable originals; a failed new write leaves the
        // old copy/state available for retry.
    }

    /// <summary>
    /// The simulator lists missions from the generated index, so a clone added or removed needs it built again. Works with the simulator running.
    /// Returns null when the index is written, otherwise the reason it could not be.
    /// </summary>
    public static string? RefreshMissionIndex(string missionFile)
    {
        // Community\package\hpgmission\RANDOM AND EVERYWHERE\everywhere_all.json
        var community = Directory.GetParent(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(missionFile))))!)?.FullName;
        if (community is null) return "The Community folder could not be found from the mission folder.";
        try { Installer.MissionIndexGenerator.Generate(community, CancellationToken.None); return null; }
        catch (Core.Installer.InstallerException error) { return error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.Message; }
    }

    private CopyState ReadState()
    {
        try
        {
            if (!File.Exists(CopiesPath)) return new([]);
            var state = JsonSerializer.Deserialize<CopyState>(File.ReadAllText(CopiesPath));
            if (state?.Copies is null) throw new IOException("Invalid mission-copy state; existing evidence was retained.");
            if (state.Copies.Any(copy => copy is null || string.IsNullOrWhiteSpace(copy.Language) ||
                string.IsNullOrWhiteSpace(copy.Path) || !Path.IsPathFullyQualified(copy.Path) ||
                string.IsNullOrWhiteSpace(copy.SourceSha256) || string.IsNullOrWhiteSpace(copy.PatchedSha256)))
                throw new IOException("Invalid mission-copy record; existing evidence was retained.");
            if (state.PendingIndexes?.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) == true)
                throw new IOException("Invalid mission-index retry state; existing evidence was retained.");
            return state;
        }
        catch (JsonException error) { throw new IOException("Corrupt mission-copy state; existing evidence was retained.", error); }
    }

    private static bool BelongsTo(Copy copy, string missionFile) =>
        Path.GetFullPath(copy.Path).Equals(CopyPath(missionFile, copy.Language), StringComparison.OrdinalIgnoreCase);

}
