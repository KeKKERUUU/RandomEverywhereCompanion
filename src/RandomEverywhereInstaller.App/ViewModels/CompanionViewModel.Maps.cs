using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private int _mapFixCount;
    private string _mapFixError = "";
    private string _missionSoundNotice = "", _missionSoundDetails = "";
    public ICommand FixMapsCommand { get; private set; } = null!;
    public ICommand RepairMissionSoundsCommand { get; private set; } = null!;
    internal Func<BasepackSoundUpdateService> BasepackSoundFactory { get; set; } = static () => new BasepackSoundUpdateService();
    internal Func<string, string, IProgress<InstallerProgress>, CancellationToken, Task<bool>>? BasepackInstallDownload { get; set; }
    private CancellationTokenSource? _basepackCancellation;
    public bool IsUpdatingBasepack => _basepackCancellation is not null;
    public ICommand CancelBasepackCommand { get; private set; } = null!;
    public int MapFixCount => _mapFixCount;
    public bool HasMapFixOffer => _mapFixCount > 0 || _mapFixError.Length > 0;
    public string MapFixStatus => _mapFixError.Length > 0 ? T("C.Maps.CheckFailed") + Environment.NewLine + _mapFixError : _mapFixCount > 0 ? T("C.Maps.Offer", _mapFixCount) : string.Empty;
    public string MissionSoundNotice => _missionSoundNotice;
    public string MissionSoundDetails => _missionSoundDetails;
    public bool HasMissionSoundNotice => _missionSoundNotice.Length > 0;

    // The warnings are shown on the Tools page: a dot on the tab that has one, the text and the fix in the right column. They are not a status-bar button.
    public bool HasMissionTabNotice => HasMissionSoundNotice;
    public bool HasH145TabNotice => HasSoundIntegrationNotice || HasMapFixOffer;
    public bool HasAnyNotice => HasMissionTabNotice || HasH145TabNotice;
    public string NoticesSummary => T(HasAnyNotice ? "C.Notices.Some" : "C.Notices.None");
    public string NoticesColor => HasAnyNotice ? "#E2BD7D" : "#8ACBA6";
    public string HomeToolsStatus => HasAnyNotice ? T("C.Notices.Some") : string.Empty;
    private void RaiseNoticesChanged() => OnPropertiesChanged(nameof(HasMissionTabNotice), nameof(HasH145TabNotice), nameof(HasAnyNotice), nameof(NoticesSummary), nameof(NoticesColor), nameof(HomeToolsStatus));

    private void InitializeMapsAndSounds()
    {
        FixMapsCommand = new AsyncRelayCommand(FixMapsAsync, () => !IsBusy && _mapFixCount > 0 && Directory.Exists(CommunityPath));
        CancelBasepackCommand = new RelayCommand(() => _basepackCancellation?.Cancel(), () => IsUpdatingBasepack);
        // Missing authored assets come from the repository; an absent package enters first installation.
        RepairMissionSoundsCommand = new AsyncRelayCommand(RepairMissionSoundsAsync, () => !IsBusy && Directory.Exists(CommunityPath));
    }

    private async Task<T> RunBasepackOperationAsync<T>(Func<CancellationToken, Task<T>> action)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_initializationCancellation.Token);
        _basepackCancellation = cancellation; OnPropertyChanged(nameof(IsUpdatingBasepack)); RefreshCommands();
        try { return await action(cancellation.Token).ConfigureAwait(true); }
        finally { _basepackCancellation = null; if (!_disposed) { OnPropertyChanged(nameof(IsUpdatingBasepack)); RefreshCommands(); } }
    }

    /// <summary>Looks at the maps of the aircraft and at the mission sounds: both are said once in the interface, not only in a log.</summary>
    internal void RefreshMapAndSoundStatus()
    {
        ApplyMapAndSoundStatus(InspectMapAndSoundStatus(CommunityPath));
    }

    private sealed record MapAndSoundState(int Maps, string MapError, MissionSoundStatus? Sounds, string SoundError);
    private static MapAndSoundState InspectMapAndSoundStatus(string community)
    {
        var maps = 0; var mapError = ""; var soundError = ""; MissionSoundStatus? sounds = null;
        try
        {
            maps = Directory.Exists(community) ? MapTilePatchService.Find(community).Count : 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { mapError = error.Message; }
        try
        {
            sounds = Directory.Exists(community) ? MissionSoundCheck.Inspect(community) : new MissionSoundStatus(0, [], null);
            // A pack without its mapping (older recorded-voice packs and the mission pack do not ship one) is not a fault: the application writes it from the
            // installed sound.xml, an empty or malformed one is set aside and written again (issue 104). The alert stays only when this cannot be done.
            if (sounds is { Present: true, MappingValid: false } && SoundMappingGenerator.Generate(community).Created.Count > 0)
                sounds = MissionSoundCheck.Inspect(community);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { soundError = error.Message; }
        return new(maps, mapError, sounds, soundError);
    }

    private void ApplyMapAndSoundStatus(MapAndSoundState state)
    {
        _mapFixCount = state.Maps; _mapFixError = state.MapError;
        var sounds = state.Sounds;
        _missionSoundNotice = state.SoundError.Length > 0 ? T("C.Sounds.CheckFailed") : sounds is { Present: true } && (!sounds.MappingValid || sounds.Total == 0)
            ? T("C.Sounds.InvalidMapping") : sounds is { Present: true } && sounds.Missing.Count > 0 ? T("C.Sounds.Missing", sounds.Missing.Count, sounds.Total) : "";
        _missionSoundDetails = state.SoundError.Length > 0 ? state.SoundError : string.Join(Environment.NewLine, sounds?.Missing.Take(300) ?? []);
        OnPropertiesChanged(nameof(MapFixCount), nameof(HasMapFixOffer), nameof(MapFixStatus), nameof(MissionSoundNotice), nameof(MissionSoundDetails), nameof(HasMissionSoundNotice));
        RaiseNoticesChanged();
        RefreshCommands();
    }

    private async Task RepairMissionSoundsAsync()
    {
        var sounds = MissionSoundCheck.Inspect(CommunityPath);
        if (!sounds.Present)
        {
            await RunDisconnectedAsync(() => OpenInstallerAsync(InstallerMode.FullInstallation, PackageScope.Mission)).ConfigureAwait(true);
            return;
        }
        await UpdateBasepackSoundsAsync().ConfigureAwait(true);
    }

    /// <summary>Updates every authored Basepack model and XML; recordings and user mappings remain separate.</summary>
    private async Task UpdateBasepackSoundsAsync()
    {
        await ExecuteAsync(() => RunBasepackOperationAsync(async token =>
        {
            if (!await RecoverBasepackSoundsAsync(CancellationToken.None).ConfigureAwait(true))
            {
                Status = SoundIntegrationNotice;
                return false;
            }
            var service = BasepackSoundFactory();
            Status = T("C.Sounds.Checking");
            var plan = await service.PlanAsync(CommunityPath, token).ConfigureAwait(true);
            if (!plan.SourceAvailable) { Status = T("C.Sounds.NoSource"); return false; }
            if (plan.Count == 0) { Status = T("C.Sounds.UpToDate"); RefreshMapAndSoundStatus(); return true; }
            if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Sounds.Confirm", plan.Missing.Count, plan.Changed.Count) + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, plan.Missing.Concat(plan.Changed).Select(file => file.Name).Take(15)))) { Status = T("Status.Cancelled"); return false; }
            var progress = new Progress<InstallerProgress>(value => { Progress = value.OverallPercent; Detail = value.Detail; });
            var result = await service.ApplyAsync(CommunityPath, plan, Path.Combine(GetDataDirectory("Backups"), "Sounds"), DataStoragePath, true, progress, token).ConfigureAwait(true);
            Status = T("C.Sounds.Done", result.Added, result.Replaced);
            Detail = result.BackupPath ?? string.Empty;
            RefreshMapAndSoundStatus();
            return true;
        })).ConfigureAwait(true);
    }

    private async Task FixMapsAsync()
    {
        if (!_dialogs.Confirm(AppEdition.ProductName, T("C.Maps.Confirm", _mapFixCount))) return;
        await ExecuteAsync(async () =>
        {
            var result = await Task.Run(() => MapTilePatchService.Apply(CommunityPath, Path.Combine(GetDataDirectory("Backups"), "Maps"))).ConfigureAwait(true);
            Status = T("C.Maps.Done", result.Files, result.Packages);
            Detail = result.BackupDirectory ?? string.Empty;
            RefreshMapAndSoundStatus();
        }).ConfigureAwait(true);
    }
}
