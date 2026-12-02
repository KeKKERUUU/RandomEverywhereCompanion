using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// Voice commands for the mission buttons. The recognition, the push-to-talk polling and the mailbox protocol with the mission live in the
/// voice runtime; this part owns the consent, the settings, the language choice and the feedback the pilot sees.
/// </summary>
public sealed partial class CompanionViewModel
{
    private DispatcherTimer? _speechTimer;
    private bool _speechRunning, _speechStarting, _speechPolling;
    private DateTime _speechRetryAt = DateTime.MinValue;
    private JsonElement _speechState;
    private string _speechError = string.Empty;
    private CompanionChoice? _speechLanguage;

    public ObservableCollection<CompanionChoice> SpeechLanguages { get; } = [];
    /// <summary>One list for the recognizer: Windows (one entry per installed recognizer of the language), Vosk and Whisper.</summary>
    public ObservableCollection<CompanionChoice> SpeechEngines { get; } = [];
    private CompanionChoice? _speechEngine;
    private bool _loadingRecognizers;
    private string[] _speechInstalledCultures = [];
    private readonly Dictionary<string, (bool Installed, long Size, string Name)> _speechModels = [];
    public ICommand ToggleSpeechCommand { get; private set; } = null!;
    public ICommand LearnPttCommand { get; private set; } = null!;
    public ICommand ClearPttCommand { get; private set; } = null!;
    public ICommand InstallSpeechModelCommand { get; private set; } = null!;
    public ICommand RemoveSpeechModelCommand { get; private set; } = null!;
    public ICommand OpenSpeechOptionsCommand { get; private set; } = null!;

    /// <summary>On only after the user turned it on and confirmed the microphone consent.</summary>
    public bool SpeechEnabled => _settings.SpeechEnabled && _settings.SpeechConsent && !SpeechNeedsTraining;
    public string SpeechAction => SpeechNeedsTraining ? T("C.Speech.Badge.Train") : T(SpeechEnabled ? "C.Speech.Disable" : "C.Speech.Enable");
    public string PttDisplay => _settings.PttKind == "joy" ? T("C.Speech.JoystickBinding", _settings.PttDevice + 1, _settings.PttButton + 1)
        : _settings.PttKind == "none" || string.IsNullOrWhiteSpace(_settings.PttName) ? T("C.Speech.PttNone") : _settings.PttName;
    public CompanionChoice? SpeechLanguage
    {
        get => _speechLanguage;
        set
        {
            if (value is null || !SetProperty(ref _speechLanguage, value)) return;
            if (!string.Equals(_settings.SpeechLanguage, value.Id, StringComparison.Ordinal))
            {
                _settings.SpeechLanguage = value.Id;
                // Issue 150 C01: a stored recognizer culture of another language (en-GB under language IT) must not outlive the change.
                if (!_settings.SpeechCulture.StartsWith(value.Id.ToLowerInvariant() + "-", StringComparison.OrdinalIgnoreCase)) _settings.SpeechCulture = string.Empty;
                _store.Save(_settings);
                if (SpeechEnabled) _speechRetryAt = DateTime.MinValue; // restart with the new grammar at the next tick
                _speechRunning = false;
                RebuildSpeechEngines();
                SetSpeechPending(string.Empty, string.Empty, string.Empty);
                _speechTested.Clear(); _speechDetected = string.Empty; SetSpeechPhraseStatus(string.Empty);
                if (_runtime is { IsStarted: true }) _ = LoadSpeechExtrasAsync(); // otherwise the options page loads them when it opens
                else ApplySpeechExtras();
            }
        }
    }

    private string SpeechField(string name) => _speechState.ValueKind == JsonValueKind.Object && _speechState.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    private bool SpeechFlag(string name) => _speechState.ValueKind == JsonValueKind.Object && _speechState.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public bool SpeechActive => SpeechEnabled && _speechRunning;
    public bool HasSpeechBadge => SpeechEnabled || _speechCalibrationActive || (SpeechNeedsTraining && _settings.SpeechEnabled);

    // ---- microphone: device, volume, automatic volume, level bar ----
    public ObservableCollection<CompanionChoice> SpeechMicrophones { get; } = [];
    private CompanionChoice? _speechMic;
    private bool _loadingMics;
    public CompanionChoice? SpeechMic
    {
        get => _speechMic;
        set
        {
            if (value is null || !SetProperty(ref _speechMic, value) || _loadingMics) return;
            if (string.Equals(_settings.SpeechMicDevice, value.Id, StringComparison.Ordinal)) return;
            _settings.SpeechMicDevice = value.Id; _store.Save(_settings);
            if (SpeechEnabled) { _speechRetryAt = DateTime.MinValue; _speechRunning = false; } // the new device opens at the next tick
        }
    }
    // Never chosen by the user: the Windows recognizer, or Vosk when Windows has no recognizer for the language.
    private string SpeechEngineKind => _settings.SpeechEngine is "vosk" or "whisper" or "dtw" ? _settings.SpeechEngine
        : _settings.SpeechEngine.Length == 0 && _speechCapsKnown && !_speechInstalledCultures.Any(name => name.StartsWith(SpeechLanguageCode.ToLowerInvariant() + "-", StringComparison.OrdinalIgnoreCase)) ? "vosk" : "windows";
    private bool _speechCapsKnown;
    public bool SpeechHasConfidence => SpeechEngineKind != "dtw";
    public bool SpeechShowModelPanel => SpeechEngineKind is "vosk" or "whisper";
    private string SpeechModelId => SpeechEngineKind == "whisper" ? "whisper-" + (_settings.SpeechWhisperModel == "tiny" ? "tiny" : "base") : (SpeechEngineKind is "vosk" or "dtw") ? "vosk-" + SpeechLanguageCode.ToLowerInvariant() : string.Empty;
    private (bool Installed, long Size, string Name) SpeechModelInfo => _speechModels.TryGetValue(SpeechModelId, out var info) ? info : (false, 0, string.Empty);
    public bool SpeechModelInstalled => SpeechModelInfo.Installed;
    public string SpeechInstallLabel => T(SpeechModelInstalled ? "C.Speech.Model.Repair" : "C.Speech.Model.Install");
    public string SpeechInstallHint => T(SpeechModelInstalled ? "C.Speech.Model.RepairHint" : "C.Speech.Model.InstallHint");
    /// <summary>The wizard and the options hold the same choice: the recognizer kind, and the Whisper model.</summary>
    public string SpeechEngineSetting => SpeechEngineKind;
    public string SpeechWhisperModelSetting => _settings.SpeechWhisperModel == "tiny" ? "tiny" : "base";

    /// <summary>Which recognizer listens to the voice commands: a Windows recognizer, Vosk (light) or Whisper (accurate, heavier).</summary>
    public CompanionChoice? SpeechEngine
    {
        get => _speechEngine;
        set
        {
            if (value is null || !SetProperty(ref _speechEngine, value) || _loadingRecognizers) return;
            var kind = value.Id.StartsWith("windows", StringComparison.Ordinal) ? "windows" : value.Id.StartsWith("whisper", StringComparison.Ordinal) ? "whisper" : value.Id;
            var culture = kind == "windows" ? (value.Id.Length > 8 ? value.Id[8..] : string.Empty) : _settings.SpeechCulture;
            var model = kind == "whisper" ? (value.Id == "whisper-tiny" ? "tiny" : "base") : _settings.SpeechWhisperModel;
            if (string.Equals(_settings.SpeechEngine, kind, StringComparison.Ordinal) && string.Equals(_settings.SpeechCulture, culture, StringComparison.Ordinal) && string.Equals(_settings.SpeechWhisperModel, model, StringComparison.Ordinal)) return;
            _settings.SpeechEngine = kind; _settings.SpeechCulture = culture; _settings.SpeechWhisperModel = model; _store.Save(_settings);
            RestartSpeechForEngine();
        }
    }
    private void RestartSpeechForEngine()
    {
        if (SpeechEnabled) _speechRetryAt = DateTime.MinValue; // restart with the other recognizer at the next tick
        else if (_speechRunning) _ = StopSpeechAsync(); // the voice print engine without a trained command switches the commands off
        _speechRunning = false;
        SpeechEngineChanged();
        RefreshCalibration();
        if (SpeechEngineKind == "dtw") _ = RefreshSpeechTrainingAsync();
    }
    private void SpeechEngineChanged() => OnPropertiesChanged(nameof(SpeechEngineLine), nameof(SpeechShowModelPanel), nameof(SpeechModelInstalled), nameof(SpeechInstallLabel), nameof(SpeechInstallHint), nameof(SpeechEngineSetting), nameof(SpeechHasConfidence), nameof(SpeechWhisperModelSetting), nameof(SetupEngine), nameof(SetupEngineText));

    private string SpeechEngineName(string id) => T(id == "dtw" ? "C.Speech.Engine.Dtw" : id == "whisper" ? "C.Speech.Engine.Whisper" : id == "vosk" ? "C.Speech.Engine.Vosk" : "C.Speech.Engine.Windows");
    private string SpeechEngineDetail(string id) => T(id == "dtw" ? "C.Speech.Engine.DtwHint" : id == "whisper" ? "C.Speech.Engine.WhisperHint" : id == "vosk" ? "C.Speech.Engine.VoskHint" : "C.Speech.Engine.WindowsHint");
    private void RebuildSpeechEngines()
    {
        var prefix = SpeechLanguageCode.ToLowerInvariant() + "-";
        _loadingRecognizers = true;
        try
        {
            SpeechEngines.Clear();
            var cultures = _speechInstalledCultures.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (cultures.Length == 0) SpeechEngines.Add(new CompanionChoice("windows", SpeechEngineName("windows"), SpeechEngineDetail("windows")));
            foreach (var name in cultures) SpeechEngines.Add(new CompanionChoice("windows:" + name, T("C.Speech.Engine.WindowsCulture", name), SpeechEngineDetail("windows")));
            SpeechEngines.Add(new CompanionChoice("vosk", SpeechEngineName("vosk"), SpeechEngineDetail("vosk")));
            SpeechEngines.Add(new CompanionChoice("whisper-tiny", T("C.Speech.Engine.WhisperTiny"), T("C.Speech.Whisper.TinyHint")));
            SpeechEngines.Add(new CompanionChoice("whisper-base", T("C.Speech.Engine.WhisperBase"), T("C.Speech.Whisper.BaseHint")));
            SpeechEngines.Add(new CompanionChoice("dtw", SpeechEngineName("dtw"), SpeechEngineDetail("dtw")));
            var chosenId = SpeechEngineKind == "whisper" ? "whisper-" + SpeechWhisperModelSetting : SpeechEngineKind;
            _speechEngine = SpeechEngineKind == "windows"
                ? SpeechEngines.FirstOrDefault(choice => choice.Id.Equals("windows:" + _settings.SpeechCulture, StringComparison.OrdinalIgnoreCase)) ?? SpeechEngines[0]
                : SpeechEngines.First(choice => choice.Id == chosenId);
            OnPropertyChanged(nameof(SpeechEngine));
        }
        finally { _loadingRecognizers = false; }
        SpeechEngineChanged();
    }

    /// <summary>The line under the recognizer: why the chosen one is not used, or whether its model is there.</summary>
    public string SpeechEngineLine
    {
        get
        {
            var kind = SpeechEngineKind;
            var note = SpeechField("EngineNote");
            if (SpeechEnabled && _speechRunning && kind != "windows" && note.Length > 0) return T("C.Speech.Engine.Fallback", SpeechEngineName(kind), note);
            if (kind == "dtw") return T("C.Speech.Engine.DtwHint");
            if (kind == "windows") return T("C.Speech.Engine.LineWindows");
            var info = SpeechModelInfo;
            var megabytes = Math.Max(1, (info.Size + 524288) / 1048576);
            if (info.Name.Length == 0) return T("C.Speech.Model.LineUnknown", SpeechEngineName(kind));
            return T(info.Installed ? "C.Speech.Model.LineInstalled" : "C.Speech.Model.LineMissing", info.Name, megabytes);
        }
    }

    private void ApplySpeechModels(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return;
        _speechModels.Clear();
        foreach (var item in list.EnumerateArray())
        {
            var id = item.TryGetProperty("Id", out var idValue) ? idValue.GetString() ?? string.Empty : string.Empty;
            if (id.Length == 0) continue;
            _speechModels[id] = (item.TryGetProperty("Installed", out var installed) && installed.ValueKind == JsonValueKind.True,
                item.TryGetProperty("Size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
                item.TryGetProperty("Name", out var name) ? name.GetString() ?? string.Empty : string.Empty);
        }
        SpeechEngineChanged();
    }

    private async Task RefreshSpeechModelsAsync()
    {
        try
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            ApplySpeechModels(await _runtime!.RequestAsync("speech-models").ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or FileNotFoundException) { }
    }

    /// <summary>Installs the model of the chosen recognizer, or repairs it (downloads it again and replaces it).</summary>
    private Task InstallSpeechModelAsync() => ExecuteAsync(async () =>
    {
        var id = SpeechModelId;
        if (id.Length == 0) return;
        await EnsureRuntimeAsync().ConfigureAwait(true);
        var name = SpeechModelInfo.Name;
        Status = T("C.Speech.Model.Installing", name);
        ApplySpeechModels(await _runtime!.RequestAsync("speech-model-install", new { Id = id }).ConfigureAwait(true));
        if (SpeechEnabled) _speechRetryAt = DateTime.MinValue;
        _speechRunning = false;
        Status = T("C.Speech.Model.Installed", name);
    });

    private Task RemoveSpeechModelAsync() => ExecuteAsync(async () =>
    {
        var id = SpeechModelId;
        if (id.Length == 0) return;
        var name = SpeechModelInfo.Name;
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Speech.Model.RemoveConfirm", name))) return;
        await EnsureRuntimeAsync().ConfigureAwait(true);
        ApplySpeechModels(await _runtime!.RequestAsync("speech-model-remove", new { Id = id }).ConfigureAwait(true));
        if (SpeechEnabled) _speechRetryAt = DateTime.MinValue;
        _speechRunning = false;
        Status = T("C.Speech.Model.Removed", name);
    });

    /// <summary>Minimum confidence in percent; the live value is sent at once, a single word needs 8 points more.</summary>
    public double SpeechMinConfidence
    {
        get => _settings.SpeechMinConfidence;
        set
        {
            var rounded = (int)Math.Clamp(Math.Round(value), 30, 95);
            if (rounded == _settings.SpeechMinConfidence) return;
            _settings.SpeechMinConfidence = rounded; _store.Save(_settings);
            OnPropertiesChanged(nameof(SpeechMinConfidence), nameof(SpeechMinConfidenceText)); _ = SendMicAsync();
        }
    }
    public string SpeechMinConfidenceText => T("C.Speech.ConfidenceText", _settings.SpeechMinConfidence, Math.Min(99, _settings.SpeechMinConfidence + 8));

    /// <summary>The chosen recognizer when it belongs to the speech language and is installed; empty lets the runtime choose.</summary>
    private string SpeechCultureForPayload() =>
        _speechInstalledCultures.FirstOrDefault(name => name.Equals(_settings.SpeechCulture, StringComparison.OrdinalIgnoreCase) &&
            name.StartsWith(SpeechLanguageCode.ToLowerInvariant() + "-", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

    public double SpeechMicVolume
    {
        get => _settings.SpeechMicVolume;
        set
        {
            var rounded = (int)Math.Clamp(Math.Round(value), 25, 400);
            if (rounded == _settings.SpeechMicVolume) return;
            _settings.SpeechMicVolume = rounded; _store.Save(_settings);
            OnPropertiesChanged(nameof(SpeechMicVolume), nameof(SpeechMicVolumeText)); _ = SendMicAsync();
        }
    }
    public string SpeechMicVolumeText => _settings.SpeechMicVolume + " %";
    public bool SpeechAutoVolume
    {
        get => _settings.SpeechAutoVolume;
        set
        {
            if (value == _settings.SpeechAutoVolume) return;
            _settings.SpeechAutoVolume = value; _store.Save(_settings);
            OnPropertiesChanged(nameof(SpeechAutoVolume)); _ = SendMicAsync();
        }
    }
    // The level bar follows the live recognizer when it runs and the runtime's own microphone monitor otherwise, so it never depends on the engine or the push to talk.
    private JsonElement _micMonitorState;
    private bool _micMonitoring, _micMonitorBusy;
    private JsonElement MicLevelState => _speechRunning ? _speechState : _micMonitorState;
    public double SpeechMicLevel => MicLevelState.ValueKind == JsonValueKind.Object && MicLevelState.TryGetProperty("MicLevel", out var level) && level.ValueKind == JsonValueKind.Number
        ? Math.Clamp(Math.Sqrt(level.GetDouble()) * 100, 0, 100) : 0; // square root: a quiet voice still moves the bar
    public double SpeechMicLevelWidth => SpeechMicLevel * 4.58; // the track is 460 wide with a 1 px frame
    public string SpeechMicGainText => MicLevelState.ValueKind == JsonValueKind.Object && MicLevelState.TryGetProperty("MicGain", out var gain) && gain.ValueKind == JsonValueKind.Number
        ? T("C.Speech.Gain", gain.GetDouble().ToString("0.0", CultureInfo.InvariantCulture)) : string.Empty;

    private object MicPayload() => new { MicDevice = _settings.SpeechMicDevice, MicVolume = _settings.SpeechMicVolume, AutoVolume = _settings.SpeechAutoVolume, MinConfidence = _settings.SpeechMinConfidence };

    private async Task SendMicAsync()
    {
        if (!_speechRunning || _runtime is not { IsStarted: true }) return;
        try { _ = await _runtime.RequestAsync("speech-mic", MicPayload()).ConfigureAwait(true); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    private async Task LoadMicrophonesAsync(bool onlyIfChanged = false)
    {
        try
        {
            if (!onlyIfChanged) await EnsureRuntimeAsync().ConfigureAwait(true);
            else if (_runtime is not { IsStarted: true } || IsBusy) return;
            var capabilities = await _runtime!.RequestAsync("speech-capabilities").ConfigureAwait(true);
            var names = capabilities.TryGetProperty("Microphones", out var devices) && devices.ValueKind == JsonValueKind.Array
                ? devices.EnumerateArray().Select(name => name.GetString() ?? string.Empty).Where(name => name.Length > 0).ToArray() : [];
            if (onlyIfChanged && SpeechMicrophones.Count > 0 && SpeechMicrophones.Skip(1).Select(choice => choice.Id).SequenceEqual(names)) return;
            _loadingMics = true;
            SpeechMicrophones.Clear();
            SpeechMicrophones.Add(new CompanionChoice(string.Empty, T("C.Speech.MicDefault")));
            foreach (var name in names) SpeechMicrophones.Add(new CompanionChoice(name, name));
            _speechMic = SpeechMicrophones.FirstOrDefault(choice => choice.Id == _settings.SpeechMicDevice) ?? SpeechMicrophones[0];
            OnPropertiesChanged(nameof(SpeechMic));
            if (onlyIfChanged) return;
            _speechInstalledCultures = capabilities.TryGetProperty("Cultures", out var cultures) && cultures.ValueKind == JsonValueKind.Array
                ? cultures.EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(item => item.Length > 0).ToArray() : [];
            _speechCapsKnown = true;
            RebuildSpeechEngines();
            ApplySpeechModels(await _runtime.RequestAsync("speech-models").ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or FileNotFoundException) { }
        finally { _loadingMics = false; }
    }
    /// <summary>A microphone plugged in while the voice page is open appears in the list: the page asks again every few seconds while it is shown.</summary>
    public Task RefreshMicrophonesAsync() => LoadMicrophonesAsync(true);
    public string SpeechBadge
    {
        get
        {
            if (_speechCalibrationActive) return T("C.Speech.Calibration.Paused");
            if (SpeechNeedsTraining) return _settings.SpeechEnabled ? T("C.Speech.Badge.Train") : string.Empty;
            if (!SpeechEnabled) return string.Empty;
            if (!_speechRunning) return T("C.Speech.Badge.Starting");
            var status = SpeechField("Mic") switch
            {
                "Error" => T("C.Speech.Badge.Error"),
                "Listening" => T("C.Speech.Badge.Listening"),
                _ => SpeechFlag("MissionReady") ? T("C.Speech.Badge.Ready", PttDisplay) : T("C.Speech.Badge.NoMission", PttDisplay)
            };
            var heard = SpeechField("Heard");
            if (heard.Length == 0) return status;
            var note = SpeechField("HeardNote");
            var outcome = SpeechOutcomeText();
            return status + " | \"" + heard + "\" " + (outcome.Length > 0 ? outcome : note.Length > 0 ? T("C.Speech.Note." + note.Replace(' ', '_')) : string.Empty);
        }
    }
    public string SpeechBadgeColor => _speechCalibrationActive || SpeechNeedsTraining ? "#E2BD7D" : !SpeechEnabled ? "#A8B6C0" : !_speechRunning ? "#E2BD7D" : SpeechField("Mic") switch
    {
        "Error" => "#F01B3B",
        "Listening" => "#72BEFF",
        _ => SpeechFlag("MissionReady") ? "#8ACBA6" : "#E2BD7D"
    };

    /// <summary>The mission side in one short line, shown beside the start button (the English result of the runtime stays in the collapsed state).</summary>
    public string SpeechMissionLine => !SpeechEnabled ? T("C.Speech.Off") : !_speechRunning ? T("C.Speech.Badge.Starting") : T("C.Speech.Line.Mission") + ": " + T(SpeechFlag("MissionReady") ? "C.Speech.Mission.Ready" : "C.Speech.Mission.NotReady");

    /// <summary>The feedback lines: microphone, simulator link, mission bridge, what was heard, what became of it, what can be said now.</summary>
    public string SpeechLines
    {
        get
        {
            if (!SpeechEnabled) return T("C.Speech.Off");
            var lines = new List<string>();
            if (_speechError.Length > 0) lines.Add(_speechError);
            if (!_speechRunning) { lines.Add(T("C.Speech.Badge.Starting")); return string.Join(Environment.NewLine, lines); }
            lines.Add(T("C.Speech.Line.Mic") + ": " + T("C.Speech.Mic." + SpeechField("Mic")) + " (" + SpeechField("Culture") + ")");
            lines.Add(T("C.Speech.Line.Sim") + ": " + T(SpeechField("SimLink") switch { "Connected" => "C.Speech.Sim.Connected", "Off" => "C.Speech.Sim.Off", _ => "C.Speech.Sim.Waiting" }));
            lines.Add(T("C.Speech.Line.Mission") + ": " + T(SpeechFlag("MissionReady") ? "C.Speech.Mission.Ready" : "C.Speech.Mission.NotReady"));
            var heard = SpeechField("Heard");
            if (heard.Length > 0)
            {
                var confidence = _speechState.TryGetProperty("HeardConfidence", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;
                var note = SpeechField("HeardNote");
                lines.Add(T("C.Speech.Line.Heard") + ": \"" + heard + "\" (" + confidence.ToString("0.00", CultureInfo.InvariantCulture) + ") " + (note.Length > 0 ? T("C.Speech.Note." + note.Replace(' ', '_')) : string.Empty));
            }
            var outcome = SpeechOutcomeText();
            if (outcome.Length > 0 && (SpeechFlag("MissionReady") || SpeechField("OutcomeCode") == "timeout")) lines.Add(T("C.Speech.Line.Result") + ": " + outcome);
            if (_speechState.TryGetProperty("Available", out var available) && available.ValueKind == JsonValueKind.Array)
            {
                var names = available.EnumerateArray().Select(item => (item.GetString() ?? string.Empty).Replace('_', ' ')).Where(item => item.Length > 0).ToArray();
                lines.Add(T("C.Speech.Line.Available") + ": " + (names.Length == 0 ? T("C.Speech.Available.None") : string.Join(", ", names)));
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>Issue 156 C03: the result of the last command in plain words of the language of the application; the English text of the runtime is the fallback (other results).</summary>
    private string SpeechOutcomeText()
    {
        var code = SpeechField("OutcomeCode");
        if (code.Length == 0) return SpeechField("Outcome");
        var text = T("C.Speech.Out." + code, SpeechField("OutcomeArg").Replace('_', ' '));
        return text.StartsWith('[') ? SpeechField("Outcome") : text;
    }

    private void InitializeSpeech()
    {
        ToggleSpeechCommand = new AsyncRelayCommand(ToggleSpeechAsync, () => !IsBusy && !_speechCalibrationActive);
        CancelSpeechCommand = new RelayCommand(CancelSpeechOperation, () => IsSpeechOperation);
        LearnPttCommand = new AsyncRelayCommand(LearnPttAsync, () => !IsBusy);
        InstallSpeechModelCommand = new AsyncRelayCommand(InstallSpeechModelAsync, () => !IsBusy && SpeechModelId.Length > 0);
        RemoveSpeechModelCommand = new AsyncRelayCommand(RemoveSpeechModelAsync, () => !IsBusy && SpeechModelInstalled);
        ClearPttCommand = new RelayCommand(ClearPtt, () => !IsBusy && _settings.PttKind != "none");
        OpenSpeechOptionsCommand = new AsyncRelayCommand(async () => { await ShowOptionsAsync("Speech").ConfigureAwait(true); await LoadMicrophonesAsync().ConfigureAwait(true); await LoadPttOptionsAsync().ConfigureAwait(true); await LoadSpeechExtrasAsync().ConfigureAwait(true); await RefreshSpeechTrainingAsync().ConfigureAwait(true); }, () => !IsBusy);
        foreach (var code in new[] { "EN", "DE", "IT", "FR" })
            SpeechLanguages.Add(new CompanionChoice(code, T("C.Speech.Language." + code)));
        _speechLanguage = SpeechLanguages.FirstOrDefault(choice => choice.Id == _settings.SpeechLanguage) ?? SpeechLanguages[0];
        InitializePtt();
        InitializeSpeechPhrases();
        _speechTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, async (_, _) => await SpeechTickAsync(), Dispatcher.CurrentDispatcher);
        _speechTimer.Start();
        RefreshSpeechCommandRows();
    }

    private void NotifySpeech()
    {
        RefreshSpeechCommandRows();
        OnPropertiesChanged(nameof(SpeechEngineLine), nameof(SpeechEnabled), nameof(HomeSpeechStatus), nameof(SpeechAction), nameof(SpeechActive), nameof(SpeechBadge), nameof(SpeechBadgeColor), nameof(HasSpeechBadge), nameof(SpeechMissionLine), nameof(SpeechLines), nameof(PttDisplay), nameof(SpeechMicLevel), nameof(SpeechMicLevelWidth), nameof(SpeechMicGainText));
        RefreshCalibration();
    }

    private object SpeechStartPayload() => new
    {
        Language = _settings.SpeechLanguage,
        Culture = SpeechCultureForPayload(),
        MinConfidence = _settings.SpeechMinConfidence,
        Engine = SpeechEngineKind,
        EngineModel = SpeechEngineKind == "whisper" ? "ggml-" + SpeechWhisperModelSetting + "-q5_1.bin" : string.Empty,
        Consent = _settings.SpeechConsent,
        MicDevice = _settings.SpeechMicDevice,
        MicVolume = _settings.SpeechMicVolume,
        AutoVolume = _settings.SpeechAutoVolume,
        PttKind = _settings.PttKind,
        PttVk = _settings.PttVk,
        PttDevice = _settings.PttDevice,
        PttButton = _settings.PttButton
    };

    private async Task StartSpeechAsync()
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        if (SpeechEngineKind == "dtw") await RefreshSpeechTrainingAsync().ConfigureAwait(true);
        try { ApplySpeechState(await _runtime!.RequestAsync("speech-start", SpeechStartPayload()).ConfigureAwait(true)); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("calibration_required", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(T("C.Speech.Train.None"), exception);
        }
    }

    private async Task StopSpeechAsync()
    {
        _speechRunning = false; _speechError = string.Empty;
        if (_runtime is { IsStarted: true })
        {
            try { _ = await _runtime.RequestAsync("speech-stop").ConfigureAwait(true); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
        }
        _speechState = default;
        NotifySpeech();
    }

    // Issue 149 C02: while a voice command switch is working the progress bar offers Cancel; it stops the runtime, which starts again with the next request.
    private bool _speechOperation, _speechCancelled;
    public bool IsSpeechOperation => _speechOperation && IsBusy;
    public ICommand CancelSpeechCommand { get; private set; } = null!;
    private void CancelSpeechOperation()
    {
        _speechCancelled = true;
        _speechRunning = false;
        _runtime?.Abort();
    }

    private Task ToggleSpeechAsync() => ExecuteAsync(async () =>
    {
        _speechOperation = true; _speechCancelled = false; OnPropertyChanged(nameof(IsSpeechOperation)); RefreshCommands();
        try { await ToggleSpeechCoreAsync().ConfigureAwait(true); }
        catch (Exception exception) when (_speechCancelled && exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            // The user cancelled: the switch stays off, the runtime restarts with the next request.
            _settings.SpeechEnabled = false; _store.Save(_settings); _speechRunning = false; _speechState = default;
            Status = T("Status.Cancelled"); Detail = string.Empty; NotifySpeech();
        }
        finally { _speechOperation = false; OnPropertyChanged(nameof(IsSpeechOperation)); RefreshCommands(); }
    });

    private async Task ToggleSpeechCoreAsync()
    {
        if (SpeechEnabled)
        {
            _settings.SpeechEnabled = false; _store.Save(_settings);
            await StopSpeechAsync().ConfigureAwait(true);
            Status = T("C.Speech.Off");
            return;
        }
        if (!_settings.SpeechConsent)
        {
            if (!_dialogs.Confirm(T("C.Speech.ConsentTitle"), T("C.Speech.ConsentText"))) return;
            _settings.SpeechConsent = true;
        }
        _settings.SpeechEnabled = true; _store.Save(_settings);
        try { await StartSpeechAsync().ConfigureAwait(true); }
        catch
        {
            // A start that fails must not stay armed: the pilot sees the reason and turns it on again after fixing it.
            _settings.SpeechEnabled = false; _store.Save(_settings); NotifySpeech();
            throw;
        }
        _speechError = string.Empty;
        Status = T("C.Speech.On");
    }

    private string _pttSoundsSignature = string.Empty;
    private object? _pttSoundsRuntime;
    private bool _pttSoundsSending;

    /// <summary>Issue 151: the push to talk sounds do not depend on the voice commands. The runtime watches the key and the power of the helicopter whenever a push to talk is set;
    /// it is told again when the binding changes or the runtime was restarted. While the voice commands run the speech controller plays the sounds and the watcher stays idle.</summary>
    private async Task KeepPttSoundsAsync()
    {
        if (_disposed || !_entered || _pttSoundsSending) return;
        if (_runtime is not { IsStarted: true }) { _pttSoundsSignature = string.Empty; return; }
        var signature = _settings.PttKind + "|" + _settings.PttVk + "|" + _settings.PttDevice + "|" + _settings.PttButton;
        var set = _settings.PttKind is "key" or "joy";
        if (!set && _pttSoundsSignature.Length == 0) return;
        if (signature == _pttSoundsSignature && ReferenceEquals(_runtime, _pttSoundsRuntime)) return;
        _pttSoundsSending = true;
        try
        {
            _ = await _runtime.RequestAsync(set ? "ptt-sounds-start" : "ptt-sounds-stop", SpeechStartPayload()).ConfigureAwait(true);
            _pttSoundsSignature = set ? signature : string.Empty; _pttSoundsRuntime = _runtime;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
        finally { _pttSoundsSending = false; }
    }

    /// <summary>With the voice page open and the recognizer off, the runtime listens to the microphone only to move the level bar.</summary>
    private async Task KeepMicMonitorAsync()
    {
        var want = IsOptionsPage && _optionsPage == "Speech" && !_speechRunning && !_speechCalibrationActive && !IsBusy && _runtime is { IsStarted: true };
        if (_micMonitorBusy || (!want && !_micMonitoring)) return;
        _micMonitorBusy = true;
        try
        {
            if (want)
            {
                _micMonitorState = await _runtime!.RequestAsync("speech-mic-monitor", new { Enable = true, MicDevice = _settings.SpeechMicDevice, MicVolume = _settings.SpeechMicVolume, AutoVolume = _settings.SpeechAutoVolume, MinConfidence = _settings.SpeechMinConfidence }).ConfigureAwait(true);
                _micMonitoring = true;
            }
            else
            {
                _micMonitoring = false; _micMonitorState = default;
                if (_runtime is { IsStarted: true }) _ = await _runtime.RequestAsync("speech-mic-monitor", new { Enable = false }).ConfigureAwait(true);
            }
            OnPropertiesChanged(nameof(SpeechMicLevel), nameof(SpeechMicLevelWidth), nameof(SpeechMicGainText));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { _micMonitoring = false; _micMonitorState = default; }
        finally { _micMonitorBusy = false; }
    }

    private async Task SpeechTickAsync()
    {
        await KeepPttSoundsAsync().ConfigureAwait(true);
        await KeepMicMonitorAsync().ConfigureAwait(true);
        if (_disposed || !_entered || !SpeechEnabled || _speechCalibrationActive || IsBusy || _speechStarting || _speechPolling || !HasCommunity) return;
        _speechPolling = true;
        try
        {
            if (!_speechRunning || _runtime is not { IsStarted: true })
            {
                if (DateTime.UtcNow < _speechRetryAt) return;
                _speechStarting = true;
                try { await StartSpeechAsync().ConfigureAwait(true); _speechError = string.Empty; }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or FileNotFoundException)
                {
                    _speechError = exception.Message; _speechRetryAt = DateTime.UtcNow.AddSeconds(10); NotifySpeech();
                }
                finally { _speechStarting = false; }
                return;
            }
            ApplySpeechState(await _runtime.RequestAsync("speech-state").ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            _speechRunning = false; _speechError = exception.Message; _speechRetryAt = DateTime.UtcNow.AddSeconds(5); NotifySpeech();
        }
        finally { _speechPolling = false; }
    }

    private void ApplySpeechState(JsonElement state)
    {
        _speechState = state;
        _speechRunning = SpeechFlag("Active");
        if (_speechRunning) _speechError = SpeechField("Error");
        NotifySpeech();
    }

    /// <summary>The on-screen hold-to-talk button (a microphone test that needs neither a key nor the mission).</summary>
    public void HoldToTalk(bool down)
    {
        if (!_speechRunning || _runtime is not { IsStarted: true }) return;
        _ = SendPttAsync(down);
    }

    private async Task SendPttAsync(bool down)
    {
        try { _ = await _runtime!.RequestAsync("speech-ptt", new { Down = down }).ConfigureAwait(true); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    private Task LearnPttAsync() => ExecuteAsync(async () =>
    {
        await EnsureRuntimeAsync().ConfigureAwait(true);
        Status = T("C.Speech.PttPrompt"); Detail = T("C.Speech.PttPromptDetail");
        var learned = await _runtime!.RequestAsync("speech-learn", new { Seconds = 10 }).ConfigureAwait(true);
        var kind = learned.GetProperty("Kind").GetString() ?? "none";
        if (kind is not ("key" or "joy")) { Status = T("C.Speech.PttCancelled"); Detail = string.Empty; return; }
        _settings.PttKind = kind;
        _settings.PttVk = learned.GetProperty("Vk").GetInt32();
        _settings.PttDevice = learned.GetProperty("Device").GetInt32();
        _settings.PttButton = learned.GetProperty("Button").GetInt32();
        _settings.PttName = learned.GetProperty("Name").GetString() ?? string.Empty;
        _store.Save(_settings);
        if (_speechRunning) _ = await _runtime.RequestAsync("speech-binding", SpeechStartPayload()).ConfigureAwait(true);
        NotifySpeech();
        Status = T("C.Speech.PttSet", PttDisplay); Detail = string.Empty;
    });

    private void ClearPtt()
    {
        _settings.PttKind = "none"; _settings.PttName = string.Empty; _settings.PttVk = 0;
        _store.Save(_settings);
        if (_speechRunning && _runtime is { IsStarted: true }) _ = SendBindingAsync();
        NotifySpeech();
    }

    private async Task SendBindingAsync()
    {
        try { _ = await _runtime!.RequestAsync("speech-binding", SpeechStartPayload()).ConfigureAwait(true); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    private void RelocalizeSpeech()
    {
        RefreshCalibration();
        foreach (var language in SpeechLanguages) language.RefreshText(T("C.Speech.Language." + language.Id));
        RebuildSpeechEngines();
        OnPropertiesChanged(nameof(SpeechMinConfidenceText), nameof(SpeechEngineLine));
        RelocalizePtt();
        NotifySpeech();
    }
}
