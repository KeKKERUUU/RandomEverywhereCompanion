using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One button of a choice option and the value it writes into the global.</summary>
public sealed record MissionSettingChoice(string Title, JsonNode? Value, string? Key = null, bool Locked = false);

/// <summary>One option of the settings page of the mission: the global it writes and how it is edited.</summary>
/// <summary>A value shown in the text of a slider: the global, the factor of the unit (m to km) and the decimals the mission shows (tofixed).</summary>
public sealed record MissionSettingParam(string Global, double Factor, int Digits);

public sealed record MissionSettingOption(string Global, string Section, string Kind, string Label, string Tooltip,
    IReadOnlyList<MissionSettingChoice> Choices, double Min, double Max, string Template, IReadOnlyList<MissionSettingParam> Params, string ValueTemplate, JsonNode? Default = null,
    string? LabelKey = null, string? TooltipKey = null, string? SectionKey = null);

/// <summary>
/// The offline mission settings: the catalogue extracted from the settings page of the mission (tools/Extract-MissionSettings.js),
/// the values read from global.json and the edits not yet saved. Nothing is written until the caller saves.
/// </summary>
public sealed class MissionSettingsModel
{
    private readonly Dictionary<string, JsonNode?> _original = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> _edited = new(StringComparer.Ordinal);

    public MissionSettingsModel(IReadOnlyList<MissionSettingOption> options, JsonObject? values)
    {
        Options = options;
        foreach (var option in options)
            if (values is not null && values.TryGetPropertyValue(option.Global, out var value)) _original[option.Global] = value?.DeepClone();
    }

    public IReadOnlyList<MissionSettingOption> Options { get; }

    /// <summary>Issue 153 C06: gives the text of a key in the language of the application (a key of the mission screen texts or one of the application), or null when there is none.</summary>
    public Func<string, string?>? Translate { get; set; }

    /// <summary>The text in the language of the application; the English text of the catalogue when the key is unknown or has no translation.</summary>
    public string Text(string? key, string english)
    {
        if (string.IsNullOrEmpty(key) || Translate is null) return english;
        string? text;
        try { text = Translate(key); } catch (Exception) { text = null; }
        return string.IsNullOrWhiteSpace(text) ? english : text;
    }
    public string SectionText(string section) => Text(Options.FirstOrDefault(o => o.Section == section)?.SectionKey, section);
    public IEnumerable<string> Sections => Options.Select(o => o.Section).Distinct();

    /// <summary>The value shown now: the edit when there is one, otherwise the one in the file, or null when the file has none.</summary>
    public JsonNode? Current(string global) => _edited.TryGetValue(global, out var edit) ? edit : _original.TryGetValue(global, out var original) ? original : Default(global);
    /// <summary>The value the mission gives the global when the file has none (issue 153 C03), or null.</summary>
    public JsonNode? Default(string global) => Options.FirstOrDefault(o => o.Global == global)?.Default;
    /// <summary>The file holds a value that none of the buttons of the option writes (issue 153 C04): shown, never dropped.</summary>
    public bool IsOutsideChoices(MissionSettingOption option)
    {
        if (option.Kind != "choice" || !HasValue(option.Global)) return false;
        var now = Current(option.Global);
        return now is not null && !option.Choices.Any(c => Same(c.Value, now));
    }
    public bool HasValue(string global) => _edited.ContainsKey(global) || _original.ContainsKey(global);

    public void Set(string global, JsonNode? value)
    {
        if (_original.TryGetValue(global, out var original) && Same(original, value)) _edited.Remove(global);
        else _edited[global] = value?.DeepClone();
    }

    /// <summary>The numeric value of an option now, or null when it has none.</summary>
    public double? Number(string global)
    {
        var node = Current(global);
        return node is not null && double.TryParse(node.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>
    /// The text of a slider with its values the way the mission shows them: unit conversion and the decimals of tofixed.
    /// {n:TIME} is a time in seconds shown as minutes and seconds.
    /// </summary>
    public string Describe(MissionSettingOption option)
    {
        if (option.Template.Length == 0) return option.Label;
        return System.Text.RegularExpressions.Regex.Replace(option.ValueTemplate.Length > 0 ? option.ValueTemplate : option.Template, @"\{(\d+)(:TIME)?\}", match =>
        {
            var index = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (index >= option.Params.Count) return match.Value;
            var param = option.Params[index];
            var value = Number(param.Global);
            if (value is null) return "?";
            if (match.Groups[2].Success) { var seconds = (int)Math.Round(value.Value); return (seconds / 60).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", System.Globalization.CultureInfo.InvariantCulture); }
            return (value.Value * param.Factor).ToString("F" + param.Digits, System.Globalization.CultureInfo.InvariantCulture);
        });
    }

    public bool IsDirty => _edited.Count > 0;
    public IReadOnlyDictionary<string, JsonNode?> Changes => _edited;

    /// <summary>The options as they would be after a save: the file values with the edits on top (what a configuration file keeps).</summary>
    public IReadOnlyDictionary<string, JsonNode?> Snapshot()
    {
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var option in Options) if (HasValue(option.Global)) all[option.Global] = Current(option.Global);
        return all;
    }

    /// <summary>Takes the values of a configuration file as edits: they are applied to the file only by a save.</summary>
    public int Load(JsonObject configuration)
    {
        var applied = 0;
        foreach (var option in Options)
            if (configuration.TryGetPropertyValue(option.Global, out var value)) { Set(option.Global, value); applied++; }
        return applied;
    }

    /// <summary>The file now holds the edits: they become the values of the file.</summary>
    public void MarkSaved()
    {
        foreach (var edit in _edited) _original[edit.Key] = edit.Value?.DeepClone();
        _edited.Clear();
    }

    private static bool Same(JsonNode? a, JsonNode? b) => (a?.ToJsonString() ?? "null") == (b?.ToJsonString() ?? "null");

    public static IReadOnlyList<MissionSettingOption> LoadCatalog()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("mission-settings.json")
            ?? throw new InvalidDataException("The mission settings catalogue is missing from the program.");
        var rows = JsonNode.Parse(stream)!.AsArray();
        return rows.Select(row => new MissionSettingOption(
            (string)row!["global"]!, (string)row["section"]!, (string)row["kind"]!, (string)row["label"]!, (string?)row["tooltip"] ?? string.Empty,
            row["choices"] is JsonArray choices
                ? choices.Select(c => new MissionSettingChoice((string)c!["title"]!, c["value"]?.DeepClone(), (string?)c["key"], (bool?)c["locked"] == true)).ToArray()
                : Array.Empty<MissionSettingChoice>(),
            (double?)row["min"] ?? 0, (double?)row["max"] ?? 0,
            (string?)row["template"] ?? string.Empty,
            row["params"] is JsonArray values
                ? values.Select(v => new MissionSettingParam((string)v!["global"]!, (double)v["factor"]!, (int)v["digits"]!)).ToArray()
                : Array.Empty<MissionSettingParam>(),
            (string?)row["valueTemplate"] ?? string.Empty, row["default"]?.DeepClone(), (string?)row["labelKey"], (string?)row["tooltipKey"], (string?)row["sectionKey"])).ToArray();
    }
}
