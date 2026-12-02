using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>What the window of the offline mission settings needs from the Companion.</summary>
public sealed record MissionSettingsRequest(MissionSettingsModel Model, Func<bool> SimulatorRunning,
    Func<IReadOnlyDictionary<string, JsonNode?>, string?> Save, Action<IReadOnlyDictionary<string, JsonNode?>> ExportFile, Func<JsonObject?> ImportFile);

public sealed partial class CompanionViewModel
{
    public System.Windows.Input.ICommand OpenMissionSettingsCommand { get; private set; } = null!;
    public event Action<MissionSettingsRequest>? MissionSettingsRequested;

    private void InitializeMissionSettings() => OpenMissionSettingsCommand = new RelayCommand(OpenMissionSettings, () => !IsBusy);

    /// <summary>Issue 153 C06: keys of the application (C.MSet...) come from the language files of the application, keys of the mission screen texts (UI.nnnn) from the installed
    /// translation of the mission for the current language (Italian, German, French); anything else is left to the English text.</summary>
    private Func<string, string?> MissionSettingText()
    {
        var code = _localization.CurrentCulture.Length >= 2 ? _localization.CurrentCulture[..2].ToUpperInvariant() : "EN";
        var file = code == "EN" ? null : MissionTexts.Languages().FirstOrDefault(language => string.Equals(language.Language, code, StringComparison.OrdinalIgnoreCase));
        return key =>
        {
            if (key.StartsWith("C.", StringComparison.Ordinal)) { var text = T(key); return text.StartsWith('[') ? null : text; }
            return file is not null && file.Texts.TryGetValue(key, out var translated) ? (translated.StartsWith("(P)", StringComparison.Ordinal) ? translated[3..] : translated).Trim() : null;
        };
    }

    private string MissionSettingsFolder => Path.Combine(GetDataDirectory("MissionSettings"));

    /// <summary>
    /// Opens the offline mission settings. The simulator must be closed (the mission files are in use), global.json is checked first,
    /// and when it is missing or damaged a configuration saved by the app can be loaded instead.
    /// </summary>
    private void OpenMissionSettings()
    {
        // Report of 2026-11-16: the button once did nothing visible after an installation; every way out is now written to the log and the missing work folder is a dialog, not a status line that is overwritten.
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[INFO] [MSET] offline settings requested; work folder set={WorkPath.Length > 0}; busy={IsBusy}"));
        if (WorkPath.Length == 0) { Status = T("C.World.NoWorkFolder"); StatusColor = "#F01B3B"; _dialogs.ShowError(T("C.MSet.Title"), T("C.World.NoWorkFolder")); return; }
        if (_soundSimulator()) { Status = T("C.MSet.SimRunning"); StatusColor = "#F01B3B"; _dialogs.ShowError(T("C.MSet.Title"), T("C.MSet.SimRunning")); return; }
        var check = MissionSettingsStore.Check(WorkPath);
        JsonObject? values = check.Values;
        JsonObject? restored = null;
        if (check.State != GlobalFileState.Ok)
        {
            var saved = MissionSettingsStore.LastSavedFile(MissionSettingsFolder);
            var reason = T(check.State == GlobalFileState.Missing ? "C.MSet.Missing" : "C.MSet.Damaged", check.Detail);
            if (File.Exists(saved) && _dialogs.Confirm(T("C.MSet.Title"), reason + "\n\n" + T("C.MSet.RestoreAsk")))
            {
                try { restored = MissionSettingsStore.ReadConfiguration(saved); }
                catch (InvalidDataException error) { _dialogs.ShowError(T("C.MSet.Title"), T("C.MSet.RestoreFailed", error.Message)); return; }
            }
            else if (check.State == GlobalFileState.Unreadable) { _dialogs.ShowError(T("C.MSet.Title"), reason + "\n\n" + T("C.MSet.NotTouched")); return; }
            else if (!_dialogs.Confirm(T("C.MSet.Title"), reason + "\n\n" + T("C.MSet.CreateAsk"))) return;
        }
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[INFO] [MSET] global.json state={check.State}; opening the window"));
        var model = new MissionSettingsModel(MissionSettingsModel.LoadCatalog(), values) { Translate = MissionSettingText() };
        if (restored is not null) model.Load(restored);
        var work = WorkPath;
        MissionSettingsRequested?.Invoke(new MissionSettingsRequest(model, _soundSimulator,
            changes =>
            {
                try
                {
                    MissionSettingsStore.Save(work, changes, Path.Combine(GetDataDirectory("Backups"), "Settings"));
                    MissionSettingsStore.WriteConfiguration(MissionSettingsStore.LastSavedFile(MissionSettingsFolder), model.Snapshot());
                    return null;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return T("C.MSet.SaveFailed", error.Message); }
            },
            snapshot =>
            {
                var picker = new SaveFileDialog { Filter = "Mission settings (*.json)|*.json", FileName = "RE-mission-settings.json", Title = T("C.MSet.ToFile"), InitialDirectory = MissionSettingsFolder };
                if (picker.ShowDialog() != true) return;
                try { MissionSettingsStore.WriteConfiguration(picker.FileName, snapshot); _dialogs.ShowInformation(T("C.MSet.Title"), T("C.MSet.FileSaved", picker.FileName)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _dialogs.ShowError(T("C.MSet.Title"), error.Message); }
            },
            () =>
            {
                var picker = new OpenFileDialog { Filter = "Mission settings (*.json)|*.json", Title = T("C.MSet.FromFile"), InitialDirectory = MissionSettingsFolder };
                if (picker.ShowDialog() != true) return null;
                try { return MissionSettingsStore.ReadConfiguration(picker.FileName); }
                catch (Exception error) when (error is IOException or InvalidDataException) { _dialogs.ShowError(T("C.MSet.Title"), T("C.MSet.RestoreFailed", error.Message)); return null; }
            }));
    }
}
