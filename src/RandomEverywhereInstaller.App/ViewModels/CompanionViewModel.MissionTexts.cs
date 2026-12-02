using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Text.Json;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One language the mission can be cloned into: wanted or not, and what the clone beside the English mission looks like now.</summary>
public sealed class MissionLanguageRow(string code, string name, LanguageOptionViewModel choice) : ObservableObject
{
    private bool _wanted, _hasCopy, _current;
    private string _state = string.Empty, _stateColor = "#9EB5C7", _actionLabel = string.Empty;
    public string Code { get; } = code;
    public string Name { get; } = name;
    /// <summary>Flag and native name, drawn like the program languages of step 1 of the guided setup.</summary>
    public LanguageOptionViewModel Choice { get; } = choice;
    public Action<MissionLanguageRow>? WantedChanged { get; set; }
    /// <summary>Ticked in the guided setup: the program builds the clone when the setup ends, and keeps it up to date.</summary>
    public bool IsWanted { get => _wanted; set { if (SetProperty(ref _wanted, value)) WantedChanged?.Invoke(this); } }
    public bool HasCopy { get => _hasCopy; private set => SetProperty(ref _hasCopy, value); }
    /// <summary>The clone exists and was built from the English mission as it is now.</summary>
    public bool IsCurrent { get => _current; private set => SetProperty(ref _current, value); }
    public string State { get => _state; private set => SetProperty(ref _state, value); }
    public string StateColor { get => _stateColor; private set => SetProperty(ref _stateColor, value); }
    public string ActionLabel { get => _actionLabel; private set => SetProperty(ref _actionLabel, value); }

    public void SetWantedQuiet(bool value) { _wanted = value; OnPropertyChanged(nameof(IsWanted)); }
    public void Show(bool hasCopy, bool current, string state, string stateColor, string actionLabel)
    {
        HasCopy = hasCopy; IsCurrent = current; State = state; StateColor = stateColor; ActionLabel = actionLabel;
    }
}

/// <summary>
/// Mission languages (issue 65): the app clones the installed mission into other languages. Each clone sits in the mission folder with the language code in front of its name
/// (IT everywhere_all.json), the English mission is never changed, and every clone is rebuilt whenever the mission changes. Nothing here waits for the simulator.
/// </summary>
public sealed partial class CompanionViewModel
{
    private MissionTextService? _missionTexts;
    private string _missionTextStatus = string.Empty;
    private readonly Dictionary<string, string> _missionCopyErrors = new(StringComparer.OrdinalIgnoreCase);
    public ObservableCollection<MissionLanguageRow> MissionLanguageRows { get; } = [];
    public ICommand ToggleMissionCopyCommand { get; private set; } = null!;
    /// <summary>The result of the last action on the clones, errors included; empty until one happens.</summary>
    public string MissionTextStatus { get => _missionTextStatus; private set { if (SetProperty(ref _missionTextStatus, value)) OnPropertyChanged(nameof(HasMissionTextStatus)); } }
    public bool HasMissionTextStatus => _missionTextStatus.Length > 0;
    public bool HasMissionScript => MissionScriptPath.Length > 0;
    public bool HasMissionLanguages => MissionLanguageRows.Count > 0;
    /// <summary>The languages ticked, for the summary of the guided setup.</summary>
    public string MissionCopySummary => MissionLanguageRows.Any(row => row.IsWanted)
        ? string.Join(", ", MissionLanguageRows.Where(row => row.IsWanted).Select(row => row.Choice.NativeName))
        : T("C.Setup.Sum.NoCopies");

    private static string ChoiceCode(LanguageOptionViewModel choice) => choice.Culture.Split('-')[0].ToUpperInvariant();

    private string MissionScriptPath => MissionFolderPath.Length > 0 && File.Exists(Path.Combine(MissionFolderPath, MissionTextService.ScriptName))
        ? Path.Combine(MissionFolderPath, MissionTextService.ScriptName) : string.Empty;

    private MissionTextService MissionTexts => _missionTexts ??= new MissionTextService(DataStoragePath);

    private void InitializeMissionTexts()
    {
        ToggleMissionCopyCommand = new AsyncRelayCommandWithParameter<MissionLanguageRow>(ToggleMissionCopyAsync, row => !IsBusy && HasMissionScript && row is not null);
        RefreshMissionTextLanguages();
    }

    /// <summary>One row per language file: the program languages first, then the languages the user added.</summary>
    private void RefreshMissionTextLanguages()
    {
        MissionTextLanguageFile[] found;
        try { found = MissionTexts.Languages().Where(language => !language.Language.Equals("EN", StringComparison.OrdinalIgnoreCase)).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { found = []; }
        var wanted = new HashSet<string>(_settings.MissionCopyLanguages, StringComparer.OrdinalIgnoreCase);
        // Earlier versions kept one screen language and one clone in a folder of its own: both join the list of clones.
        if (_settings.MissionTextLanguage.Length > 0 && !_settings.MissionTextLanguage.Equals("EN", StringComparison.OrdinalIgnoreCase)) wanted.Add(_settings.MissionTextLanguage);
        var script = MissionScriptPath;
        if (script.Length > 0) { try { foreach (var copy in MissionTexts.Copies(script, MissionTexts.Languages())) wanted.Add(copy.Language); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
        var ordered = found.OrderBy(language => Languages.ToList().FindIndex(option => ChoiceCode(option) == language.Language) is var index && index >= 0 ? index : int.MaxValue)
            .ThenBy(language => language.Language, StringComparer.Ordinal).ToArray();
        MissionLanguageRows.Clear();
        foreach (var language in ordered)
        {
            var known = Languages.FirstOrDefault(option => ChoiceCode(option).Equals(language.Language, StringComparison.OrdinalIgnoreCase));
            var row = new MissionLanguageRow(language.Language, language.Name, known ?? new LanguageOptionViewModel(language.Language, language.Name, string.Empty, string.Empty));
            row.SetWantedQuiet(wanted.Contains(language.Language));
            row.WantedChanged = OnMissionLanguageWanted;
            MissionLanguageRows.Add(row);
        }
        SaveWantedMissionLanguages();
        RefreshMissionLanguageStates();
        OnPropertiesChanged(nameof(HasMissionScript), nameof(HasMissionLanguages), nameof(MissionCopySummary));
    }

    private void OnMissionLanguageWanted(MissionLanguageRow row)
    {
        SaveWantedMissionLanguages();
        RefreshMissionLanguageStates();
        OnPropertyChanged(nameof(MissionCopySummary));
    }

    private void SaveWantedMissionLanguages()
    {
        var wanted = MissionLanguageRows.Where(row => row.IsWanted).Select(row => row.Code).ToArray();
        // A language file that is not on this computer any more keeps its place in the list of wanted clones.
        var kept = _settings.MissionCopyLanguages.Where(code => MissionLanguageRows.All(row => !row.Code.Equals(code, StringComparison.OrdinalIgnoreCase)));
        var all = wanted.Concat(kept).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (all.SequenceEqual(_settings.MissionCopyLanguages) && _settings.MissionTextLanguage == "EN") return;
        _settings.MissionCopyLanguages = all; _settings.MissionTextLanguage = "EN"; _store.Save(_settings);
    }

    private void RefreshMissionLanguageStates()
    {
        var script = MissionScriptPath;
        IReadOnlyList<MissionTextCopy> copies;
        try { copies = script.Length > 0 ? MissionTexts.Copies(script, MissionTexts.Languages()) : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { copies = []; }
        foreach (var row in MissionLanguageRows)
        {
            var copy = copies.FirstOrDefault(item => item.Language.Equals(row.Code, StringComparison.OrdinalIgnoreCase));
            if (_missionCopyErrors.TryGetValue(row.Code, out var error)) row.Show(copy is not null, false, T("C.Texts.RowFailed", error), "#F46D75", T("C.Texts.Create"));
            else if (copy is { Current: true }) row.Show(true, true, T("C.Texts.RowCurrent"), "#38D985", T("C.Texts.Remove"));
            else if (copy is not null) row.Show(true, false, T("C.Texts.RowStale"), "#E2BD7D", T("C.Texts.Create"));
            else row.Show(false, false, T(row.IsWanted ? "C.Texts.RowPending" : "C.Texts.RowNotCreated"), "#9EB5C7", T("C.Texts.Create"));
        }
    }

    private MissionTextLanguageFile? FindMissionTextLanguage(string code) =>
        MissionTexts.Languages().FirstOrDefault(language => language.Language.Equals(code, StringComparison.OrdinalIgnoreCase));

    private async Task ToggleMissionCopyAsync(MissionLanguageRow? row)
    {
        var script = MissionScriptPath;
        if (row is null || script.Length == 0) return;
        var remove = row.IsCurrent;
        await ExecuteAsync(async () =>
        {
            row.SetWantedQuiet(!remove);
            SaveWantedMissionLanguages();
            if (!remove) await MissionTexts.RefreshManifestAsync().ConfigureAwait(true);
            var (result, indexError) = await Task.Run(() =>
            {
                var done = remove ? MissionTexts.Remove(script, row.Code) : MissionTexts.Create(script, row.Code, FindMissionTextLanguage(row.Code));
                var index = done.Outcome is MissionTextOutcome.Applied or MissionTextOutcome.Removed ? MissionTexts.RefreshIndex(script) : null;
                return (done, index);
            }).ConfigureAwait(true);
            if (result.Outcome == MissionTextOutcome.WriteFailed) _missionCopyErrors[row.Code] = MissionWriteError(result); else _missionCopyErrors.Remove(row.Code);
            ShowMissionTextResult(row, result, indexError);
            if (result.Outcome is MissionTextOutcome.Applied or MissionTextOutcome.Removed) NoteMissionChanged();
        }).ConfigureAwait(true);
        OnPropertyChanged(nameof(MissionCopySummary));
    }

    private string MissionWriteError(MissionTextOutcomeResult result) =>
        result.TargetChange is { } change ? ErrorTitle(change) : result.Error ?? string.Empty;

    private void ShowMissionTextResult(MissionLanguageRow row, MissionTextOutcomeResult result, string? indexError)
    {
        var message = string.Empty;
        var color = "#38D985";
        switch (result.Outcome)
        {
            case MissionTextOutcome.Applied when result.Status is { } status:
                message = T("C.Texts.Done", row.Name, status.Applied, status.Untranslated);
                Detail = status.Rejected > 0 ? T("C.Texts.Rejected", status.Rejected) + Environment.NewLine + status.Detail : status.Mission;
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write($"[INFO] Mission copy {status.Language} built: mission={status.Mission}; texts={status.Applied}; untranslated={status.Untranslated}; refused={status.Rejected}");
                break;
            case MissionTextOutcome.Removed: message = T("C.Texts.Removed", row.Name); break;
            case MissionTextOutcome.NothingToDo: message = T("C.Texts.NoCopy", row.Name); break;
            case MissionTextOutcome.ManifestMissing: message = T("C.Texts.NoManifest"); color = "#F46D75"; break;
            case MissionTextOutcome.LanguageMissing: message = T("C.Texts.NoLanguage", row.Name); color = "#F46D75"; break;
            case MissionTextOutcome.WriteFailed: message = T("C.Texts.WriteFailed", row.Name, MissionWriteError(result)); color = "#F46D75"; break;
            default: message = T("C.Texts.NoScript"); color = "#F46D75"; break;
        }
        if (indexError is not null) { message += " " + T("C.Texts.IndexFailed", indexError); color = "#F46D75"; }
        Status = message; StatusColor = color; MissionTextStatus = message;
        RefreshMissionLanguageStates();
    }

    /// <summary>
    /// Builds the clones that are wanted and missing, and builds again the ones older than the English mission (a mission installed or updated). Runs quietly after an inventory
    /// refresh and at the end of the guided setup; an error stays on the row of its language and in the diagnostics, and is tried again next time.
    /// </summary>
    private async Task ReapplyMissionTextAsync()
    {
        var script = MissionScriptPath;
        if (script.Length == 0) { RefreshMissionLanguageStates(); return; }
        var wanted = MissionLanguageRows.Where(row => row.IsWanted).Select(row => row.Code).ToArray();
        try
        {
            string? indexError = null;
            var changed = false;
            if (wanted.Length > 0)
            {
                await MissionTexts.RefreshManifestAsync().ConfigureAwait(true);
                var results = await Task.Run(() =>
                {
                    var service = MissionTexts;
                    var languages = service.Languages();
                    var built = new List<(string Code, MissionTextOutcomeResult Result)>();
                    foreach (var code in wanted)
                    {
                        if (service.Copies(script, languages).Any(copy => copy.Language.Equals(code, StringComparison.OrdinalIgnoreCase) && copy.Current)) continue;
                        built.Add((code, service.Create(script, code, FindMissionTextLanguage(code))));
                    }
                    return built;
                }).ConfigureAwait(true);
                foreach (var (code, result) in results)
                {
                    if (result.Outcome == MissionTextOutcome.Applied) { _missionCopyErrors.Remove(code); changed = true; }
                    else _missionCopyErrors[code] = result.Outcome == MissionTextOutcome.WriteFailed ? MissionWriteError(result) : T(result.Outcome == MissionTextOutcome.ManifestMissing ? "C.Texts.NoManifest" : "C.Texts.NoLanguage", code);
                }
            }
            if (changed || await Task.Run(() => MissionTexts.NeedsIndexRefresh(script)).ConfigureAwait(true))
                indexError = await Task.Run(() => MissionTexts.RefreshIndex(script)).ConfigureAwait(true);
            if (indexError is not null) { Status = T("C.Texts.IndexFailed", indexError); StatusColor = "#F46D75"; MissionTextStatus = Status; }
            else if (changed) { MissionTextStatus = T("C.Texts.Rebuilt"); NoteMissionChanged(); }
            foreach (var pair in _missionCopyErrors) System.Diagnostics.Trace.TraceWarning("Mission copy {0}: {1}", pair.Key, pair.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Mission copies could not be updated: {0}", error);
            MissionTextStatus = T("C.Texts.WriteFailed", string.Join(", ", wanted), ErrorTitle(error));
        }
        RefreshMissionLanguageStates();
    }
}
