using System.Windows;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

/// <summary>The installed voice packs that have no mapping yet: the user ticks the ones to map.</summary>
public partial class MappingPacksWindow : Window
{
    public MappingPacksWindow(IReadOnlyList<MappingPackRow> packs, Func<string, string> text)
    {
        InitializeComponent();
        Title = text("C.Rec.Generate");
        Heading.Text = text("C.Rec.PickPacks");
        AcceptButton.Content = text("C.Rec.Generate"); CancelButton.Content = text("Chrome.Cancel");
        PackList.ItemsSource = packs;
    }

    private void Accept(object sender, RoutedEventArgs args) => DialogResult = true;
    private void Cancel(object sender, RoutedEventArgs args) => DialogResult = false;
}
