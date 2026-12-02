using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

/// <summary>One on-screen text of the mission: the key, its kind (text, title, link, set_message, modal, button), the English text and every place of the mission script that holds it.</summary>
public sealed record MissionTextField(string Key, string Kind, string English, int MaxLength, IReadOnlyList<string> Paths)
{
    /// <summary>Modals use a font without accented letters: their text is folded to ASCII.</summary>
    public bool IsModal => Kind.Equals("modal", StringComparison.OrdinalIgnoreCase);
    /// <summary>Every field is folded to ASCII except set_message, which Andrew's raw UTF-8 tests confirm renders accents (E8 of 2026-11-22: "Schl??ssel" on the home page).</summary>
    public bool IsLang => Kind.Equals("lang", StringComparison.OrdinalIgnoreCase);
    public bool NeedsAscii => !Kind.Equals("set_message", StringComparison.OrdinalIgnoreCase); // rule of 2026-11-22: text, title, link, button and modal rows show UTF-8 accents as "??" in the simulator (E8 DE); only set_message is confirmed to render them
}

/// <summary>ui-texts.json, published by the mission next to everywhere_all.json: the fields the screen language may replace.</summary>
public sealed record MissionTextManifest(int Version, string Mission, IReadOnlyList<MissionTextField> Fields);

/// <summary>A language file: the translated texts by key.</summary>
public sealed record MissionTextLanguageFile(string Language, string Name, IReadOnlyDictionary<string, string> Texts);

/// <summary>What a language file lacks against a manifest: keys it does not carry and translations the patcher would refuse (placeholders, maximum length, characters).</summary>
public sealed record MissionTextCoverage(IReadOnlyList<string> Missing, IReadOnlyList<string> Refused);

public sealed record MissionTextPatchResult(byte[] Content, int Applied, int Untranslated, IReadOnlyList<string> Rejected);

/// <summary>
/// Replaces the on-screen strings of the mission script with a language file. Only the string values named by the manifest paths and still equal to the English text are replaced;
/// every other byte of the script stays as it was. A translation whose placeholders differ from the English, that is too long or that cannot be written is refused and the English kept.
/// </summary>
public static partial class MissionTextPatcher
{
    public const int SupportedManifestVersion = 1;

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex PlaceholderPattern();

    private static readonly JsonSerializerOptions RawUtf8 = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static MissionTextManifest ParseManifest(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var version = root.TryGetProperty("version", out var v) && v.TryGetInt32(out var number) ? number : 0;
        if (version != SupportedManifestVersion) throw new InvalidDataException("Unsupported screen text manifest version: " + version);
        var fields = new List<MissionTextField>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("fields").EnumerateArray())
        {
            var key = item.GetProperty("key").GetString() ?? "";
            if (key.Length == 0 || !keys.Add(key)) throw new InvalidDataException("Empty or repeated screen text key: " + key);
            var paths = item.GetProperty("paths").EnumerateArray().Select(path => path.GetString() ?? "").ToArray();
            if (paths.Length == 0 || paths.Any(path => !path.StartsWith('/'))) throw new InvalidDataException("Invalid paths for screen text " + key);
            fields.Add(new(key, item.TryGetProperty("kind", out var kind) ? kind.GetString() ?? "text" : "text", item.GetProperty("en").GetString() ?? "",
                item.TryGetProperty("max", out var max) && max.TryGetInt32(out var length) ? length : 0, paths));
        }
        return new(version, root.TryGetProperty("mission", out var mission) ? mission.GetString() ?? "" : "", fields);
    }

    public static MissionTextLanguageFile ParseLanguageFile(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        // Shape first: a file with a wrong-typed member is expected invalid data, never an InvalidOperationException from the accessors.
        JsonElement nameElement = default;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("language", out var languageElement) || languageElement.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("texts", out var textsElement) || textsElement.ValueKind != JsonValueKind.Object
            || root.TryGetProperty("name", out nameElement) && nameElement.ValueKind != JsonValueKind.String && nameElement.ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("The language file does not have the expected shape.");
        var code = (languageElement.GetString() ?? "").Trim().ToUpperInvariant();
        if (code.Length != 2 || !code.All(c => c is >= 'A' and <= 'Z')) throw new InvalidDataException("The language code must be two letters.");
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in textsElement.EnumerateObject())
        {
            if (entry.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw new InvalidDataException("The translation of " + entry.Name + " is not text.");
            texts[entry.Name] = entry.Value.GetString() ?? "";
        }
        return new(code, nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() ?? code : code, texts);
    }

    /// <summary>Accented letters and symbols to plain ASCII for the modals; null when something cannot be folded.</summary>
    public static string? FoldToAscii(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (c < 128) { builder.Append(c); continue; }
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            var mapped = SymbolToAscii(c);
            if (mapped is null) return null;
            builder.Append(mapped);
        }
        return builder.ToString();
    }

    private static string? SymbolToAscii(char c) => c switch
    {
        'ß' => "ss", 'æ' => "ae", 'Æ' => "AE", 'œ' => "oe", 'Œ' => "OE", 'ø' => "o", 'Ø' => "O",
        '€' => "EUR", '°' => "deg", '–' or '—' or '−' => "-", '‘' or '’' or '′' => "'",
        '“' or '”' or '«' or '»' or '″' => "\"", '…' => "...", ' ' => " ", '×' => "x", '¿' or '¡' => "", '·' or '•' => "-",
        _ => null
    };

    /// <summary>
    /// Hype Operations Center indexes a mission file with JavaScript btoa(), which throws on any character above U+00FF
    /// (oe ligature, curly quotes, ellipsis, dashes, euro): the whole file is then skipped and the mission vanishes from the tablet,
    /// while HPG's own Update Mission Index.cmd lets it through. Accents up to U+00FF stay; the rest is folded, or null when it cannot be.
    /// </summary>
    public static string? FoldForIndexers(string text)
    {
        if (text.All(c => c <= '\u00FF')) return text;
        var builder = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c <= '\u00FF') { builder.Append(c); continue; }
            var mapped = SymbolToAscii(c);
            if (mapped is null) return null;
            builder.Append(mapped);
        }
        return builder.ToString();
    }

    private static readonly string[] LanguageCodes = ["EN", "DE", "FR", "IT", "ES", "NL", "PL"];

    /// <summary>The text to write for a field, or null with the reason when the translation is refused.</summary>
    public static string? Accept(MissionTextField field, string? translated, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(translated)) return null;
        var text = translated;
        // Issue 116: the lang field holds the language code the mission reports to the Companion, never a word.
        if (field.IsLang && !LanguageCodes.Contains(text.Trim(), StringComparer.Ordinal)) { reason = field.Key + ": the language field takes a code (EN, DE, FR, IT, ES, NL, PL)"; return null; }
        if (field.NeedsAscii)
        {
            text = FoldToAscii(text);
            if (text is null) { reason = field.Key + ": a character of the text cannot be written without accents"; return null; }
        }
        else
        {
            text = FoldForIndexers(text);
            if (text is null) { reason = field.Key + ": a character above U+00FF cannot be written, Hype Operations Center would skip the mission"; return null; }
        }
        if (!PlaceholderPattern().Matches(field.English).Select(m => m.Value).Order(StringComparer.Ordinal)
                .SequenceEqual(PlaceholderPattern().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal), StringComparer.Ordinal))
        { reason = field.Key + ": the placeholders differ from the English text"; return null; }
        if (field.MaxLength > 0 && text.Length > field.MaxLength) { reason = field.Key + ": " + text.Length + " characters, the maximum is " + field.MaxLength; return null; }
        if (text.Any(char.IsControl)) { reason = field.Key + ": control characters are not allowed"; return null; }
        return text;
    }

    /// <summary>Coverage gate: every manifest key must be translated and accepted. Debug rows and checklist rows may stay English on purpose, so a key present with the English text counts as covered.</summary>
    public static MissionTextCoverage Coverage(MissionTextManifest manifest, MissionTextLanguageFile language)
    {
        var missing = new List<string>();
        var refused = new List<string>();
        foreach (var field in manifest.Fields)
        {
            if (!language.Texts.TryGetValue(field.Key, out var translated)) { missing.Add(field.Key); continue; }
            // REL-07: an empty or blank value is not a translation (Patch leaves it untranslated), so it is a gap, not a pass.
            if (string.IsNullOrWhiteSpace(translated) && !string.IsNullOrWhiteSpace(field.English)) { missing.Add(field.Key); continue; }
            if (Accept(field, translated, out var reason) is null && reason.Length > 0) refused.Add(reason);
        }
        return new(missing, refused);
    }

    /// <summary>Patches a copy of the pristine mission script. The pristine bytes are never changed.</summary>
    public static MissionTextPatchResult Patch(byte[] pristine, MissionTextManifest manifest, MissionTextLanguageFile language)
    {
        var rejected = new List<string>();
        var wanted = new Dictionary<string, (MissionTextField Field, string Text)>(StringComparer.Ordinal);
        var untranslated = 0;
        foreach (var field in manifest.Fields)
        {
            if (!language.Texts.TryGetValue(field.Key, out var translated)) { untranslated++; continue; }
            var accepted = Accept(field, translated, out var reason);
            if (accepted is null) { untranslated++; if (reason.Length > 0) rejected.Add(reason); continue; }
            if (accepted == field.English) continue;
            foreach (var path in field.Paths) wanted[path] = (field, accepted);
        }
        var edits = new List<(int Start, int End, byte[] Bytes)>();
        if (wanted.Count > 0) Scan(pristine, wanted, edits, rejected);
        var output = new MemoryStream(pristine.Length + 4096);
        var position = 0;
        foreach (var (start, end, bytes) in edits.OrderBy(edit => edit.Start))
        {
            output.Write(pristine, position, start - position);
            output.Write(bytes);
            position = end;
        }
        output.Write(pristine, position, pristine.Length - position);
        return new(output.ToArray(), edits.Count, untranslated, rejected);
    }

    private static void Scan(byte[] bytes, Dictionary<string, (MissionTextField Field, string Text)> wanted, List<(int, int, byte[])> edits, List<string> rejected)
    {
        var frames = new List<Frame>();
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    frames[^1].Property = reader.GetString() ?? "";
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    frames.RemoveAt(frames.Count - 1);
                    break;
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    Begin(frames);
                    frames.Add(new Frame(reader.TokenType == JsonTokenType.StartArray));
                    break;
                case JsonTokenType.String:
                    Begin(frames);
                    if (wanted.Count == 0) break;
                    var pointer = Pointer(frames);
                    if (!wanted.TryGetValue(pointer, out var target)) break;
                    if (reader.GetString() != target.Field.English) { rejected.Add(target.Field.Key + ": " + pointer + " no longer holds the English text, left as it is"); break; }
                    edits.Add(((int)reader.TokenStartIndex, (int)reader.BytesConsumed, JsonSerializer.SerializeToUtf8Bytes(target.Text, RawUtf8)));
                    break;
                default:
                    Begin(frames);
                    break;
            }
        }
    }

    private static void Begin(List<Frame> frames)
    {
        if (frames.Count > 0 && frames[^1].IsArray) frames[^1].Index++;
    }

    private static string Pointer(List<Frame> frames)
    {
        var builder = new StringBuilder();
        foreach (var frame in frames)
            builder.Append('/').Append(frame.IsArray ? frame.Index.ToString(CultureInfo.InvariantCulture) : frame.Property.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
        return builder.ToString();
    }

    private sealed class Frame(bool isArray)
    {
        public bool IsArray { get; } = isArray;
        public int Index { get; set; } = -1;
        public string Property { get; set; } = "";
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
