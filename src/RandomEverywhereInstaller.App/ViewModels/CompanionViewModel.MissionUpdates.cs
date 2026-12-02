using System.IO;
using System.Net.Http;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private IMissionUpdateService _missionUpdates = null!;
    private bool _ownsMissionUpdates;
    private MissionUpdateInfo? _publishedMission;
    private AndrewUpdateVersion? _installedMissionRevision;
    private string _missionCheckCommunity = string.Empty;
    private bool _missionPrimaryInstalled;
    private CancellationTokenSource? _missionCancellation;
    private bool _missionUpdateActive;
    private string _missionUpdateActivity = string.Empty;
    public bool MissionUpdateActive { get => _missionUpdateActive; private set => SetProperty(ref _missionUpdateActive, value); }
    public string MissionUpdateActivity { get => _missionUpdateActivity; private set => SetProperty(ref _missionUpdateActivity, value); }

    public ICommand CheckMissionUpdateCommand { get; private set; } = null!;
    public ICommand DownloadMissionUpdateCommand { get; private set; } = null!;
    public ICommand CancelMissionUpdateCommand { get; private set; } = null!;
    public ICommand ImportMissionUpdateCommand { get; private set; } = null!;
    public event Func<string, Task>? MissionUpdateReady;
    public string MissionUpdateNotes => _missionCheckCommunity.Equals(CommunityPath, StringComparison.OrdinalIgnoreCase)
        ? DisplayReleaseNotes(_publishedMission?.Notes) : T("C.MissionUpdate.NoNotes");
    public bool HasMissionUpdate => _publishedMission is not null && _missionPrimaryInstalled &&
        _missionCheckCommunity.Equals(CommunityPath, StringComparison.OrdinalIgnoreCase) &&
        (_installedMissionRevision is null || MissionReleaseVersion.Compare(_publishedMission.Version, _installedMissionRevision) > 0);
    public string MissionUpdateSummary => _publishedMission is null || _missionCheckCommunity != CommunityPath ? T("C.MissionUpdate.Hint") :
        T(HasMissionUpdate ? "C.MissionUpdate.Available" : "C.MissionUpdate.Current",
            _installedMissionRevision?.Display ?? T("C.Mission.Unknown"), _publishedMission.Version.Display);
    public string MissionUpdateSource => _publishedMission is null ? string.Empty :
        $"{_publishedMission.Source} · {_publishedMission.Size / 1048576d:0.0} MB\n{_publishedMission.DownloadUri}\n" +
        T(_publishedMission.Sha256 is null ? "C.MissionUpdate.NoDigest" : "C.MissionUpdate.Digest");

    /// <summary>The line the download page shows for the Basepack: installed version, published version, and whether the installed one is old.</summary>
    public string MissionVersionNote
    {
        get
        {
            var installed = _missionPrimaryInstalled ? _installedMissionRevision?.Display ?? T("C.Mission.Unknown") : T("C.Mission.Missing");
            if (_publishedMission is null || _missionCheckCommunity != CommunityPath) return T("C.Pkg.MissionNotChecked", installed);
            return T(!_missionPrimaryInstalled ? "C.Pkg.MissionNone" : HasMissionUpdate ? "C.Pkg.MissionOld" : "C.Pkg.MissionCurrent", installed, _publishedMission.Version.Display);
        }
    }

    /// <summary>The line of the download page: the published version the quiet check at startup already read; the network is asked only when that check found nothing for this folder.</summary>
    public async Task<string> CheckMissionVersionNoteAsync()
    {
        try
        {
            if (_quietCheck is { IsCompleted: false } running) await running.ConfigureAwait(true);
            if (_publishedMission is not null && _missionCheckCommunity.Equals(CommunityPath, StringComparison.OrdinalIgnoreCase)) return MissionVersionNote;
            var installed = _engine.DetectAndrewPackage(CommunityPath);
            _missionCheckCommunity = CommunityPath;
            _missionPrimaryInstalled = installed.Installed;
            _installedMissionRevision = installed.Installed ? await Task.Run(() => InstallerEngine.ReadInstalledAndrewVersion(installed)).ConfigureAwait(true) : null;
            _publishedMission = await _missionUpdates.CheckAsync(CancellationToken.None).ConfigureAwait(true);
            RefreshMissionUpdatePresentation();
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or TaskCanceledException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Mission version check failed: {0}", error);
        }
        return MissionVersionNote;
    }

    private void InitializeMissionUpdates(IMissionUpdateService? service)
    {
        _ownsMissionUpdates = service is null;
        _missionUpdates = service ?? new MissionUpdateService();
        CheckMissionUpdateCommand = new AsyncRelayCommand(CheckMissionUpdateAsync, () => !IsBusy && HasCommunity);
        DownloadMissionUpdateCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => DownloadMissionUpdateAsync(true)), () => !IsBusy && HasMissionUpdate);
        CancelMissionUpdateCommand = new RelayCommand(() => _missionCancellation?.Cancel(), () => _missionCancellation is not null);
        ImportMissionUpdateCommand = new AsyncRelayCommand(() => RunDisconnectedAsync(() => { Status = T("C.Upd.Opening"); return OpenInstallerAsync(InstallerMode.AndrewUpdateOnly); }), () => !IsBusy && HasCommunity);
    }

    private void RefreshMissionUpdatePresentation()
    {
        OnPropertiesChanged(nameof(MissionUpdateNotes), nameof(MissionUpdateSummary), nameof(MissionUpdateSource), nameof(HasMissionUpdate), nameof(HomeMissionStatus));
        if (_appRow is not null) RefreshUpdateRows();
        RefreshCommands();
    }

    private async Task CheckMissionUpdateAsync()
    {
        // The background check never asks about, nor waits for, audio edits: without this guard unsaved audio edits left the mission row blank (issue 113).
        if (!_quietScope.Value && !TryLeaveAudioEdits()) return;
        using var cancellation = new CancellationTokenSource();
        _missionCancellation = cancellation; RefreshCommands();
        try
        {
            await ExecuteAsync(async () =>
            {
                _publishedMission = null;
                _missionCheckCommunity = CommunityPath;
                var installed = _engine.DetectAndrewPackage(CommunityPath);
                _missionPrimaryInstalled = installed.Installed;
                _installedMissionRevision = await Task.Run(() => InstallerEngine.ReadInstalledAndrewVersion(installed), cancellation.Token).ConfigureAwait(true);
                RefreshMissionUpdatePresentation();
                if (!installed.Installed) { Status = T("C.MissionUpdate.Missing"); StatusColor = "#E2BD7D"; return; }
                // Not being able to reach the release list is not an error of the user: one generic line, the reason goes to the diagnostics.
                try { _publishedMission = await _missionUpdates.CheckAsync(cancellation.Token).ConfigureAwait(true); }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InstallerException or System.Text.Json.JsonException or InvalidDataException)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    System.Diagnostics.Trace.TraceWarning("Mission release check failed: {0}", error.Message);
                    RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(FormattableString.Invariant($"[WARN] [UPDATE] check failed; source={"mission release"}; type={error.GetType().Name}; message={error.Message}"));
                    RefreshMissionUpdatePresentation();
                    Status = T("C.Upd.CannotVerify"); StatusColor = "#E2BD7D";
                    return;
                }
                RefreshMissionUpdatePresentation();
                Status = MissionUpdateSummary;
                StatusColor = HasMissionUpdate ? "#E2BD7D" : "#38D985";
            }).ConfigureAwait(true);
        }
        finally { _missionCancellation = null; RefreshMissionUpdatePresentation(); }
    }

    /// <summary>Downloads, verifies and installs the published mission. A failed check shows an error and installs nothing.</summary>
    /// <param name="confirm">False when the caller already asked the user (the update of everything).</param>
    private async Task<bool> DownloadMissionUpdateAsync(bool confirm)
    {
        if (!HasMissionUpdate || _publishedMission is not { } update || !TryLeaveAudioEdits()) return false;
        // Confirmation precedes cache creation or network activity, not merely Community writes.
        if (confirm && !_dialogs.Confirm(AppEdition.ProductName, T("C.MissionUpdate.Confirm", update.Version.Display))) return false;
        MissionDownloadCache? cache = null;
        var ready = false;
        var receivingProgress = true;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        MissionUpdateActive = true;
        MissionUpdateActivity = T("C.MissionUpdate.Waiting");
        _missionCancellation = cancellation; RefreshCommands();
        try
        {
            await ExecuteAsync(async () =>
            {
                if (!_engine.DetectAndrewPackage(CommunityPath).Installed) throw new IOException(T("C.MissionUpdate.Missing"));
                cache = MissionDownloadCache.Create(CommunityPath, update.Size, DataStoragePath);
                Status = T("C.MissionUpdate.Waiting");
                var progress = new Progress<ApplicationUpdateProgress>(p =>
                {
                    if (!receivingProgress || cancellation.IsCancellationRequested || _disposed) return;
                    Progress = p.Percent;
                    Detail = $"{p.BytesReceived / 1048576d:0.00} / {p.TotalBytes / 1048576d:0.00} MB ({p.Percent:0}%)";
                    MissionUpdateActivity = p.Phase switch
                    {
                        DownloadPhase.Waiting => T("C.MissionUpdate.Waiting"),
                        DownloadPhase.Verifying => T("C.MissionUpdate.Verifying"),
                        _ => T("C.MissionUpdate.Downloading") + " " + Detail
                    };
                    Status = MissionUpdateActivity;
                });
                var digest = await _missionUpdates.DownloadAsync(update, cache.FilePath, progress, cancellation.Token).ConfigureAwait(true);
                cancellation.Token.ThrowIfCancellationRequested();
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Write(
                    $"[INFO] Mission download verified: source={update.Source}; version={update.Version.Display}; bytes={update.Size}; sha256={digest}");
                ready = true;
            }).ConfigureAwait(true);
            receivingProgress = false;
            _missionCancellation = null; RefreshCommands();
            if (cancellation.IsCancellationRequested) return false;
            if (!ready || cache is null || _disposed) { ReportFailureIfAny(); return false; }
            if (MissionUpdateReady is null) throw new InvalidOperationException("Mission update review is not connected.");
            MissionUpdateActivity = T("C.MissionUpdate.Installing");
            IsBusy = true;
            System.Diagnostics.Trace.TraceInformation("Mission update installer handoff; elapsedMs={0}", elapsed.ElapsedMilliseconds);
            await MissionUpdateReady(cache.FilePath).ConfigureAwait(true);
            IsBusy = false;
            if (_disposed) return false;
            MissionUpdateActivity = T("C.MissionUpdate.Refreshing");
            await RefreshInventoryAsync().ConfigureAwait(true);
            _installedMissionRevision = await Task.Run(() => InstallerEngine.ReadInstalledAndrewVersion(_engine.DetectAndrewPackage(CommunityPath))).ConfigureAwait(true);
            RefreshMissionUpdatePresentation();
            if (HasMissionUpdate) return false;
            await CheckTrainScriptAsync(true).ConfigureAwait(true);
            Status = T("C.Upd.MissionDone", update.Version.Display); StatusColor = "#38D985";
            NoteMissionChanged();
            return true;
        }
        catch (Exception error)
        {
            ShowError(error);
            System.Diagnostics.Trace.TraceError("Mission update review failed: {0}", error);
            ReportFailureIfAny();
            return false;
        }
        finally
        {
            receivingProgress = false;
            System.Diagnostics.Trace.TraceInformation("Mission update flow ended; elapsedMs={0}; downloadVerified={1}", elapsed.ElapsedMilliseconds, ready);
            _missionCancellation = null; MissionUpdateActive = false; IsBusy = false;
            cache?.Dispose(); RefreshMissionUpdatePresentation();
        }
    }

    /// <summary>Tells the user in a dialog when the last operation ended in an error; nothing was installed in that case.</summary>
    private void ReportFailureIfAny()
    {
        if (StatusColor == "#F01B3B") _dialogs.ShowError(AppEdition.ProductName, T("C.Upd.Failed", Detail));
    }
}
