using System.Windows;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

/// <summary>The training of the MFCC+DTW voice print engine: commands from the most to the least important, one at a time, a partial training is fine.</summary>
public partial class SpeechTrainingWindow : Window
{
    public SpeechTrainingWindow(CompanionViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    private void CloseClick(object sender, RoutedEventArgs args) => Close();
}
