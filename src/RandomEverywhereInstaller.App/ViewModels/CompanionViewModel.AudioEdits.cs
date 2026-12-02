using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    // Only deferred settings are tracked. Recorded master volume/mute stay live.
    private static readonly string[] DraftNames =
    [
        nameof(SyntheticVolume), nameof(RecordedDevice), nameof(RecordedPack), nameof(HeadsetDevice),
        nameof(ExternalDevice), nameof(VoiceLanguage), nameof(TextPack), nameof(AudioInhibit),
        nameof(MissionVolumes), nameof(HeadsetLevel), nameof(ExternalLevel), nameof(NotifyLevel), nameof(DispatchAlertLevel),
        nameof(RadioQuality), nameof(RadioBeep), nameof(RadioNoise), nameof(BeepLevel), nameof(RadioTail),
        nameof(CrewRadioNoise), nameof(ExtRadioNoise), nameof(ExtRadioQuality), nameof(ExtRadioBeep), nameof(ExtBeepLevel), nameof(ExtRadioTail),
        nameof(Variety), nameof(CustomCallSign), nameof(CallSign), nameof(NamesMode), nameof(OverlapMode),
        nameof(AttenCamInside), nameof(AttenCamOutside), nameof(ReadyAnnounce), nameof(SharedAutoSync), nameof(SharedDbPatch)
    ];
    private static readonly PropertyInfo[] DraftProperties = DraftNames.Select(name => typeof(CompanionViewModel).GetProperty(name)!).ToArray();
    private readonly List<INotifyPropertyChanged> _draftRows = [];
    private string _acceptedAudioFingerprint = string.Empty;
    // Restores what the last save accepted: the properties passing the filter, and optionally the voice rows and the recordings' switches.
    private Action<Func<string, bool>, bool, bool>? _restoreAudioDraft;
    private bool _hasPendingAudioEdits;
    public bool HasPendingAudioEdits
    {
        get => _hasPendingAudioEdits;
        private set
        {
            if (!SetProperty(ref _hasPendingAudioEdits, value)) return;
            if (value) _crewPresetMatchStale = true;
            OnPropertiesChanged(nameof(AudioEditsStatus), nameof(ShowShellSave), nameof(CrewPresetStatus));
            RefreshCommands();
        }
    }
    // The settings pages carry their own Save: the strip of the main pages must not offer a second one.
    // One Save for the whole application, beside Connect / Disconnect: the pages carry none of their own.
    public bool ShowShellSave => HasPendingAudioEdits;
    /// <summary>The MSFS side of the mission audio: when on, the simulator plays its own sounds; when off, this application plays them.</summary>
    public bool UseMissionAudio { get => !AudioInhibit; set => AudioInhibit = !value; }
    /// <summary>The application plays the mission audio (recordings or synthetic voices); off leaves it to the simulator and the application does nothing for sounds.</summary>
    public bool AppHandlesMissionAudio { get => AudioInhibit; set => AudioInhibit = value; }
    public string MissionAudioNote => T(!AppHandlesMissionAudio ? "C.Audio.NoteMsfs" : IsRecordedMode ? "C.Audio.NoteRecorded" : "C.Audio.NoteSynthetic");
    public ICommand ToggleMissionAudioCommand => _toggleMissionAudio ??= new RelayCommand(() => AppHandlesMissionAudio = !AppHandlesMissionAudio);
    private RelayCommand? _toggleMissionAudio;
    public ICommand ToggleSyntheticCommand => _toggleSynthetic ??= new AsyncRelayCommand(() => SetAudioModeAsync(IsSyntheticMode ? "Recorded" : "Synthetic"), () => !IsBusy);
    private ICommand? _toggleSynthetic;
    public string CallSignState => T(CustomCallSign ? "C.New.CallSignCustom" : "C.New.CallSignAirline");
    public string RecordedPackStatus => RecordedSounds.Count == 0 ? string.Empty : T("C.Rec.Active", RecordedSounds.Count(row => row.Enabled), RecordedSounds.Count);

    private static readonly string[] OutputDraft = [nameof(SyntheticVolume), nameof(HeadsetDevice), nameof(ExternalDevice), nameof(HeadsetLevel), nameof(ExternalLevel), nameof(NotifyLevel), nameof(DispatchAlertLevel), nameof(AudioInhibit), nameof(MissionVolumes)];
    private static readonly string[] RadioDraft = [nameof(RadioQuality), nameof(RadioBeep), nameof(RadioNoise), nameof(BeepLevel), nameof(RadioTail), nameof(CrewRadioNoise), nameof(ExtRadioNoise), nameof(ExtRadioQuality), nameof(ExtRadioBeep), nameof(ExtBeepLevel), nameof(ExtRadioTail)];
    private static readonly string[] RecordedDraft = [nameof(RecordedPack), nameof(RecordedDevice), nameof(AudioInhibit), nameof(MissionVolumes), nameof(DispatchAlertLevel)];

    /// <summary>Drops the unsaved changes of one tab ("Voices", "Output", "Radio", "Recorded"); anything else drops all of them.</summary>
    public void DiscardAudioEdits(string tab)
    {
        if (_restoreAudioDraft is null) return;
        switch (tab)
        {
            case "Output": _restoreAudioDraft(OutputDraft.Contains, false, false); break;
            case "Radio": _restoreAudioDraft(RadioDraft.Contains, false, false); break;
            case "Recorded": _restoreAudioDraft(RecordedDraft.Contains, false, true); break;
            case "Voices": _restoreAudioDraft(name => !OutputDraft.Contains(name) && !RadioDraft.Contains(name) && !RecordedDraft.Contains(name), true, false); break;
            default: _restoreAudioDraft(_ => true, true, true); break;
        }
    }
    public string AudioEditsStatus => T(HasPendingAudioEdits ? "C.Audio.Pending" : "C.Audio.Applied");

    private void InitializeAudioDraftTracking()
    {
        PropertyChanged += (_, args) =>
        {
            if (DraftNames.Contains(args.PropertyName)) RefreshAudioDraftState();
            if (args.PropertyName == nameof(AudioInhibit)) OnPropertiesChanged(nameof(UseMissionAudio), nameof(AppHandlesMissionAudio), nameof(MissionAudioNote), nameof(AudioSessionStatus), nameof(AudioSessionColor), nameof(SyntheticActive), nameof(RecordedActive), nameof(HomeSoundStatus));
            if (args.PropertyName == nameof(AudioInhibit)) OnPropertiesChanged(SetupViewProperties);
            if (args.PropertyName == nameof(CustomCallSign)) OnPropertyChanged(nameof(CallSignState));
            if (args.PropertyName == nameof(Section)) OnPropertyChanged(nameof(ShowShellSave));
        };
        Actors.CollectionChanged += (_, _) => { if (!_loading) { WireAudioDraftRows(); RefreshAudioDraftState(); } };
        RecordedSounds.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(RecordedPackStatus)); if (!_loading) { WireAudioDraftRows(); RefreshAudioDraftState(); } };
        CaptureAudioDraft();
    }

    private void WireAudioDraftRows()
    {
        foreach (var row in _draftRows) row.PropertyChanged -= AudioDraftRowChanged;
        _draftRows.Clear();
        _draftRows.AddRange(Actors);
        _draftRows.AddRange(RecordedSounds);
        foreach (var row in _draftRows) row.PropertyChanged += AudioDraftRowChanged;
    }

    private void AudioDraftRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == "Enabled") OnPropertyChanged(nameof(RecordedPackStatus));
        if (args.PropertyName is "Voice" or "Speed" or "Random" or "Pool" or "Enabled" or "CrewName") RefreshAudioDraftState();
    }

    private string AudioFingerprint() => JsonSerializer.Serialize(new
    {
        Values = DraftProperties.ToDictionary(property => property.Name, property =>
            property.GetValue(this) is CompanionChoice choice ? choice.Id : property.GetValue(this)),
        Actors = Actors.Select(row => new { row.Actor, Voice = row.Voice?.Id, row.Speed, row.Random, row.Pool, row.CrewName }),
        Sounds = RecordedSounds.Select(row => new { row.Id, row.Variable, row.Enabled })
    });

    private void RefreshAudioDraftState()
    {
        if (!_loading && _restoreAudioDraft is not null)
        {
            var current = AudioFingerprint();
            var pending = current != _acceptedAudioFingerprint;
            // Report 154 C02: say which fields differ so a pending state nobody caused can be traced (written to the session log once per change).
            if (pending && !_hasPendingAudioEdits) _runtimeArchive.Append("[audio edits] pending, differing fields: " + DescribeAudioDifference(_acceptedAudioFingerprint, current));
            HasPendingAudioEdits = pending;
        }
    }

    internal static string DescribeAudioDifference(string accepted, string current)
    {
        try
        {
            using var before = JsonDocument.Parse(accepted); using var after = JsonDocument.Parse(current);
            var found = new List<string>();
            foreach (var group in new[] { "Values", "Actors", "Sounds" })
            {
                var left = before.RootElement.GetProperty(group); var right = after.RootElement.GetProperty(group);
                if (left.ValueKind == JsonValueKind.Object)
                {
                    foreach (var item in left.EnumerateObject())
                        if (!right.TryGetProperty(item.Name, out var other) || other.GetRawText() != item.Value.GetRawText()) found.Add(item.Name + " " + item.Value.GetRawText() + " -> " + (right.TryGetProperty(item.Name, out var now) ? now.GetRawText() : "missing"));
                }
                else
                {
                    var a = left.EnumerateArray().ToArray(); var b = right.EnumerateArray().ToArray();
                    if (a.Length != b.Length) found.Add(group + " count " + a.Length + " -> " + b.Length);
                    for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
                        if (a[i].GetRawText() != b[i].GetRawText()) found.Add(group + "[" + i + "] " + a[i].GetRawText() + " -> " + b[i].GetRawText());
                }
            }
            return found.Count == 0 ? "(none)" : string.Join("; ", found);
        }
        catch (Exception exception) { return "(not readable: " + exception.Message + ")"; }
    }

    private void CaptureAudioDraft()
    {
        var values = DraftProperties.Select(property => (Property: property, Value: property.GetValue(this))).ToArray();
        var actors = Actors.Select(row => (Row: row, row.Voice, row.Speed, row.Random, Pool: row.Pool.ToArray(), row.CrewName)).ToArray();
        var sounds = RecordedSounds.Select(row => (Row: row, row.Enabled)).ToArray();
        var selectedSound = RecordedSound;
        _restoreAudioDraft = (include, withActors, withSounds) =>
        {
            _loading = true;
            try
            {
                foreach (var value in values.Where(value => include(value.Property.Name))) value.Property.SetValue(this, value.Value);
                if (withActors)
                {
                    Actors.Clear();
                    foreach (var actor in actors)
                    {
                        actor.Row.Voice = actor.Voice; actor.Row.Speed = actor.Speed;
                        actor.Row.Random = actor.Random; actor.Row.Pool = actor.Pool.ToArray(); actor.Row.CrewName = actor.CrewName;
                        Actors.Add(actor.Row);
                    }
                }
                if (withSounds)
                {
                    RecordedSounds.Clear();
                    foreach (var sound in sounds) { sound.Row.Enabled = sound.Enabled; RecordedSounds.Add(sound.Row); }
                    RecordedSound = selectedSound;
                }
            }
            finally { _loading = false; }
            WireAudioDraftRows();
            RefreshAudioDraftState();
            OnPropertiesChanged(nameof(RecordedPackStatus), nameof(UseMissionAudio), nameof(AppHandlesMissionAudio), nameof(MissionAudioNote), nameof(CallSignState));
        };
        WireAudioDraftRows();
        _acceptedAudioFingerprint = AudioFingerprint();
        HasPendingAudioEdits = false;
    }

    public bool TryLeaveAudioEdits()
    {
        if (!TryDiscardVariantEdits()) return false;
        if (!HasPendingAudioEdits) return true;
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Audio.DiscardConfirm"))) return false;
        _restoreAudioDraft?.Invoke(_ => true, true, true);
        return true;
    }
}
