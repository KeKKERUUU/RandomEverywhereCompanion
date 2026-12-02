using System.IO;
using System.Windows;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>The icon of the program in the notification area: a click shows the window, the menu has Open and Exit.</summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Window _window;
    private readonly Action _exit;
    private System.Windows.Forms.NotifyIcon? _icon;
    private readonly string _open, _exitText, _tip;

    public TrayIconService(Window window, string open, string exitText, string tip, Action exit)
    {
        _window = window; _open = open; _exitText = exitText; _tip = tip; _exit = exit;
    }

    internal event Action? Restored;
    internal bool WasRestored { get; private set; }

    public bool Visible => _icon is { Visible: true };

    public void Show()
    {
        if (_icon is not null) { _icon.Visible = true; return; }
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(_open, null, (_, _) => Restore());
        menu.Items.Add(_exitText, null, (_, _) => _window.Dispatcher.Invoke(_exit));
        System.Drawing.Icon? icon = null;
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/App/app.ico"))?.Stream;
            if (stream is not null) icon = new System.Drawing.Icon(stream);
        }
        catch (Exception exception) when (exception is IOException or UriFormatException or ArgumentException) { }
        _icon = new System.Windows.Forms.NotifyIcon { Icon = icon ?? System.Drawing.SystemIcons.Application, Text = _tip.Length > 60 ? _tip[..60] : _tip, ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, args) => { if (args.Button == System.Windows.Forms.MouseButtons.Left) Restore(); };
    }

    public void Hide() { if (_icon is not null) _icon.Visible = false; }

    /// <summary>Tells the user where the program went when its window is hidden.</summary>
    public void Notify(string title, string text)
    {
        if (_icon is { Visible: true }) _icon.ShowBalloonTip(4000, title, text, System.Windows.Forms.ToolTipIcon.Info);
    }

    public void Restore()
    {
        _window.Dispatcher.Invoke(() =>
        {
            _window.ShowInTaskbar = true;
            if (!_window.IsVisible) _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            WasRestored = true;
            Restored?.Invoke();
        });
    }

    public void Dispose()
    {
        if (_icon is null) return;
        _icon.Visible = false; _icon.Dispose(); _icon = null;
    }
}
