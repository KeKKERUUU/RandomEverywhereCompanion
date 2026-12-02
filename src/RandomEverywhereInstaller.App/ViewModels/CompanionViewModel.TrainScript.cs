using System.IO;
using System.Net.Http;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// train.json, the custom mission script beside everywhere_all.json: its presence and version are checked with the mission and the Basepack.
/// The user edits it by hand, so the program only replaces it when asked (after a backup), and installs it unasked only when it is missing.
/// </summary>
public sealed partial class CompanionViewModel
{
    private TrainScriptService? _trainScripts;
    private TrainScriptInfo? _trainInfo;
    private UpdateItemRow _trainRow = null!;
    private bool _trainCheckFailed;
    private string _trainError = string.Empty;

    private TrainScriptService TrainScripts => _trainScripts ??= new TrainScriptService();
    private string TrainScriptPath => MissionFolderPath.Length > 0 && Directory.Exists(MissionFolderPath) ? Path.Combine(MissionFolderPath, TrainScriptService.FileName) : string.Empty;
    private bool TrainScriptPending => _trainRow is { HasUpdate: true };

    private void InitializeTrainScript()
    {
        _trainRow = new UpdateItemRow(T("C.Upd.TrainScript"));
        _trainRow.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(UpdateItemRow.Selected)) return;
            OnPropertyChanged(nameof(UpdateAllLabel)); RefreshCommands();
        };
    }

    /// <summary>Compares the local train.json with the published one; with <paramref name="installIfMissing"/> a missing file is fetched at once.</summary>
    private async Task CheckTrainScriptAsync(bool installIfMissing = false)
    {
        var path = TrainScriptPath;
        if (path.Length == 0 || !HasCommunity) { _trainInfo = null; _trainCheckFailed = false; _trainError = string.Empty; RefreshUpdateRows(); return; }
        try
        {
            _trainInfo = await TrainScripts.CheckAsync(CancellationToken.None).ConfigureAwait(true);
            _trainCheckFailed = false; _trainError = string.Empty;
            if (installIfMissing && !File.Exists(path)) await InstallTrainScriptAsync().ConfigureAwait(true);
        }
        catch (Exception error) when (IsTrainFailure(error))
        {
            System.Diagnostics.Trace.TraceWarning("train.json check failed: {0}", error.Message);
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] check failed; source=train.json; type={error.GetType().Name}; message={error.Message}"));
            _trainInfo = null; _trainCheckFailed = true; _trainError = error.Message;
        }
        RefreshUpdateRows();
    }

    private static bool IsTrainFailure(Exception error) => error is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException
        or KeyNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException;

    private async Task InstallTrainScriptAsync()
    {
        if (_trainInfo is not { } info) throw new InvalidOperationException(T("C.Upd.TrainNotChecked"));
        if (TrainScriptPath is not { Length: > 0 } path) throw new InvalidOperationException(T("C.Upd.TrainNoFolder"));
        var backup = await TrainScripts.DownloadAsync(info, path, Path.Combine(DataStoragePath, "train-backups"), CancellationToken.None, CommunityPath).ConfigureAwait(true);
        // Written is not enough: what is on disk now must be the published file.
        if (!string.Equals(TrainScriptService.LocalSha(path), info.BlobSha, StringComparison.OrdinalIgnoreCase)) throw new IOException(T("C.Upd.TrainNotWritten", path));
        _settings.TrainScriptSha = info.BlobSha; _store.Save(_settings);
        RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write("[INFO] train.json installed: version=" + (info.Version ?? "?") + "; commit=" + info.Commit + "; sha=" + info.BlobSha + (backup is null ? string.Empty : "; backup=" + backup));
    }

    /// <summary>Update-all step: the selected script replaces the local one, keeping the previous content in the backup folder. False, with the reason shown, when it did not.</summary>
    private async Task<bool> UpdateTrainScriptAsync()
    {
        try { await InstallTrainScriptAsync().ConfigureAwait(true); }
        catch (Exception error) when (IsTrainFailure(error))
        {
            System.Diagnostics.Trace.TraceWarning("train.json update failed: {0}", error);
            Status = T("C.Upd.TrainFailed", error.Message); StatusColor = "#F01B3B"; Detail = error.Message;
            _trainError = error.Message;
            RefreshUpdateRows();
            return false;
        }
        await CheckTrainScriptAsync().ConfigureAwait(true);
        return true;
    }
    private void RefreshTrainRow()
    {
        _trainRow.Retitle(T("C.Upd.TrainScript"));
        var path = TrainScriptPath;
        if (path.Length == 0 || (_trainInfo is null && !_trainCheckFailed)) { _trainRow.HasUpdate = false; _trainRow.Detail = string.Empty; _trainRow.State = _trainCheckFailed ? T("C.Upd.StateUnknown") : string.Empty; return; }
        if (_trainInfo is null) { _trainRow.HasUpdate = false; _trainRow.Detail = T("C.Upd.CannotVerify"); _trainRow.State = T("C.Upd.StateUnknown"); return; }
        var local = TrainScriptService.LocalSha(path);
        var published = _trainInfo.BlobSha;
        var differs = !string.Equals(local, published, StringComparison.OrdinalIgnoreCase);
        // A copy whose own version is newer than the published one is never offered back as an "update": that would be a rollback.
        var ahead = local is not null && differs && TrainScriptService.CompareVersions(TrainScriptService.LocalVersion(path), _trainInfo.Version) > 0;
        // While the GitHub limit holds, the answers are the saved ones: nothing is offered from them.
        _trainRow.HasUpdate = differs && !ahead && !_updatesLimited;
        // People read the version the script writes itself (SCRIPT_BUILD); the git hash only decides whether the two files differ.
        var localVersion = TrainScriptService.LocalVersion(path) ?? T("C.Upd.TrainNoVersion");
        var publishedVersion = _trainInfo.Version ?? T("C.Upd.TrainNoVersion");
        _trainRow.Detail = local is null ? T("C.Upd.TrainMissing") : ahead ? localVersion : _trainRow.HasUpdate && localVersion != publishedVersion ? localVersion + " → " + publishedVersion : publishedVersion;
        _trainRow.State = local is null ? T("C.Upd.StateMissing")
            : ahead ? T("C.Upd.StateAhead")
            : differs && _updatesLimited ? T("C.Upd.StateUnknown")
            : !_trainRow.HasUpdate ? T("C.Upd.StateOk")
            : string.Equals(_settings.TrainScriptSha, local, StringComparison.OrdinalIgnoreCase) ? T("C.Upd.StateNew") : T("C.Upd.StateEdited");
    }
}
