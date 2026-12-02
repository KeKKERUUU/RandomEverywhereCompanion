using System.Collections.ObjectModel;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>One of the three release levels on the Updates page.</summary>
public sealed record ReleaseRingRow(string Title, string Detail, string Notes, ReleaseRingBuild Build, ICommand InstallCommand)
{
    public bool HasNotes => Notes.Length > 0;
}

/// <summary>The release level the user follows for program updates, and a move to another level's build without changing that choice.</summary>
public sealed partial class CompanionViewModel
{
    private readonly HashSet<string> _newerRings = [];
    private bool _checkingIndicators;

    internal async Task RefreshRingIndicatorsAsync()
    {
        if (_checkingIndicators) return;
        _checkingIndicators = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_initializationCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var version = System.Version.Parse(AppEdition.Version);
            var asset = ApplicationUpdateBootstrapper.UpdateAssetName;
            using var feed = OpenTestCatalog();
            _newerRings.Clear();
            UpdateRingIndicators();
            try
            {
                foreach (var row in await feed.ListRingsAsync(asset, version, timeout.Token))
                    if (row.IsNewer && (row.Ring != ReleaseRings.Stable || AppEdition.UpdateChannel != "stable"))
                        _newerRings.Add(row.Ring);
            }
            catch (Exception error) when (IsMetadataFailure(error)) { }
            if (AppEdition.UpdateChannel == "stable" && FollowedRing != ReleaseRings.Stable)
            {
                using var stable = OpenStableCatalog();
                try
                {
                    if (await stable.CheckForUpdateAsync(version, asset, timeout.Token) is not null)
                        _newerRings.Add(ReleaseRings.Stable);
                }
                catch (Exception error) when (IsMetadataFailure(error)) { }
            }
            UpdateRingIndicators();
        }
        finally { _checkingIndicators = false; }
    }

    private void UpdateRingIndicators()
    {
        foreach (var choice in ReleaseRingChoices)
            choice.HasUpdate = choice.Id != FollowedRing && _newerRings.Contains(choice.Id);
    }

    private IReadOnlyList<ReleaseRingBuild> _ringBuilds = [];
    private List<CompanionChoice>? _ringChoices;

    public IReadOnlyList<CompanionChoice> ReleaseRingChoices =>
        _ringChoices ??= ReleaseRings.All.Select(ring => new CompanionChoice(ring, RingName(ring), T("C.Upd.Available"))).ToList();
    public ObservableCollection<ReleaseRingRow> RingRows { get; } = [];
    public bool HasRingRows => RingRows.Count != 0;

    public string FollowedRing
    {
        get => ReleaseRings.Normalize(_settings.ReleaseRing);
        set
        {
            if (value is null) return;
            var ring = ReleaseRings.Normalize(value);
            if (ring == FollowedRing) return;
            if (ring != ReleaseRings.Stable && !ConfirmRing(ring, "C.Ring.Switch", string.Empty))
            {
                // The list already shows the refused entry: it is put back after the selection has finished.
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(FollowedRing)));
                OnPropertyChanged(nameof(FollowedRing));
                return;
            }
            var old = _settings.ReleaseRing;
            _settings.ReleaseRing = ring;
            try { _store.Save(_settings); }
            catch { _settings.ReleaseRing = old; throw; }
            FollowedReleaseRing.Current = ring;
            UpdateRingIndicators();
            OnPropertyChanged(nameof(FollowedRing));
            // An offer found for the previous level is no longer valid.
            _appUpdate = null;
            RefreshUpdateRows();
            RefreshCommands();
            if (_appChecked && !IsBusy) _ = CheckApplicationReleaseAsync();
        }
    }

    private string RingName(string ring) => T("C.Ring." + ring);

    /// <summary>The warning of the alpha and candidate levels; <paramref name="extra"/> adds the details of an installation.</summary>
    private bool ConfirmRing(string ring, string acceptKey, string extra)
    {
        var text = T("C.Ring." + ring + ".Warning");
        if (extra.Length > 0) text += Environment.NewLine + Environment.NewLine + extra;
        return _dialogs.Confirm(T("C.Ring." + ring + ".Title"), text, T(acceptKey), T("Chrome.Cancel"));
    }

    private void RelocalizeRings()
    {
        foreach (var choice in _ringChoices ?? []) choice.RefreshText(RingName(choice.Id), T("C.Upd.Available"));
        ShowRingRows(_ringBuilds);
    }

    private void ShowRingRows(IReadOnlyList<ReleaseRingBuild> builds)
    {
        _ringBuilds = builds;
        RingRows.Clear();
        foreach (var build in builds)
        {
            var detail = build.Update is { } update ? AppEdition.UpdateLabel(update) : T("C.Ring.Empty");
            if (build.State == ReleaseRingState.Installed) detail += " · " + T("PackageState.Installed");
            if (build.State == ReleaseRingState.Older) detail += " · " + T("C.Ring.Older");
            var command = new AsyncRelayCommand(() => InstallRingBuildAsync(build),
                () => !IsBusy && build.State == ReleaseRingState.Available);
            RingRows.Add(new(RingName(build.Ring), detail,
                build.Update is { } chosen ? DisplayReleaseNotes(chosen.Notes) : string.Empty, build, command));
        }
        OnPropertyChanged(nameof(HasRingRows));
    }

    // Moving to a level's build leaves the followed level and the "keep this build" choice as they are.
    private async Task InstallRingBuildAsync(ReleaseRingBuild build)
    {
        if (build is not { State: ReleaseRingState.Available, Update: { } selected } || !TryLeaveAudioEdits()) return;
        var confirm = selected.AssetName == AppEdition.SetupAssetName ? "Update.SetupConfirm" : "Update.AvailableConfirm";
        var details = T(confirm, RingName(build.Ring) + " · " + AppEdition.UpdateLabel(selected), AppEdition.UiVersion);
        if (build.Ring == ReleaseRings.Stable ? !_dialogs.Confirm(T("Update.DialogTitle"), details)
            : !ConfirmRing(build.Ring, "C.Ring.Install", details)) return;
        await RunDisconnectedAsync(() => ExecuteAsync(async () =>
        {
            using var source = OpenTestCatalog();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_initializationCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { await source.VerifyRingSelectionAsync(selected, System.Version.Parse(AppEdition.Version), timeout.Token); }
            catch (ApplicationUpdateException error) when (error.Code == "UPDATE-COMPATIBILITY")
            { BuildCatalogStatus = T("C.Upd.UnprovenCompatibility"); return; }
            await _installer.ApplyApplicationUpdateAsync(selected, source);
        }));
    }
}
