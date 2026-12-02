using System.Reflection;
using System.Windows;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static int SoundIntegrationUiSmoke(Application app)
    {
        using var fixture = new Fixture(savedCommunity: true);
        fixture.Localization.SetCulture("en-US");
        typeof(CompanionViewModel).GetProperty("Section")!.SetValue(fixture.Vm, "Home");
        typeof(CompanionViewModel).GetMethod("SetSoundNotice", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Vm, [fixture.Vm.L["C.SoundIntegration.Pending"], "Isolated fixture: no simulator or audio. Retry uses an injected Ready result; no package files are changed."]);
        var shell = new CompanionWindow(fixture.Vm);
        // Rehost the actual compiled shell content without its startup/Loaded handler.
        var content = shell.Content;
        shell.Content = null;
        var window = new Window
        {
            Title = "Sound integration UI verification — isolated fixture",
            Content = content, DataContext = fixture.Vm, Width = 1060, Height = 700,
            Background = shell.Background, Foreground = shell.Foreground
        };
        window.Closed += (_, _) => app.Shutdown();
        app.Run(window);
        return 0;
    }
}
