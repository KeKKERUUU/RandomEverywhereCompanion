using System.Windows;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

/// <summary>Shows how to refresh the mission list on the simulator tablet: the text and the animation of the steps.</summary>
public partial class RefreshHintWindow : Window
{
    public RefreshHintWindow(CompanionViewModel viewModel) { InitializeComponent(); DataContext = viewModel; Animation.GifResource = CompanionViewModel.RefreshGifResource; }
    private void Close_Click(object sender, RoutedEventArgs args) => Close();
}
