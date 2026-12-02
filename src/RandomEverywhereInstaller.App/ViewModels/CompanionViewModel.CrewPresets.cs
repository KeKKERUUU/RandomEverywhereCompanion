using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed record NamedCrewChoice(string Name, string Language, bool MatchesCurrent)
{
    public override string ToString() => Name;
}

public sealed partial class CompanionViewModel
{
    public ObservableCollection<NamedCrewChoice> CrewPresets { get; } = [];
    private NamedCrewChoice? _crewPreset;
    private string _crewPresetName = "";
    private bool _crewPresetMatchStale;
    private string _crewPresetError = "";
    public NamedCrewChoice? CrewPreset
    {
        get => _crewPreset;
        set
        {
            if (!SetProperty(ref _crewPreset, value)) return;
            if (value is not null) CrewPresetName = value.Name;
            OnPropertyChanged(nameof(CrewPresetStatus)); RefreshCommands();
        }
    }
    public string CrewPresetName { get => _crewPresetName; set { if (SetProperty(ref _crewPresetName, value)) RefreshCommands(); } }
    public string CrewPresetStatus => _crewPresetError.Length > 0 ? _crewPresetError : T(HasPendingAudioEdits ? "C.CrewPreset.Unsaved" : !_crewPresetMatchStale && CrewPreset?.MatchesCurrent == true ? "C.CrewPreset.Matches" : "C.CrewPreset.Hint");
    public ICommand CrewPresetCommand { get; private set; } = null!;

    private void InitializeCrewPresets()
    {
        CrewPresetCommand = new AsyncRelayCommandWithParameter<string>(ManageCrewPresetAsync,
            operation => !IsBusy && (operation is "list" || operation == "save" && CrewPresetName.Trim().Length > 0 ||
                CrewPreset is not null && (operation is "load" or "delete" || CrewPresetName.Trim().Length > 0)));
    }

    private async Task RefreshCrewPresetsAsync()
    {
        try
        {
            var reply = await _runtime!.RequestAsync("crew-presets").ConfigureAwait(true);
            ApplyCrewPresetList(reply);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            _crewPresetError = ErrorTitle(error);
            _crewPresetMatchStale = true;
            OnPropertyChanged(nameof(CrewPresetStatus));
        }
    }

    internal void ApplyCrewPresetList(JsonElement reply)
    {
        var incoming = reply.GetProperty("Presets").EnumerateArray().Select(item => new NamedCrewChoice(
            item.GetProperty("Name").GetString() ?? "", item.GetProperty(nameof(NamedCrewChoice.Language)).GetString() ?? "",
            item.GetProperty("MatchesCurrent").GetBoolean())).ToArray();
        if (incoming.Length > 100 || incoming.Any(p => string.IsNullOrWhiteSpace(p.Name)) ||
            incoming.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != incoming.Length)
            throw new InvalidDataException("Invalid crew preset list.");
        var selected = CrewPreset?.Name;
        var draftName = CrewPresetName;
        _crewPresetMatchStale = HasPendingAudioEdits;
        CrewPresets.Clear();
        foreach (var item in incoming) CrewPresets.Add(item);
        _crewPresetError = "";
        CrewPreset = CrewPresets.FirstOrDefault(p => p.Name == selected) ?? CrewPresets.FirstOrDefault(p => p.MatchesCurrent);
        if (draftName.Length > 0) CrewPresetName = draftName;
        OnPropertyChanged(nameof(CrewPresetStatus)); RefreshCommands();
    }

    private async Task ManageCrewPresetAsync(string? operation)
    {
        if (operation is not ("list" or "save" or "load" or "rename" or "duplicate" or "delete")) return;
        if (operation == "save" && HasPendingAudioEdits)
        { _dialogs.ShowInformation(T("C.CrewPreset.Title"), T("C.CrewPreset.Unsaved")); return; }
        if (operation == "load" && !TryLeaveAudioEdits()) return;
        var name = operation == "save" ? CrewPresetName.Trim() : CrewPreset?.Name ?? "";
        var newName = CrewPresetName.Trim();
        var confirmation = operation == "delete" || operation == "save" && CrewPresets.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (confirmation && !_dialogs.Confirm(T("C.CrewPreset.Title"), T(operation == "delete" ? "C.CrewPreset.DeleteConfirm" : "C.CrewPreset.ReplaceConfirm", name))) return;
        async Task Run()
        {
            await EnsureRuntimeAsync().ConfigureAwait(true);
            var reply = await _runtime!.RequestAsync("crew-presets", new { Operation = operation, Name = name, NewName = newName, Confirmed = confirmation }).ConfigureAwait(true);
            if (operation == "load") ApplySnapshot(reply.GetProperty("State"), true);
            ApplyCrewPresetList(reply);
            if (operation is "save" or "rename" or "duplicate") CrewPreset = CrewPresets.FirstOrDefault(p => p.Name == (operation == "save" ? name : newName));
            Status = T("C.Status.Ready");
        }
        if (operation == "list") await ExecuteAsync(Run).ConfigureAwait(true);
        else await RunDisconnectedAsync(() => ExecuteAsync(Run)).ConfigureAwait(true);
    }
}
