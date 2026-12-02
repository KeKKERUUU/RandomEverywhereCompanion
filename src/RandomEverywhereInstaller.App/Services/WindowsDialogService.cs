using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using RandomEverywhereInstaller.Core.Localization;
using RandomEverywhereInstaller.Core.Services;

namespace RandomEverywhereInstaller.App.Services;

public sealed class WindowsDialogService(ILocalizationService? localization = null) : IUserDialogService
{
    public bool Confirm(string title, string message) => ShowPrompt(title, message, true);

    public bool Confirm(string title, string message, string acceptLabel, string cancelLabel) => ShowPrompt(title, message, true, acceptLabel, cancelLabel);

    public void ShowError(string title, string message) => ShowPrompt(title, message, false, error: true);

    public void ShowInformation(string title, string message) => ShowPrompt(title, message, false);

    public void ShowNotes(string title, string markdown)
    {
        if (localization is null || Application.Current is null) { ShowInformation(title, markdown); return; }
        Brush Resource(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;
        var close = new Button { Content = localization.GetText("Action.Close"), MinWidth = 120, IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Style = Application.Current.TryFindResource("SecondaryButton") as Style };
        var body = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(close, Dock.Bottom);
        body.Children.Add(close);
        body.Children.Add(new FlowDocumentScrollViewer { IsToolBarVisible = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Document = RandomEverywhereInstaller.App.Infrastructure.MarkdownNotesView.Build(markdown) });
        var workArea = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = title, Content = body, Width = Math.Min(780, workArea.Width), Height = Math.Min(680, workArea.Height),
            Background = Resource("Brush.Window", Brushes.Black), Foreground = Resource("Brush.Text", Brushes.White),
            ResizeMode = ResizeMode.CanResizeWithGrip, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsActive) ?? Application.Current.MainWindow
        };
        close.Click += (_, _) => window.Close();
        window.ShowDialog();
    }

    public IReadOnlyList<string>? Choose(string title, string intro, IReadOnlyList<DialogChoice> choices)
    {
        if (localization is null || Application.Current is null) return IUserDialogService.ChooseByConfirmation(this, title, intro, choices);
        Brush Resource(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;
        var text = Resource("Brush.Text", Brushes.White);
        var muted = Resource("Brush.TextMuted", Brushes.Gray);
        var error = Resource("Brush.Error", Brushes.OrangeRed);
        var boxes = new List<(CheckBox Box, DialogChoice Choice)>();
        var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var choice in choices)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = choice.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = choice.IsDestructive ? error : text, TextWrapping = TextWrapping.Wrap });
            if (choice.Detail.Length > 0) content.Children.Add(new TextBlock { Text = choice.Detail, FontSize = 13, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            var box = new CheckBox { Content = content, IsChecked = choice.IsChecked, Margin = new Thickness(0, 0, 0, 10), VerticalContentAlignment = VerticalAlignment.Top, ContentTemplate = null };
            AutomationProperties.SetName(box, choice.Title);
            boxes.Add((box, choice));
            list.Children.Add(box);
        }
        var heading = new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = text, TextWrapping = TextWrapping.Wrap };
        var introText = new TextBlock { Text = intro, FontSize = 14, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        var accept = new Button { Content = localization.GetText("Action.Continue"), MinWidth = 120, Margin = new Thickness(10, 0, 0, 0), Style = Application.Current.TryFindResource("SuccessButton") as Style };
        var cancel = new Button { Content = localization.GetText("Chrome.Cancel"), MinWidth = 120, IsCancel = true, IsDefault = true, Style = Application.Current.TryFindResource("SecondaryButton") as Style };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(cancel); buttons.Children.Add(accept);
        var header = new StackPanel(); header.Children.Add(heading); header.Children.Add(introText);
        var body = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(header, Dock.Top); DockPanel.SetDock(buttons, Dock.Bottom);
        body.Children.Add(header); body.Children.Add(buttons);
        body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list });
        var workArea = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = title, Content = body, Width = Math.Min(720, workArea.Width), Height = Math.Min(620, workArea.Height),
            Background = Resource("Brush.Window", Brushes.Black), Foreground = text,
            ResizeMode = ResizeMode.CanResizeWithGrip, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsActive) ?? Application.Current.MainWindow
        };
        accept.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true ? boxes.Where(pair => pair.Box.IsChecked == true).Select(pair => pair.Choice.Id).ToArray() : null;
    }

    private bool ShowPrompt(string title, string message, bool confirmation, string? acceptLabel = null, string? cancelLabel = null, bool error = false)
    {
        if (localization is null || Application.Current is null)
            return MessageBox.Show(message, title, confirmation ? MessageBoxButton.YesNo : MessageBoxButton.OK,
                error ? ErrorNotificationSound.Shared.NextImage() : MessageBoxImage.Information,
                confirmation ? MessageBoxResult.No : MessageBoxResult.OK) == MessageBoxResult.Yes;
        var prompt = new OperationPrompt(title, message, acceptLabel ?? localization.GetText("Action.Continue"),
            cancelLabel ?? localization.GetText(confirmation ? "Chrome.Cancel" : "Action.Close"), confirmation);
        var workArea = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = title, Content = prompt, Width = Math.Min(680, workArea.Width), MinHeight = 200, MaxHeight = Math.Min(460, workArea.Height), SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsActive)
                ?? Application.Current.MainWindow
        };
        prompt.Decision += accepted => window.DialogResult = accepted;
        window.ContentRendered += (_, _) => prompt.FocusSafeAction();
        return window.ShowDialog() == true;
    }
}
