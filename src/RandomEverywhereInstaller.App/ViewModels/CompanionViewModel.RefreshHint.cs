using System.IO;
using System.Windows.Input;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.App.ViewModels;

/// <summary>
/// The simulator reads the mission list only when it is told to: with the simulator running, a changed mission or index is not picked up until the
/// REFRESH button on the tablet is pressed. After a change made while the simulator runs, a window with the animation of the steps opens; the same window
/// can be opened by hand from the Mission page, where its button is shown only while the simulator runs.
/// </summary>
public sealed partial class CompanionViewModel
{
    private const string RefreshGifName = "mission-update-steps.gif";
    public ICommand ShowRefreshHintCommand { get; private set; } = null!;
    /// <summary>Asks the window to show the steps; the view model never opens windows itself.</summary>
    public event Action? RefreshHintRequested;
    /// <summary>The button for the steps is offered only while the simulator is running.</summary>
    public bool RefreshHelpVisible => !_disposed && _soundSimulator();
    /// <summary>The animation is embedded in the program (a loose file would not pass the setup payload check and would be missing from single-file builds).</summary>
    public static string RefreshGifResource => "Guides." + RefreshGifName;

    private void InitializeRefreshHint() => ShowRefreshHintCommand = new RelayCommand(() => RefreshHintRequested?.Invoke(), () => RefreshHelpVisible);

    /// <summary>Called after the mission, a language copy or the index changed: opens the REFRESH steps when the simulator is running.</summary>
    private void NoteMissionChanged()
    {
        OnPropertyChanged(nameof(RefreshHelpVisible));
        if (RefreshHelpVisible) RefreshHintRequested?.Invoke();
    }
}
