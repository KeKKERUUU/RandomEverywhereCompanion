using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One command in the training window: the important ones come first.</summary>
public sealed class SpeechTrainRow(string id, string title, string phrase) : ObservableObject
{
    private bool _trained, _changed, _isNew, _current;
    private string _state = string.Empty;
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Phrase { get; } = phrase;
    public bool Trained { get => _trained; set => SetProperty(ref _trained, value); }
    public bool Changed { get => _changed; set => SetProperty(ref _changed, value); }
    public bool IsNew { get => _isNew; set => SetProperty(ref _isNew, value); }
    public bool Current { get => _current; set => SetProperty(ref _current, value); }
    public string State { get => _state; set => SetProperty(ref _state, value); }
    /// <summary>The coloured dot: green trained, amber new or changed, grey not trained.</summary>
    public string Dot => Changed || IsNew ? "#E2BD7D" : Trained ? "#8ACBA6" : "#5C6B75";
    public void Refresh() => OnPropertyChanged(nameof(Dot));
}

public sealed partial class CompanionViewModel
{
    private bool _speechCalibrationActive;
    private bool _trainingReady;
    private int _trainingNews;
    private string _trainingMessage = string.Empty;
    private string _trainingCurrentId = string.Empty;
    private int _trainingCount;
    internal Func<string, object?, Task<JsonElement>>? CalibrationTransport { get; set; }
    public ObservableCollection<SpeechTrainRow> SpeechTrainRows { get; } = [];
    public ICommand OpenSpeechTrainingCommand { get; private set; } = null!;
    public ICommand RecordSpeechTrainingCommand { get; private set; } = null!;
    public ICommand SkipSpeechTrainingCommand { get; private set; } = null!;
    public ICommand SelectSpeechTrainingCommand { get; private set; } = null!;
    public ICommand ClearSpeechTrainingCommand { get; private set; } = null!;
    public ICommand DeleteSpeechCalibrationCommand { get; private set; } = null!;
    /// <summary>The voice commands button: the training while the voice print engine has nothing trained, the on/off switch otherwise.</summary>
    public ICommand SpeechButtonCommand { get; private set; } = null!;
    public event Func<bool>? SpeechTrainingRequested;

    public bool CanEditSpeechCalibrationSettings => !_speechCalibrationActive && !IsBusy;
    /// <summary>The voice print engine is chosen but nothing is trained yet: voice commands stay off and the buttons ask for the training.</summary>
    public bool SpeechNeedsTraining => SpeechEngineKind == "dtw" && !_trainingReady;
    public bool SpeechShowTrainingPanel => SpeechEngineKind == "dtw";
    /// <summary>The dot of new or changed commands, shown only while the voice print engine is the active one.</summary>
    public bool SpeechTrainingDot => SpeechEngineKind == "dtw" && _trainingReady && _trainingNews > 0;
    public string SpeechButtonText => SpeechNeedsTraining ? T("C.Speech.Badge.Train") : T("C.Speech.Title") + (SpeechTrainingDot ? " ●" : string.Empty);
    public string SpeechTrainingSummary
    {
        get
        {
            var trained = SpeechTrainRows.Count(row => row.Trained);
            if (SpeechTrainRows.Count == 0) return T(_trainingReady ? "C.Speech.Train.Some" : "C.Speech.Train.None");
            var text = T("C.Speech.Train.Summary", trained, SpeechTrainRows.Count);
            return _trainingNews > 0 ? text + " " + T("C.Speech.Train.News", _trainingNews) : text;
        }
    }
    public string SpeechTrainingPrompt
    {
        get
        {
            var row = SpeechTrainRows.FirstOrDefault(item => item.Id == _trainingCurrentId);
            return row is null ? T("C.Speech.Train.Pick") : T("C.Speech.Train.Say", row.Phrase, Math.Min(_trainingCount + 1, 3));
        }
    }
    public string SpeechTrainingMessage => _trainingMessage.Length == 0 ? string.Empty : T(_trainingMessage);
    public string SpeechTrainingProgress => T("C.Speech.Train.Progress", SpeechTrainRows.Count(row => row.Trained), SpeechTrainRows.Count);

    private async Task<JsonElement> CalibrationRequest(string command, object? payload = null)
    {
        if (CalibrationTransport is not null) return await CalibrationTransport(command, payload).ConfigureAwait(true);
        await EnsureRuntimeAsync().ConfigureAwait(true);
        return await _runtime!.RequestAsync(command, payload).ConfigureAwait(true);
    }

    private object TrainingPayload(string action = "") => new
    {
        Language = _settings.SpeechLanguage, Culture = SpeechCultureForPayload(), Consent = true, Action = action,
        MicDevice = _settings.SpeechMicDevice, MicVolume = _settings.SpeechMicVolume, AutoVolume = _settings.SpeechAutoVolume
    };

    private void InitializeSpeechCalibration()
    {
        _trainingReady = _settings.SpeechTrainedCommands > 0; _trainingNews = _settings.SpeechTrainingNews;
        SpeechButtonCommand = new RelayCommand(() => { if (SpeechNeedsTraining) OpenSpeechTrainingCommand.Execute(null); else ToggleSpeechCommand.Execute(null); }, () => !IsBusy && !_speechCalibrationActive);
        OpenSpeechTrainingCommand = new AsyncRelayCommand(OpenSpeechTrainingAsync, () => !IsBusy && !_speechCalibrationActive);
        RecordSpeechTrainingCommand = new AsyncRelayCommand(RecordSpeechTrainingAsync, () => !IsBusy && _speechCalibrationActive && _trainingCurrentId.Length > 0);
        SkipSpeechTrainingCommand = new RelayCommand(SkipSpeechTraining, () => !IsBusy && _speechCalibrationActive);
        SelectSpeechTrainingCommand = new RelayCommand<SpeechTrainRow>(SelectSpeechTraining, row => !IsBusy && _speechCalibrationActive && row is not null);
        ClearSpeechTrainingCommand = new AsyncRelayCommandWithParameter<SpeechTrainRow>(ClearSpeechTrainingAsync, row => !IsBusy && _speechCalibrationActive && row is { Trained: true });
        DeleteSpeechCalibrationCommand = new AsyncRelayCommand(DeleteSpeechCalibrationAsync, () => !IsBusy && !_speechCalibrationActive && _trainingReady);
    }

    private void RefreshCalibration()
    {
        OnPropertiesChanged(nameof(HomeSpeechStatus), nameof(HasSpeechBadge), nameof(SpeechBadge), nameof(SpeechBadgeColor), nameof(SpeechEnabled), nameof(SpeechAction),
            nameof(SpeechNeedsTraining), nameof(SpeechShowTrainingPanel), nameof(SpeechTrainingDot), nameof(SpeechButtonText), nameof(SpeechTrainingSummary),
            nameof(SpeechTrainingPrompt), nameof(SpeechTrainingMessage), nameof(SpeechTrainingProgress), nameof(CanEditSpeechCalibrationSettings));
        RefreshCommands();
    }

    /// <summary>Reads the trained commands from the runtime: which are trained, which are new or changed since the last training.</summary>
    internal async Task RefreshSpeechTrainingAsync()
    {
        if (SpeechEngineKind != "dtw") { RefreshCalibration(); return; }
        try { ApplyTrainingStatus(await CalibrationRequest("speech-training-status", TrainingPayload()).ConfigureAwait(true)); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or JsonException) { }
        RefreshCalibration();
    }

    private void ApplyTrainingStatus(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object || !status.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        SpeechTrainRows.Clear();
        foreach (var item in items.EnumerateArray())
        {
            var id = item.GetProperty("Id").GetString() ?? string.Empty;
            var row = new SpeechTrainRow(id, SpeechActionTitle(id), item.GetProperty("Phrase").GetString() ?? string.Empty)
            {
                Trained = item.GetProperty("Trained").GetBoolean(), Changed = item.GetProperty("Changed").GetBoolean(), IsNew = item.GetProperty("New").GetBoolean(),
                Current = id == _trainingCurrentId
            };
            row.State = T(row.Changed ? "C.Speech.Train.StateChanged" : row.IsNew ? "C.Speech.Train.StateNew" : row.Trained ? "C.Speech.Train.StateDone" : "C.Speech.Train.StateTodo");
            row.Refresh();
            SpeechTrainRows.Add(row);
        }
        _trainingReady = SpeechTrainRows.Any(row => row.Trained);
        _trainingNews = SpeechTrainRows.Count(row => row.Changed || row.IsNew);
        var trained = SpeechTrainRows.Count(row => row.Trained);
        if (_settings.SpeechTrainedCommands != trained || _settings.SpeechTrainingNews != _trainingNews)
        {
            _settings.SpeechTrainedCommands = trained; _settings.SpeechTrainingNews = _trainingNews; _store.Save(_settings);
        }
    }

    private SpeechTrainRow? NextTrainingRow(string? after = null)
    {
        var rows = SpeechTrainRows.ToList();
        var start = after is null ? 0 : rows.FindIndex(row => row.Id == after) + 1;
        return rows.Skip(start).FirstOrDefault(row => !row.Trained || row.Changed || row.IsNew) ?? rows.Skip(start).FirstOrDefault();
    }

    private void SetTrainingCurrent(string id, string message = "")
    {
        _trainingCurrentId = id; _trainingCount = 0; _trainingMessage = message;
        foreach (var row in SpeechTrainRows) row.Current = row.Id == id;
        RefreshCalibration();
    }

    private void SelectSpeechTraining(SpeechTrainRow? row) { if (row is not null) SetTrainingCurrent(row.Id); }
    private void SkipSpeechTraining()
    {
        var next = NextTrainingRow(_trainingCurrentId.Length == 0 ? null : _trainingCurrentId);
        if (next is not null) SetTrainingCurrent(next.Id);
    }

    /// <summary>Opens the training window: it pauses the voice commands, trains any number of commands (even one), and the engine works as soon as one is trained.</summary>
    private async Task OpenSpeechTrainingAsync()
    {
        if (!_settings.SpeechConsent)
        {
            if (!_dialogs.Confirm(T("C.Speech.ConsentTitle"), T("C.Speech.Train.Consent"))) return;
            _settings.SpeechConsent = true; _store.Save(_settings);
        }
        var wasReady = _trainingReady;
        _speechCalibrationActive = true; RefreshCalibration();
        try
        {
            await ExecuteAsync(async () =>
            {
                await StopSpeechAsync().ConfigureAwait(true);
                _ = await CalibrationRequest("speech-training-cancel").ConfigureAwait(true);
                ApplyTrainingStatus(await CalibrationRequest("speech-training-status", TrainingPayload()).ConfigureAwait(true));
            }).ConfigureAwait(true);
            SetTrainingCurrent(NextTrainingRow()?.Id ?? string.Empty);
            SpeechTrainingRequested?.Invoke();
        }
        finally
        {
            _speechCalibrationActive = false; _trainingCurrentId = string.Empty;
            try { _ = await CalibrationRequest("speech-training-cancel").ConfigureAwait(true); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
            // The button that asked for the training turns the voice commands on once something is trained.
            if (!wasReady && _trainingReady && _settings.SpeechConsent) { _settings.SpeechEnabled = true; _store.Save(_settings); }
            RefreshCalibration(); NotifySpeech();
            _speechRetryAt = DateTime.MinValue;
        }
    }

    private Task RecordSpeechTrainingAsync() => ExecuteAsync(async () =>
    {
        var id = _trainingCurrentId;
        if (id.Length == 0) return;
        _trainingMessage = "C.Speech.Train.Listening"; RefreshCalibration();
        try
        {
            var result = await CalibrationRequest("speech-training-record", TrainingPayload(id)).ConfigureAwait(true);
            var code = result.TryGetProperty("Code", out var value) ? value.GetString() ?? string.Empty : string.Empty;
            _trainingCount = result.TryGetProperty("Count", out var count) ? count.GetInt32() : 0;
            var done = result.TryGetProperty("Done", out var flag) && flag.ValueKind == JsonValueKind.True;
            _trainingMessage = code.Length > 0 ? "C.Speech.Train.Error." + code : string.Empty;
            if (done)
            {
                ApplyTrainingStatus(await CalibrationRequest("speech-training-status", TrainingPayload()).ConfigureAwait(true));
                SetTrainingCurrent(NextTrainingRow(id)?.Id ?? string.Empty, "C.Speech.Train.Saved");
            }
        }
        finally { RefreshCalibration(); }
    });

    private Task ClearSpeechTrainingAsync(SpeechTrainRow? row) => ExecuteAsync(async () =>
    {
        if (row is null) return;
        ApplyTrainingStatus(await CalibrationRequest("speech-training-delete", TrainingPayload(row.Id)).ConfigureAwait(true));
        SetTrainingCurrent(row.Id);
    });

    private Task DeleteSpeechCalibrationAsync() => ExecuteAsync(async () =>
    {
        _ = await CalibrationRequest("speech-calibration-delete").ConfigureAwait(true);
        _trainingReady = false; _trainingNews = 0; SpeechTrainRows.Clear();
        _settings.SpeechTrainedCommands = 0; _settings.SpeechTrainingNews = 0; _store.Save(_settings);
        await StopSpeechAsync().ConfigureAwait(true);
        RefreshCalibration();
    });
}
