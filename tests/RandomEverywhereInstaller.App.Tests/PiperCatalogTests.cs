using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.App.Infrastructure;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static CompanionOptionsView PiperView(Fixture fixture)
    {
        for (var i = 0; i < 240; i++)
            fixture.Vm.CatalogVoices.Add(new CompanionChoice("fixture-" + i, $"en_GB · Voice {i:000} · high", "Fixture · no model downloaded", "en_GB", "high")
            { PreviewKey = "en_GB-alan-medium" });
        fixture.Vm.CatalogLanguages.Add(""); fixture.Vm.CatalogLanguages.Add("en_GB");
        fixture.Vm.CatalogQualities.Add(""); fixture.Vm.CatalogQualities.Add("high");
        var view = fixture.Options(); view.SelectPage("Audio");
        ((TabControl)view.FindName("SyntheticTabs")).SelectedItem = view.FindName("PiperTab");
        return view;
    }

    private static void PiperSelection()
    {
        using var fixture = new Fixture();
        var view = PiperView(fixture);
        view.Measure(new Size(1100, 650)); view.Arrange(new Rect(0, 0, 1100, 650)); view.UpdateLayout();
        var list = (ListBox)view.FindName("PiperVoiceList");
        foreach (var index in new[] { 0, 100, 239, 5, 175, 1, 220, 40 })
        {
            var voice = fixture.Vm.CatalogVoices[index];
            list.ScrollIntoView(voice); list.SelectedItem = voice; view.UpdateLayout(); Pump();
            Check(list.SelectedItems.Count == 1 && ReferenceEquals(list.SelectedItem, fixture.Vm.CatalogVoice), "Recycled selection diverged");
            Check(fixture.Vm.InstallVoiceCommand.CanExecute(null), "Download disabled for selected uninstalled voice");
        }
        var selected = fixture.Vm.CatalogVoice!;
        fixture.Vm.CatalogLanguage = "en_GB"; fixture.Vm.CatalogQuality = "high"; Pump();
        Check(ReferenceEquals(fixture.Vm.CatalogVoice, selected) && list.SelectedItems.Count == 1, "Matching filters lost selection");
        fixture.Vm.MarkCatalogVoiceInstalled(selected); Pump();
        Check(ReferenceEquals(list.SelectedItem, selected) && selected.Installed, "Install replaced selected identity");
        Check(!fixture.Vm.InstallVoiceCommand.CanExecute(null), "Installed voice offered a duplicate download");
        list.SelectedItem = fixture.Vm.CatalogVoices[41]; Pump();
        Check(fixture.Vm.InstallVoiceCommand.CanExecute(null), "Next voice stays disabled after install");
        fixture.Vm.CatalogSearch = "not-found"; Pump();
        Check(list.SelectedItems.Count == 0 && fixture.Vm.CatalogVoice is null && !fixture.Vm.InstallVoiceCommand.CanExecute(null), "Hidden selection survived");
        fixture.Vm.CatalogSearch = ""; list.SelectedItem = selected; Pump();
        Check(list.SelectedItems.Count == 1 && fixture.Vm.PreviewCatalogVoiceCommand.CanExecute(null), "Restored selection or preview unavailable");
        fixture.Vm.CatalogVoice = new CompanionChoice("community", "Community voice");
        Check(!fixture.Vm.PreviewCatalogVoiceCommand.CanExecute(null), "Unknown community sample guessed");
    }

    private sealed class SampleHandler(HttpStatusCode status, byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri!.Host == "rhasspy.github.io", "Sample escaped official host");
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(data) });
        }
    }
    private static void PiperPreviewValidation()
    {
        Check(PiperPreviewSample.Address("en_GB-alan-medium")!.AbsolutePath.EndsWith("/en/en_GB/alan/medium/speaker_0.mp3", StringComparison.Ordinal), "Wrong sample path");
        foreach (var key in new[] { "../voice", "https://evil.test/a", "en_GB-../a-high", "en_GB-a-high?x=1", "" })
            Check(PiperPreviewSample.Address(key) is null, "Unsafe preview key accepted");
        var bytes = PiperPreviewSample.DownloadAsync("en_GB-alan-medium", default, new SampleHandler(HttpStatusCode.OK, "ID3fixture"u8.ToArray())).GetAwaiter().GetResult();
        Check(bytes.Length == 10, "Sample was altered");
        foreach (var response in new[] { (HttpStatusCode.NotFound, "ID3x"u8.ToArray()), (HttpStatusCode.Redirect, "ID3x"u8.ToArray()), (HttpStatusCode.OK, "<html>error"u8.ToArray()), (HttpStatusCode.OK, new byte[PiperPreviewSample.MaximumBytes + 1]) })
        {
            var rejected = false;
            try { PiperPreviewSample.DownloadAsync("en_GB-alan-medium", default, new SampleHandler(response.Item1, response.Item2)).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException) { rejected = true; }
            Check(rejected, "Invalid sample response accepted");
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { PiperPreviewSample.DownloadAsync("en_GB-alan-medium", cancelled.Token, new SampleHandler(HttpStatusCode.OK, "ID3x"u8.ToArray())).GetAwaiter().GetResult(); throw new InvalidOperationException("Cancelled preview downloaded"); }
        catch (OperationCanceledException) { }
    }

    // Explicit manual UI harness: production view/VM, disposable data, no runtime or Community.
    private static int PiperUiSmoke(Application app)
    {
        using var fixture = new Fixture();
        var view = PiperView(fixture);
        var list = (ListBox)view.FindName("PiperVoiceList");
        var status = new TextBlock { Margin = new Thickness(12), Text = "UI fixture: 240 voices; no downloads or simulator. Preview is real only if explicitly clicked." };
        list.SelectionChanged += (_, _) => status.Text = $"Selected count: {list.SelectedItems.Count}; ID: {fixture.Vm.CatalogVoice?.Id ?? "none"}; Download enabled: {fixture.Vm.InstallVoiceCommand.CanExecute(null)}";
        var complete = new Button { Content = "Simulate completed download", Margin = new Thickness(12) };
        complete.Command = new RelayCommand(() =>
        {
            if (fixture.Vm.CatalogVoice is { } selected) fixture.Vm.MarkCatalogVoiceInstalled(selected);
            status.Text = $"Selected count: {list.SelectedItems.Count}; Installed: {fixture.Vm.CatalogVoice?.Installed}; Download enabled: {fixture.Vm.InstallVoiceCommand.CanExecute(null)}";
        });
        var panel = new DockPanel(); DockPanel.SetDock(status, Dock.Bottom); DockPanel.SetDock(complete, Dock.Bottom);
        panel.Children.Add(status); panel.Children.Add(complete); panel.Children.Add(view);
        var window = new Window { Title = "Piper catalogue UI verification — isolated fixture", Width = 1150, Height = 800, Content = panel };
        window.Closed += (_, _) => app.Shutdown();
        app.Run(window);
        Console.WriteLine("Real Piper UI fixture closed; no worker or Community operations.");
        return 0;
    }
}
