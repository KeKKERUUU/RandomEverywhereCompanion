using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed record CatalogBuildRow(ApplicationUpdateInfo Update, string Label, string Notes, bool Installed);

public sealed partial class CompanionViewModel
{
    internal Func<GitHubReleaseUpdateService> OpenStableCatalog { get; set; } = GitHubReleaseUpdateService.CreateForSelection;
    internal Func<R2TestReleaseUpdateService> OpenTestCatalog { get; set; } =
        () => ApplicationUpdateServiceFactory.CreateRingFeed(AppEdition.UpdateChannel, AppEdition.TestUpdateBaseUrl, AppEdition.BuildId);

    private CatalogBuildRow? _selectedCatalogBuild;
    private string _buildCatalogStatus = string.Empty;
    public ObservableCollection<CatalogBuildRow> CatalogBuilds { get; } = [];
    public bool HasCatalogBuilds => CatalogBuilds.Count != 0;
    public CatalogBuildRow? SelectedCatalogBuild
    {
        get => _selectedCatalogBuild;
        set { if (SetProperty(ref _selectedCatalogBuild, value)) RefreshCommands(); }
    }
    public string BuildCatalogStatus { get => _buildCatalogStatus; private set => SetProperty(ref _buildCatalogStatus, value); }
    public ICommand BrowseBuildsCommand { get; private set; } = null!;
    public ICommand InstallCatalogBuildCommand { get; private set; } = null!;

    public bool KeepCurrentBuild
    {
        get => IsPinnedBuild(_settings, RunningBuildKey);
        set
        {
            if (value == KeepCurrentBuild || RunningBuildKey.Length == 0) return;
            SaveBuildPins(value ? RunningBuildKey : string.Empty, string.Empty);
            if (value) _appUpdate = null;
            RefreshUpdateRows();
            RefreshCommands();
        }
    }

    internal static bool IsPinnedBuild(RandomEverywhereInstaller.Core.Companion.CompanionSettings settings, string key) =>
        ValidKey(key) && (settings.PinnedApplicationBuild == key || settings.PendingApplicationPin == key);

    private void SaveBuildPins(string installed, string pending)
    {
        var old = (_settings.PinnedApplicationBuild, _settings.PendingApplicationPin);
        (_settings.PinnedApplicationBuild, _settings.PendingApplicationPin) = (installed, pending);
        try { _store.Save(_settings); }
        catch { (_settings.PinnedApplicationBuild, _settings.PendingApplicationPin) = old; throw; }
        OnPropertyChanged(nameof(KeepCurrentBuild));
    }

    private void InitializeBuildSelection()
    {
        BrowseBuildsCommand = new AsyncRelayCommand(() => ExecuteAsync(BrowseBuildsAsync), () => !IsBusy);
        InstallCatalogBuildCommand = new AsyncRelayCommand(InstallCatalogBuildAsync,
            () => !IsBusy && SelectedCatalogBuild is { Installed: false });
    }

    private void AddCatalogBuild(ApplicationUpdateInfo update)
    {
        var installed = RunningBuildKey == BuildKey(update.Channel, update.Version.ToString(), update.BuildId);
        var channel = T(update.Channel == "stable" ? "C.Upd.StableRecommended" : "C.Upd.ChannelTest");
        var label = channel + " · " + AppEdition.UpdateLabel(update);
        if (installed) label += " · " + T("PackageState.Installed");
        CatalogBuilds.Add(new(update, label, DisplayReleaseNotes(update.Notes), installed));
    }

    private bool _buildCatalogOpen;

    private void ClearBuildCatalog()
    {
        SelectedCatalogBuild = null;
        CatalogBuilds.Clear();
        OnPropertyChanged(nameof(HasCatalogBuilds));
        BuildCatalogStatus = string.Empty;
        ShowRingRows([]);
    }

    // The same button opens the list of versions and, pressed again, hides it.
    private async Task BrowseBuildsAsync()
    {
        ClearBuildCatalog();
        if (_buildCatalogOpen) { _buildCatalogOpen = false; return; }
        var details = new List<string>();
        using var stable = OpenStableCatalog();
        using var tests = OpenTestCatalog();
        var asset = ApplicationUpdateBootstrapper.UpdateAssetName;
        var lifetime = _initializationCancellation.Token;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { ShowRingRows(await tests.ListRingsAsync(asset, System.Version.Parse(AppEdition.Version), timeout.Token)); }
        catch (Exception error) when (!lifetime.IsCancellationRequested && IsMetadataFailure(error)) { details.Add(T("C.Ring.Unavailable")); }
        try { AddCatalogBuild(await stable.RecommendedStableAsync(asset, timeout.Token)); }
        catch (ApplicationUpdateException error) when (error.Code == "UPDATE-NO-RELEASE") { details.Add(T("C.Upd.AppNoPublicRelease")); }
        catch (Exception error) when (!lifetime.IsCancellationRequested && IsMetadataFailure(error)) { details.Add(T("C.Upd.StableRecommended") + " · " + T("Update.CheckFailed")); }
        try
        {
            var rows = await tests.ListCatalogAsync(asset, timeout.Token);
            foreach (var update in rows) AddCatalogBuild(update);
            if (rows.Count == 0) details.Add(T("C.Upd.NoCatalog"));
        }
        catch (Exception error) when (!lifetime.IsCancellationRequested && IsMetadataFailure(error)) { details.Add(T("C.Upd.NoCatalog")); }
        BuildCatalogStatus = string.Join(Environment.NewLine, details);
        OnPropertyChanged(nameof(HasCatalogBuilds));
        _buildCatalogOpen = true;
    }

    private static bool IsMetadataFailure(Exception error) =>
        error is ApplicationUpdateException or HttpRequestException or OperationCanceledException or JsonException or System.IO.IOException or InvalidOperationException;

    private async Task InstallCatalogBuildAsync()
    {
        if (SelectedCatalogBuild is not { Installed: false } row || !TryLeaveAudioEdits()) return;
        var selected = row.Update;
        var confirm = selected.AssetName == AppEdition.SetupAssetName ? "Update.SetupConfirm" : "Update.AvailableConfirm";
        if (!_dialogs.Confirm(T("Update.DialogTitle"), T(confirm, row.Label, AppEdition.UiVersion))) return;
        await RunDisconnectedAsync(() => ExecuteAsync(async () =>
        {
            using var stable = OpenStableCatalog();
            using var tests = OpenTestCatalog();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_initializationCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var running = System.Version.Parse(AppEdition.Version);
            IApplicationUpdateService source;
            if (selected.Channel == "test")
            {
                try { await tests.VerifySelectionAsync(selected, running, AppEdition.UpdateChannel == "test", timeout.Token); }
                catch (ApplicationUpdateException error) when (error.Code == "UPDATE-COMPATIBILITY")
                { BuildCatalogStatus = T("C.Upd.UnprovenCompatibility"); return; }
                source = tests;
            }
            else
            {
                if (await stable.RecommendedStableAsync(selected.AssetName, timeout.Token) != selected)
                    throw new ApplicationUpdateException("UPDATE-CATALOG", "The stable release changed. Refresh the catalog.");
                if (selected.Version <= running) { BuildCatalogStatus = T("C.Upd.UnprovenCompatibility"); return; }
                source = stable;
            }
            // A cancelled/failed setup leaves the existing build's tracking policy intact.
            var oldPins = (_settings.PinnedApplicationBuild, _settings.PendingApplicationPin);
            var pending = BuildKey(selected.Channel, selected.Version.ToString(), selected.BuildId);
            var started = await _installer.ApplyApplicationUpdateAsync(selected, source,
                () => SaveBuildPins(KeepCurrentBuild ? RunningBuildKey : string.Empty, pending));
            if (!started && _settings.PendingApplicationPin == pending)
                SaveBuildPins(oldPins.PinnedApplicationBuild, oldPins.PendingApplicationPin);
        }));
    }
}
