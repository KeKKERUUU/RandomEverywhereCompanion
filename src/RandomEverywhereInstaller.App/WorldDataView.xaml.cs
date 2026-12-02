using System.ComponentModel;
using System.Windows.Controls;
using RandomEverywhereInstaller.App.ViewModels;
namespace RandomEverywhereInstaller.App;
public partial class WorldDataView : UserControl
{
    private bool _syncing;
    public WorldDataView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged old) old.PropertyChanged -= ModelChanged;
            if (e.NewValue is INotifyPropertyChanged model) model.PropertyChanged += ModelChanged;
            SelectTab();
        };
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(CompanionViewModel.WorldKindId)) SelectTab(); }

    private void SelectTab()
    {
        if (DataContext is not CompanionViewModel model) return;
        _syncing = true;
        try { KindTabs.SelectedItem = KindTabs.Items.OfType<TabItem>().FirstOrDefault(tab => (string?)tab.Tag == model.WorldKindId); }
        finally { _syncing = false; }
    }

    private void KindTabsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != KindTabs || _syncing || DataContext is not CompanionViewModel model) return;
        if (KindTabs.SelectedItem is TabItem { Tag: string id }) model.WorldKindId = id;
    }
}
