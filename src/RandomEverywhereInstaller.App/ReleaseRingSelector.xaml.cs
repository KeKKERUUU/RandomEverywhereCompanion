using System.Windows.Controls;

namespace RandomEverywhereInstaller.App;

/// <summary>"Update channel" choice shown on the Updates page and the guided setup.</summary>
public partial class ReleaseRingSelector : UserControl
{
    private async void OnDropDownOpened(object sender, EventArgs e)
    {
        if (DataContext is ViewModels.CompanionViewModel vm) await vm.RefreshRingIndicatorsAsync();
    }

    public ReleaseRingSelector() => InitializeComponent();
}
