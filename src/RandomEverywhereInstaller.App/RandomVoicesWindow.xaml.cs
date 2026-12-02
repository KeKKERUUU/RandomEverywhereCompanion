using System.Windows;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App;

/// <summary>The voices a random actor may take (Voices tab, the Pool button of the dispatcher, the ground unit and the heli rescuer).</summary>
public partial class RandomVoicesWindow : Window
{
    public RandomVoicesWindow(RandomVoicesViewModel model, Func<string, string> text)
    {
        InitializeComponent();
        DataContext = new Wrapper(model, text);
        AcceptButton.Content = text("C.Pool.Ok"); CancelButton.Content = text("Chrome.Cancel");
        AllButton.Content = text("C.Pool.All"); NoneButton.Content = text("C.Pool.None");
        CopyButton.Content = text("C.Pool.Copy"); PasteButton.Content = text("C.Pool.Paste"); TestButton.Content = text("C.Pool.Test");
    }

    private void Accept(object sender, RoutedEventArgs args) => DialogResult = true;
    private void Cancel(object sender, RoutedEventArgs args) => DialogResult = false;
    private void CheckClicked(object sender, RoutedEventArgs args) => ((Wrapper)DataContext).Model.RefreshSummary();

    /// <summary>Adds the localized column titles around the editor model.</summary>
    public sealed class Wrapper : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly Func<string, string> text;
        public Wrapper(RandomVoicesViewModel model, Func<string, string> text)
        {
            Model = model; this.text = text;
            model.PropertyChanged += (_, args) => PropertyChanged?.Invoke(this, args);
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public RandomVoicesViewModel Model { get; }
        public string Title => Model.Title;
        public string Summary => Model.Summary;
        public string Message => Model.Message;
        public System.Windows.Data.ListCollectionView View => Model.View;
        public System.Windows.Input.ICommand SortCommand => Model.SortCommand;
        public System.Windows.Input.ICommand CopyCommand => Model.CopyCommand;
        public System.Windows.Input.ICommand PasteCommand => Model.PasteCommand;
        public System.Windows.Input.ICommand TestCommand => Model.TestCommand;
        public System.Windows.Input.ICommand AllCommand => Model.AllCommand;
        public System.Windows.Input.ICommand NoneCommand => Model.NoneCommand;
        public string TitleVoice => text("C.Pool.Voice");
        public string TitleSex => text("C.Pool.Sex");
        public string TitleQuality => text("C.Pool.Quality");
        public string TitleUsed => text("C.Pool.Used");
    }
}
