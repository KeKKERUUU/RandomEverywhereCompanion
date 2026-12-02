using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void TooltipContrast()
    {
        var tip = new ToolTip { Content = "SimConnect is included. Select an SDK DLL only as a troubleshooting override." };
        tip.Style = (Style)Application.Current.FindResource(typeof(ToolTip));
        tip.ApplyTemplate();
        tip.Measure(new Size(520, 500));
        Check(((SolidColorBrush)tip.Background).Color == Color.FromRgb(24, 35, 45), "Tooltip reverted to white system background");
        Check(((SolidColorBrush)tip.Foreground).Color == Color.FromRgb(226, 233, 237), "Tooltip text lost contrast");
        Check(tip.ContentTemplate != null && tip.MaxWidth == 520, "Tooltip wrapping is missing");
    }

    private static int TooltipUiSmoke(Application app)
    {
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Shared theme verification — buttons have no actions", Margin = new Thickness(0, 0, 0, 20) });
        foreach (var style in new[] { "SecondaryButton", "PrimaryButton" })
        {
            var button = new Button { Content = style + " — hover for help", Style = (Style)app.FindResource(style),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 20),
                ToolTip = "SimConnect is included. Select an SDK DLL only as a troubleshooting override; normal use requires no manual import." };
            ToolTipService.SetInitialShowDelay(button, 100);
            ToolTipService.SetShowDuration(button, 30000);
            panel.Children.Add(button);
        }
        var window = new Window { Title = "Tooltip contrast verification — isolated fixture", Width = 750, Height = 300,
            Content = panel, Background = (Brush)app.FindResource("Brush.Window") };
        window.Closed += (_, _) => app.Shutdown();
        app.Run(window);
        return 0;
    }
}
