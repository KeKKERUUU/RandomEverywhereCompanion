using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One line of the voice commands page: a flight phase heading or a command with its phrases and live availability.</summary>
public sealed class SpeechCommandRow(string title, string detail, string id, bool isHeader) : ObservableObject
{
    private bool _available;
    private string _extraText = string.Empty;
    private bool _tested, _detected;
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public string Id { get; } = id;
    public bool IsHeader { get; } = isHeader;
    /// <summary>True while the mission says the command can be used now (the L:HMC_SPEECH_OK_ variable of the contract).</summary>
    public bool Available { get => _available; set => SetProperty(ref _available, value); }
    /// <summary>The phrases the user added to this command (the phrase page), or empty.</summary>
    /// <summary>The green dot of the phrase page: the command was understood in a test and stays marked.</summary>
    public bool Tested { get => _tested; set => SetProperty(ref _tested, value); }
    /// <summary>The command the test of the search detected last.</summary>
    public bool Detected { get => _detected; set => SetProperty(ref _detected, value); }
    public string ExtraText { get => _extraText; set => SetProperty(ref _extraText, value ?? string.Empty); }
}

/// <summary>
/// The "voice commands by flight phase" page (issue 85). The list is drawn from the contract the mission publishes
/// (speech-contract.json: id, phases, description, phrases per language), so the tablet and the Companion never differ.
/// </summary>
public sealed partial class CompanionViewModel
{
    private sealed record SpeechContractAction(string Id, string Description, string[] Phases, Dictionary<string, string[]> Phrases);

    /// <summary>The phases in the order of a flight, as the mission names them in the contract.</summary>
    internal static readonly string[] SpeechPhases = ["before_mission", "flight_to_scene", "approach_landing", "ground_operations", "hoist", "transport", "hospital", "return"];

    private static IReadOnlyList<SpeechContractAction>? _speechContractActions;
    private string _speechCommandSearch = string.Empty;
    private string _speechRowsKey = string.Empty;

    public ObservableCollection<SpeechCommandRow> SpeechCommandRows { get; } = [];
    public string SpeechCommandSearch
    {
        get => _speechCommandSearch;
        set { if (SetProperty(ref _speechCommandSearch, value ?? string.Empty)) RefreshSpeechCommandRows(); }
    }
    public string SpeechCommandsCount => T("C.Speech.Commands.Count", SpeechCommandRows.Count(row => !row.IsHeader));

    private static IReadOnlyList<SpeechContractAction> SpeechContractActions()
    {
        if (_speechContractActions is not null) return _speechContractActions;
        var actions = new List<SpeechContractAction>();
        try
        {
            using var stream = typeof(CompanionViewModel).Assembly.GetManifestResourceStream("speech-contract.json");
            if (stream is not null)
            {
                using var document = JsonDocument.Parse(stream);
                foreach (var item in document.RootElement.GetProperty("actions").EnumerateArray())
                {
                    var phrases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                    if (item.TryGetProperty("phrases", out var table) && table.ValueKind == JsonValueKind.Object)
                        foreach (var language in table.EnumerateObject())
                            phrases[language.Name] = language.Value.EnumerateArray().Select(p => p.GetString() ?? string.Empty).Where(p => p.Length > 0).ToArray();
                    var phases = item.TryGetProperty("phases", out var list) && list.ValueKind == JsonValueKind.Array
                        ? list.EnumerateArray().Select(p => p.GetString() ?? string.Empty).Where(p => p.Length > 0).ToArray() : [];
                    actions.Add(new(item.GetProperty("id").GetString() ?? string.Empty,
                        item.TryGetProperty("description", out var description) ? description.GetString() ?? string.Empty : string.Empty, phases, phrases));
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            actions.Clear(); // an unreadable contract shows an empty page, never an error
        }
        return _speechContractActions = actions;
    }

    /// <summary>Rebuilds the page when the language, the search text or the interface language changed; otherwise only the live availability moves.</summary>
    private void RefreshSpeechCommandRows()
    {
        var language = string.IsNullOrWhiteSpace(_settings.SpeechLanguage) ? "EN" : _settings.SpeechLanguage.ToUpperInvariant();
        var key = language + "|" + _settings.Culture + "|" + _speechCommandSearch.Trim();
        if (key != _speechRowsKey)
        {
            _speechRowsKey = key;
            SpeechCommandRows.Clear();
            var needle = _speechCommandSearch.Trim();
            var actions = SpeechContractActions();
            foreach (var phase in SpeechPhases)
            {
                var group = actions.Where(action => FirstPhase(action) == phase).ToArray();
                var rows = new List<SpeechCommandRow>();
                foreach (var action in group)
                {
                    var phrases = action.Phrases.TryGetValue(language, out var own) ? own : action.Phrases.GetValueOrDefault("EN") ?? [];
                    var phaseNames = string.Join(", ", action.Phases.Select(p => T("C.Speech.Phase." + p)));
                    var text = string.Join(" | ", phrases);
                    var detail = action.Description + " (" + action.Id + "; " + T("C.Speech.Commands.Phases", phaseNames) + ")";
                    if (needle.Length > 0 && !(text + " " + detail).Contains(needle, StringComparison.CurrentCultureIgnoreCase)) continue;
                    rows.Add(new SpeechCommandRow(text, detail, action.Id, false));
                }
                if (rows.Count == 0) continue;
                SpeechCommandRows.Add(new SpeechCommandRow(T("C.Speech.Phase." + phase), string.Empty, string.Empty, true));
                foreach (var row in rows) SpeechCommandRows.Add(row);
            }
            // an action whose phases the app does not know is listed last, never dropped
            var known = new HashSet<string>(SpeechCommandRows.Select(row => row.Id));
            foreach (var action in actions.Where(action => FirstPhase(action) is null))
            {
                var phrases = action.Phrases.TryGetValue(language, out var own) ? own : action.Phrases.GetValueOrDefault("EN") ?? [];
                var text = string.Join(" | ", phrases);
                if (needle.Length > 0 && !(text + " " + action.Description + " " + action.Id).Contains(needle, StringComparison.CurrentCultureIgnoreCase)) continue;
                if (known.Add(action.Id)) SpeechCommandRows.Add(new SpeechCommandRow(text, action.Description + " (" + action.Id + ")", action.Id, false));
            }
            OnPropertyChanged(nameof(SpeechCommandsCount));
            ApplySpeechExtras();
        }
        var available = _speechState.ValueKind == JsonValueKind.Object && _speechState.TryGetProperty("Available", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal) : [];
        foreach (var row in SpeechCommandRows)
            if (!row.IsHeader) row.Available = SpeechFlag("MissionReady") && available.Contains(row.Id);
    }

    private static string? FirstPhase(SpeechContractAction action) => SpeechPhases.FirstOrDefault(phase => action.Phases.Contains(phase));
}
