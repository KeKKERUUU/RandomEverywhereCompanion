using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// Feedback sounds of the push to talk: the press, the squelch at the release, the sidetone and the tones of a carried-out or refused spoken command.
/// The values live in the voice runtime settings (so they belong to the settings profiles); this part only shows and sends them.
/// </summary>
public sealed partial class CompanionViewModel
{
    private bool _loadingPtt;
    private bool _pttEnabled = true, _pttSquelch = true, _pttSidetone, _pttAckTones = true, _pttNackTones = true;
    private int _pttVolume = 70, _pttSidetoneVolume = 30;
    private string _pttFolder = string.Empty;
    private CompanionChoice? _pttPress, _pttRelease;
    private static readonly string[] PttPressIds = ["None", "Click", "Beep1", "Beep2", "User"];
    private static readonly string[] PttReleaseIds = ["None", "Squelch", "Beep"];

    public ObservableCollection<CompanionChoice> PttPressChoices { get; } = [];
    public ObservableCollection<CompanionChoice> PttReleaseChoices { get; } = [];
    public ICommand TestPttPressCommand { get; private set; } = null!;
    public ICommand TestPttReleaseCommand { get; private set; } = null!;
    public ICommand TestPttAckCommand { get; private set; } = null!;
    public ICommand TestPttNackCommand { get; private set; } = null!;
    public ICommand OpenPttFolderCommand { get; private set; } = null!;

    public bool PttEnabled { get => _pttEnabled; set { if (SetProperty(ref _pttEnabled, value)) _ = SendPttOptionsAsync(); } }
    public bool PttSquelch { get => _pttSquelch; set { if (SetProperty(ref _pttSquelch, value)) _ = SendPttOptionsAsync(); } }
    public bool PttSidetone { get => _pttSidetone; set { if (SetProperty(ref _pttSidetone, value)) _ = SendPttOptionsAsync(); } }
    public bool PttAckTones { get => _pttAckTones; set { if (SetProperty(ref _pttAckTones, value)) _ = SendPttOptionsAsync(); } }
    public bool PttNackTones { get => _pttNackTones; set { if (SetProperty(ref _pttNackTones, value)) _ = SendPttOptionsAsync(); } }
    public CompanionChoice? PttPress { get => _pttPress; set { if (value is not null && SetProperty(ref _pttPress, value)) _ = SendPttOptionsAsync(); } }
    public CompanionChoice? PttRelease { get => _pttRelease; set { if (value is not null && SetProperty(ref _pttRelease, value)) _ = SendPttOptionsAsync(); } }
    public double PttVolume
    {
        get => _pttVolume;
        set
        {
            var rounded = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (rounded == _pttVolume) return;
            _pttVolume = rounded; OnPropertiesChanged(nameof(PttVolume), nameof(PttVolumeText)); _ = SendPttOptionsAsync();
        }
    }
    public double PttSidetoneVolume
    {
        get => _pttSidetoneVolume;
        set
        {
            var rounded = (int)Math.Clamp(Math.Round(value), 0, 100);
            if (rounded == _pttSidetoneVolume) return;
            _pttSidetoneVolume = rounded; OnPropertiesChanged(nameof(PttSidetoneVolume), nameof(PttSidetoneVolumeText)); _ = SendPttOptionsAsync();
        }
    }
    public string PttVolumeText => _pttVolume + " %";
    public string PttSidetoneVolumeText => _pttSidetoneVolume + " %";
    public string PttFolderText => T("C.Ptt.Folder", _pttFolder);

    private void InitializePtt()
    {
        foreach (var id in PttPressIds) PttPressChoices.Add(new CompanionChoice(id, T("C.Ptt.Sound." + id)));
        foreach (var id in PttReleaseIds) PttReleaseChoices.Add(new CompanionChoice(id, T("C.Ptt.Sound." + id)));
        _pttPress = PttPressChoices[1]; _pttRelease = PttReleaseChoices[1];
        TestPttPressCommand = new AsyncRelayCommand(() => TestPttAsync("press"));
        TestPttReleaseCommand = new AsyncRelayCommand(() => TestPttAsync("release"));
        TestPttAckCommand = new AsyncRelayCommand(() => TestPttAsync("ack"));
        TestPttNackCommand = new AsyncRelayCommand(() => TestPttAsync("nack"));
        OpenPttFolderCommand = new RelayCommand(() => OpenFolder(_pttFolder), () => _pttFolder.Length > 0 && Directory.Exists(_pttFolder));
    }

    private void RelocalizePtt()
    {
        foreach (var choice in PttPressChoices) choice.RefreshText(T("C.Ptt.Sound." + choice.Id));
        foreach (var choice in PttReleaseChoices) choice.RefreshText(T("C.Ptt.Sound." + choice.Id));
        OnPropertiesChanged(nameof(PttFolderText));
    }

    private object PttPayload() => new
    {
        Enabled = _pttEnabled, Press = _pttPress?.Id ?? "Click", Release = _pttRelease?.Id ?? "Squelch", Squelch = _pttSquelch,
        Volume = _pttVolume, Sidetone = _pttSidetone, SidetoneVolume = _pttSidetoneVolume, AckTones = _pttAckTones, NackTones = _pttNackTones
    };

    private async Task SendPttOptionsAsync()
    {
        if (_loadingPtt || _runtime is not { IsStarted: true }) return;
        try { _ = await _runtime.RequestAsync("ptt-options", PttPayload()).ConfigureAwait(true); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { }
    }

    private async Task TestPttAsync(string kind)
    {
        try
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            _ = await _runtime!.RequestAsync("ptt-test", new { Kind = kind }).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException) { _speechError = exception.Message; NotifySpeech(); }
    }

    /// <summary>Reads the values from the runtime (after a profile was applied they are the profile's).</summary>
    private async Task LoadPttOptionsAsync()
    {
        try
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var values = await _runtime!.RequestAsync("ptt-options").ConfigureAwait(true);
            ApplyPttValues(values);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or FileNotFoundException) { }
    }

    private void ApplyPttValues(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Object) return;
        _loadingPtt = true;
        try
        {
            bool Flag(string name, bool fallback) => values.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
            int Number(string name, int fallback) => values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : fallback;
            string Text(string name, string fallback) => values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
            PttEnabled = Flag("Enabled", true); PttSquelch = Flag("Squelch", true); PttSidetone = Flag("Sidetone", false);
            PttAckTones = Flag("AckTones", true); PttNackTones = Flag("NackTones", true);
            PttVolume = Number("Volume", 70); PttSidetoneVolume = Number("SidetoneVolume", 30);
            PttPress = PttPressChoices.FirstOrDefault(choice => choice.Id == Text("Press", "Click")) ?? PttPressChoices[1];
            PttRelease = PttReleaseChoices.FirstOrDefault(choice => choice.Id == Text("Release", "Squelch")) ?? PttReleaseChoices[1];
            _pttFolder = Text("Folder", string.Empty);
            OnPropertiesChanged(nameof(PttFolderText));
        }
        finally { _loadingPtt = false; }
    }
}
