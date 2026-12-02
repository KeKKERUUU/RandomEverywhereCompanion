using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One extra phrase of the user, listed under the voice commands so it can be removed.</summary>
public sealed record SpeechExtraRow(string ActionId, string Title, string Phrase);

/// <summary>
/// The phrase page of the voice commands. "Say it": the user says a command, sees the words Windows understood (for example "host app"
/// for "hoist up") and saves them as an extra phrase of that command. "Test": the user says a command and the page shows whether it is
/// understood (the green dot stays on). The phrases live in the voice runtime, beside the settings; the mission never sees words, only
/// the command codes of the contract.
/// </summary>
public sealed partial class CompanionViewModel
{
    private Dictionary<string, string[]> _speechExtras = [];
    private string _speechExtrasLanguage = string.Empty;
    private string _speechPendingAction = string.Empty, _speechPendingTitle = string.Empty, _speechPendingPhrase = string.Empty, _speechPhraseStatus = string.Empty;
    private readonly HashSet<string> _speechTested = new(StringComparer.Ordinal);
    private string _speechDetected = string.Empty;

    public ObservableCollection<SpeechExtraRow> SpeechExtraRows { get; } = [];
    public ICommand DictateSpeechPhraseCommand { get; private set; } = null!;
    public ICommand TestSpeechPhraseCommand { get; private set; } = null!;
    public ICommand AddSpeechPhraseCommand { get; private set; } = null!;
    public ICommand DiscardSpeechPhraseCommand { get; private set; } = null!;
    public ICommand RemoveSpeechPhraseCommand { get; private set; } = null!;

    public bool HasSpeechPending => _speechPendingAction.Length > 0;
    public bool HasSpeechExtras => SpeechExtraRows.Count > 0;
    public bool HasSpeechPhraseStatus => _speechPhraseStatus.Length > 0;
    /// <summary>"Windows understood this for:" (shown in bold) and the command it is for (shown in another colour).</summary>
    public string SpeechPendingLabel => T("C.Speech.Phrases.Pending");
    public string SpeechPendingCommand => _speechPendingTitle;
    public string SpeechPhraseStatus => _speechPhraseStatus;
    /// <summary>The words the recognizer understood; the user may correct them before saving.</summary>
    public string SpeechPendingPhrase
    {
        get => _speechPendingPhrase;
        set { if (SetProperty(ref _speechPendingPhrase, value ?? string.Empty)) RefreshCommands(); }
    }

    private void InitializeSpeechPhrases()
    {
        InitializeSpeechCalibration();
        DictateSpeechPhraseCommand = new AsyncRelayCommandWithParameter<string>(DictateSpeechPhraseAsync, _ => !IsBusy && !_speechCalibrationActive);
        TestSpeechPhraseCommand = new AsyncRelayCommandWithParameter<string>(TestSpeechPhraseAsync, _ => !IsBusy && !_speechCalibrationActive);
        CompareSpeechCommand = new AsyncRelayCommand(CompareSpeechAsync, () => !IsBusy && !_speechCalibrationActive);
        AddSpeechPhraseCommand = new AsyncRelayCommand(AddSpeechPhraseAsync, () => !IsBusy && !_speechCalibrationActive && HasSpeechPending && SpeechPendingPhrase.Trim().Length > 0);
        DiscardSpeechPhraseCommand = new RelayCommand(() => SetSpeechPending(string.Empty, string.Empty, string.Empty), () => HasSpeechPending);
        RemoveSpeechPhraseCommand = new AsyncRelayCommandWithParameter<SpeechExtraRow>(RemoveSpeechPhraseAsync, row => !IsBusy && !_speechCalibrationActive && row is not null);
    }

    private string SpeechLanguageCode => string.IsNullOrWhiteSpace(_settings.SpeechLanguage) ? "EN" : _settings.SpeechLanguage.ToUpperInvariant();

    /// <summary>The first phrase of a command in the chosen language: how the pilot knows it.</summary>
    private string SpeechActionTitle(string actionId)
    {
        var action = SpeechContractActions().FirstOrDefault(item => item.Id == actionId);
        if (action is null) return actionId;
        var phrases = action.Phrases.TryGetValue(SpeechLanguageCode, out var own) ? own : action.Phrases.GetValueOrDefault("EN") ?? [];
        return phrases.FirstOrDefault() ?? actionId;
    }

    private void SetSpeechPending(string actionId, string title, string phrase)
    {
        _speechPendingAction = actionId; _speechPendingTitle = title; _speechPendingPhrase = phrase;
        OnPropertiesChanged(nameof(HasSpeechPending), nameof(SpeechPendingLabel), nameof(SpeechPendingCommand), nameof(SpeechPendingPhrase));
        RefreshCommands();
    }

    private void SetSpeechPhraseStatus(string text)
    {
        _speechPhraseStatus = text;
        OnPropertiesChanged(nameof(SpeechPhraseStatus), nameof(HasSpeechPhraseStatus));
    }

    /// <summary>Reads the phrases of the chosen language from the runtime and shows them on the page.</summary>
    internal async Task LoadSpeechExtrasAsync()
    {
        try
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var language = SpeechLanguageCode;
            var state = await _runtime!.RequestAsync("speech-phrases", new { Language = language }).ConfigureAwait(true);
            var extras = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (state.TryGetProperty("Extras", out var table) && table.ValueKind == JsonValueKind.Object)
                foreach (var item in table.EnumerateObject())
                    extras[item.Name] = item.Value.EnumerateArray().Select(phrase => phrase.GetString() ?? string.Empty).Where(phrase => phrase.Length > 0).ToArray();
            _speechExtras = extras; _speechExtrasLanguage = language;
            ApplySpeechExtras();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or FileNotFoundException) { }
    }

    /// <summary>Puts on the rows what the phrase page knows: the user's phrases, the green test dot, the detected command.</summary>
    private void ApplySpeechExtras()
    {
        var current = _speechExtrasLanguage == SpeechLanguageCode;
        SpeechExtraRows.Clear();
        foreach (var row in SpeechCommandRows.Where(row => !row.IsHeader))
        {
            var own = current && _speechExtras.TryGetValue(row.Id, out var phrases) ? phrases : [];
            row.ExtraText = own.Length == 0 ? string.Empty : T("C.Speech.Phrases.Mine") + ": " + string.Join(" | ", own);
            row.Tested = _speechTested.Contains(row.Id);
            row.Detected = row.Id == _speechDetected;
        }
        if (current)
            foreach (var pair in _speechExtras.OrderBy(pair => SpeechActionTitle(pair.Key), StringComparer.CurrentCultureIgnoreCase))
                foreach (var phrase in pair.Value) SpeechExtraRows.Add(new SpeechExtraRow(pair.Key, SpeechActionTitle(pair.Key), phrase));
        OnPropertyChanged(nameof(HasSpeechExtras));
    }

    private void RestartSpeechForPhrases()
    {
        // the grammar is built at the start: the commands recognizer restarts at the next tick with the new phrases
        if (SpeechEnabled) _speechRetryAt = DateTime.MinValue;
        _speechRunning = false;
        NotifySpeech();
    }

    private object SpeechListenPayload() => new
    {
        Language = SpeechLanguageCode,
        Culture = SpeechCultureForPayload(),
        MinConfidence = _settings.SpeechMinConfidence,
        Engine = SpeechEngineKind,
        EngineModel = SpeechEngineKind == "whisper" ? "ggml-" + SpeechWhisperModelSetting + "-q5_1.bin" : string.Empty,
        Seconds = 8,
        MicDevice = _settings.SpeechMicDevice,
        MicVolume = _settings.SpeechMicVolume,
        AutoVolume = _settings.SpeechAutoVolume
    };

    private Task DictateSpeechPhraseAsync(string? actionId) => ExecuteAsync(async () =>
    {
        if (string.IsNullOrEmpty(actionId)) return;
        var title = SpeechActionTitle(actionId);
        SetSpeechPending(string.Empty, string.Empty, string.Empty);
        await EnsureRuntimeAsync().ConfigureAwait(true);
        SetSpeechPhraseStatus(T("C.Speech.Phrases.Listening", title));
        var heard = await _runtime!.RequestAsync("speech-dictate", SpeechListenPayload()).ConfigureAwait(true);
        var text = heard.TryGetProperty("Text", out var value) ? value.GetString() ?? string.Empty : string.Empty;
        var error = heard.TryGetProperty("Error", out var failure) ? failure.GetString() ?? string.Empty : string.Empty;
        if (text.Length > 0) { SetSpeechPending(actionId, title, text); SetSpeechPhraseStatus(string.Empty); }
        else SetSpeechPhraseStatus(error switch { "silence" or "" => T("C.Speech.Phrases.Silence"), "nodata" => T("C.Speech.Phrases.NoAudio"), _ => T("C.Speech.Phrases.Failed", error) });
    });

    /// <summary>
    /// Says whether a command is understood. With a command (the row's Test button) the dot of that row stays green when it was understood;
    /// without one (the Test button of the search) any command counts, the list narrows to it and it is highlighted.
    /// </summary>
    private Task TestSpeechPhraseAsync(string? actionId) => ExecuteAsync(async () =>
    {
        var forCommand = !string.IsNullOrEmpty(actionId);
        SetSpeechPending(string.Empty, string.Empty, string.Empty);
        await EnsureRuntimeAsync().ConfigureAwait(true);
        SetSpeechPhraseStatus(forCommand ? T("C.Speech.Phrases.Listening", SpeechActionTitle(actionId!)) : T("C.Speech.Phrases.ListeningAny"));
        var result = await _runtime!.RequestAsync("speech-test", SpeechListenPayload()).ConfigureAwait(true);
        var text = result.TryGetProperty("Text", out var textValue) ? textValue.GetString() ?? string.Empty : string.Empty;
        var error = result.TryGetProperty("Error", out var failure) ? failure.GetString() ?? string.Empty : string.Empty;
        var detected = result.TryGetProperty("Action", out var actionValue) ? actionValue.GetString() ?? string.Empty : string.Empty;
        var accepted = result.TryGetProperty("Accepted", out var acceptedValue) && acceptedValue.ValueKind == JsonValueKind.True;
        var heardPercent = result.TryGetProperty("Confidence", out var confidenceValue) && confidenceValue.ValueKind == JsonValueKind.Number ? (int)Math.Round(confidenceValue.GetDouble() * 100) : 0;
        var neededPercent = result.TryGetProperty("Needed", out var neededValue) && neededValue.ValueKind == JsonValueKind.Number ? (int)Math.Round(neededValue.GetDouble() * 100) : 0;
        string windows;
        if (error == "not installed") windows = T("C.Speech.Phrases.NotInstalled", SpeechEngineName(SpeechEngineKind));
        else if (error == "nodata") windows = T("C.Speech.Phrases.NoAudio");
        else if (error.Length > 0 && error != "silence") windows = T("C.Speech.Phrases.Failed", error);
        else if (text.Length == 0) windows = T("C.Speech.Phrases.Silence");
        else if (detected.Length == 0) windows = T("C.Speech.Phrases.TestUnknown", text, heardPercent);
        else if (!accepted) windows = T("C.Speech.Phrases.TestWeak", text, heardPercent, neededPercent);
        else if (forCommand && detected != actionId) windows = T("C.Speech.Phrases.TestOther", SpeechActionTitle(detected));
        else
        {
            windows = T("C.Speech.Phrases.TestOk", SpeechActionTitle(detected));
            _speechTested.Add(detected);
            if (!forCommand)
            {
                _speechDetected = detected;
                SpeechCommandSearch = NormalizeHeard(text); // narrows the list to the detected command; the rows are rebuilt and marked
            }
            ApplySpeechExtras();
        }
        SetSpeechPhraseStatus(windows);
    });

    // ---- the comparison of the engines (small, hidden until the user opens it) ----
    private string _speechCompareText = string.Empty;
    public string SpeechCompareText { get => _speechCompareText; private set { if (SetProperty(ref _speechCompareText, value)) OnPropertyChanged(nameof(HasSpeechCompare)); } }
    public bool HasSpeechCompare => _speechCompareText.Length > 0;
    public ICommand CompareSpeechCommand { get; private set; } = null!;

    /// <summary>One listening, every installed engine of the speech language recognizes it: one line each (what it heard, the command it means, how sure, how long).</summary>
    private Task CompareSpeechAsync() => ExecuteAsync(async () =>
    {
        SpeechCompareText = T("C.Speech.Compare.Listening");
        await EnsureRuntimeAsync().ConfigureAwait(true);
        var result = await _runtime!.RequestAsync("speech-test", new { Language = SpeechLanguageCode, Culture = SpeechCultureForPayload(), MinConfidence = _settings.SpeechMinConfidence, Compare = true, Seconds = 8, MicDevice = _settings.SpeechMicDevice, MicVolume = _settings.SpeechMicVolume, AutoVolume = _settings.SpeechAutoVolume }).ConfigureAwait(true);
        var lines = new List<string>();
        var error = result.TryGetProperty("Error", out var failure) ? failure.GetString() ?? string.Empty : string.Empty;
        var text = result.TryGetProperty("Text", out var textValue) ? textValue.GetString() ?? string.Empty : string.Empty;
        var percent = result.TryGetProperty("Confidence", out var confidenceValue) && confidenceValue.ValueKind == JsonValueKind.Number ? (int)Math.Round(confidenceValue.GetDouble() * 100) : 0;
        var culture = result.TryGetProperty("Culture", out var cultureValue) ? cultureValue.GetString() ?? string.Empty : string.Empty;
        if (error == "nodata") { SpeechCompareText = T("C.Speech.Phrases.NoAudio"); return; }
        lines.Add(text.Length == 0 ? T("C.Speech.Compare.Failed", "Windows " + culture, T("C.Speech.Phrases.Silence")) : T("C.Speech.Compare.Windows", culture, text, percent));
        if (result.TryGetProperty("Engines", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
            {
                string Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
                int Number(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
                var model = Field("Model").Replace("ggml-", string.Empty);
                var failed = Field("Error");
                if (failed.Length > 0) { lines.Add(T("C.Speech.Compare.Failed", model, failed)); continue; }
                var similarity = item.TryGetProperty("Similarity", out var closeness) && closeness.ValueKind == JsonValueKind.Number ? (int)Math.Round(closeness.GetDouble() * 100) : 0;
                var phrase = Field("Phrase");
                lines.Add(T("C.Speech.Compare.Line", model, Field("Text"), phrase.Length == 0 ? "-" : phrase, similarity, Number("RunMs")));
            }
        SpeechCompareText = string.Join(Environment.NewLine, lines);
    });

    private static string NormalizeHeard(string text) => string.Join(' ', text.Split([' ', ',', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries));

    private Task AddSpeechPhraseAsync() => ExecuteAsync(async () =>
    {
        var actionId = _speechPendingAction;
        var requested = _speechPendingPhrase;
        await EnsureRuntimeAsync().ConfigureAwait(true);
        var result = await _runtime!.RequestAsync("speech-phrase-add", new { Language = SpeechLanguageCode, Action = actionId, Phrase = requested }).ConfigureAwait(true);
        var code = result.TryGetProperty("Code", out var codeValue) ? codeValue.GetString() ?? string.Empty : string.Empty;
        var phrase = result.TryGetProperty("Phrase", out var phraseValue) ? phraseValue.GetString() ?? string.Empty : requested;
        var other = result.TryGetProperty("Other", out var otherValue) ? otherValue.GetString() ?? string.Empty : string.Empty;
        var message = code switch
        {
            "added" => T("C.Speech.Phrases.Added", phrase),
            "exists" => T("C.Speech.Phrases.Exists"),
            "conflict" => T("C.Speech.Phrases.Conflict", SpeechActionTitle(other)),
            "empty" => T("C.Speech.Phrases.Empty"),
            "too_long" => T("C.Speech.Phrases.TooLong"),
            "limit" => T("C.Speech.Phrases.Limit"),
            _ => T("C.Speech.Phrases.Unknown")
        };
        SetSpeechPhraseStatus(message);
        if (code is not ("added" or "exists")) return; // a refusal keeps the text so the user can change it
        SetSpeechPending(string.Empty, string.Empty, string.Empty);
        await LoadSpeechExtrasAsync().ConfigureAwait(true);
        if (code == "added") RestartSpeechForPhrases();
    });

    private Task RemoveSpeechPhraseAsync(SpeechExtraRow? row) => ExecuteAsync(async () =>
    {
        if (row is null) return;
        await EnsureRuntimeAsync().ConfigureAwait(true);
        _ = await _runtime!.RequestAsync("speech-phrase-remove", new { Language = SpeechLanguageCode, Action = row.ActionId, Phrase = row.Phrase }).ConfigureAwait(true);
        SetSpeechPhraseStatus(T("C.Speech.Phrases.Removed"));
        await LoadSpeechExtrasAsync().ConfigureAwait(true);
        RestartSpeechForPhrases();
    });
}
