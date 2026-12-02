using System.IO;
using System.Net.Http;
using System.Text.Json;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// Screen-language files of the mission texts follow the mission, not the program (issue 95): the mission repository publishes uitexts/DE.json, FR.json, IT.json and lists
/// them in the "updates.languages" block of ui-texts.json. They are offered in the Updates page like the other updates, independently of the program release.
/// </summary>
public sealed partial class CompanionViewModel
{
    private UpdateItemRow _languageUpdateRow = null!;
    private IReadOnlyList<MissionLanguageUpdate> _languageUpdates = [];
    private bool _languageCheckFailed;
    private IReadOnlyList<(string Code, string Installed, string Published)> _languageVersions = [];

    private bool LanguageUpdatesPending => _languageUpdateRow is { HasUpdate: true };

    private void InitializeLanguageUpdates()
    {
        _languageUpdateRow = new UpdateItemRow(T("C.Upd.MissionTexts"));
        _languageUpdateRow.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(UpdateItemRow.Selected)) return;
            OnPropertyChanged(nameof(UpdateAllLabel)); RefreshCommands();
        };
    }

    private async Task CheckLanguageUpdatesAsync()
    {
        try
        {
            using var index = new UpdateIndexService();
            var published = await index.GetAsync(CancellationToken.None).ConfigureAwait(true);
            using var service = new MissionTextLanguageUpdateService(MissionTexts);
            _languageUpdates = await Task.Run(() => service.Pending(published)).ConfigureAwait(true);
            _languageVersions = await Task.Run(() => service.Versions(published)).ConfigureAwait(true);
            _languageCheckFailed = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or HttpRequestException or TaskCanceledException)
        {
            _languageUpdates = []; _languageVersions = []; _languageCheckFailed = true;
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] check failed; source=mission screen languages; type={error.GetType().Name}; message={error.Message}"));
        }
        RefreshUpdateRows();
    }

    private void RefreshLanguageUpdateRow()
    {
        _languageUpdateRow.Retitle(T("C.Upd.MissionTexts"));
        var pending = !_updatesLimited && _languageUpdates.Count > 0;
        _languageUpdateRow.HasUpdate = pending;
// One line for the screen translations (issue 99): each language with its version, "installed → published" for the ones to update.
        _languageUpdateRow.Detail = string.Join(", ", _languageVersions.Select(item =>
        {
            var pendingUpdate = _languageUpdates.Any(update => update.Code == item.Code);
            if (item.Published.Length == 0) return item.Code;
            return pendingUpdate ? item.Code + " " + (item.Installed.Length > 0 ? item.Installed : T("C.Upd.LangUnversioned")) + " → " + item.Published : item.Code + " " + item.Published;
        }));
        if (_languageVersions.Count == 0) _languageUpdateRow.Detail = string.Join(", ", _languageUpdates.Select(update => update.Code));
        _languageUpdateRow.State = _languageCheckFailed ? T("C.Upd.StateUnknown") : pending ? T("C.Upd.StateNew") : !_appChecked ? string.Empty : T("C.Upd.StateOk");
    }

    private async Task<bool> InstallLanguageUpdatesAsync()
    {
        var updates = _languageUpdates.ToArray();
        if (updates.Length == 0) return true;
        using var service = new MissionTextLanguageUpdateService(MissionTexts);
        var failures = new List<string>();
        foreach (var update in updates)
        {
            Status = T("C.Upd.LanguagesInstalling", update.Code); StatusColor = "#E2BD7D";
            try { await service.InstallAsync(update, CancellationToken.None).ConfigureAwait(true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or HttpRequestException or TaskCanceledException)
            {
                failures.Add(update.Code + ": " + error.Message);
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] language file not installed; language={update.Code}; type={error.GetType().Name}; message={error.Message}"));
            }
        }
        // The copies of the mission built from older language files are built again; the check below decides what is still pending.
        RefreshMissionTextLanguages();
        await ReapplyMissionTextAsync().ConfigureAwait(true);
        await CheckLanguageUpdatesAsync().ConfigureAwait(true);
        if (failures.Count > 0) { Status = T("C.Upd.LanguagesFailed", string.Join("; ", failures)); StatusColor = "#F01B3B"; return false; }
        return true;
    }
}
