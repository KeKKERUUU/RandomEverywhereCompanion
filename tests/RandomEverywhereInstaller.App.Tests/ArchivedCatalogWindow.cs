using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    // Opt-in: real setup bytes, a local catalog and the normal shell, controls and modal dialog.
    private static void ArchivedCatalogWindow(string origin, string catalogPath, string destination, string stableSetup)
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ||
            ApplicationUpdateBootstrapper.UpdateAssetName != AppEdition.SetupAssetName)
            throw new InvalidOperationException("Expected the installed setup route on a disposable Windows x64 runner.");
        var catalog = File.ReadAllBytes(catalogPath);
        var root = new Uri(origin.TrimEnd('/') + "/");
        const string chosenId = "4e52a84b1d";
        var setupRequests = 0;
        var stableChecks = 0;
        using var fixture = new Fixture();
        fixture.Vm.OpenTestCatalog = () => new R2TestReleaseUpdateService(origin, "22d7776ebc",
            new CatalogTraffic(root, chosenId, catalog, () => setupRequests++));
        using var stableStream = File.OpenRead(stableSetup);
        var stableDigest = Convert.ToHexString(SHA256.HashData(stableStream));
        var name = AppEdition.SetupAssetName;
        var stableMetadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = "v1.2.64", body = "Private stable-channel recovery rehearsal",
            assets = new[] { new { name, digest = "sha256:" + stableDigest, size = stableStream.Length,
                browser_download_url = $"https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/v1.2.64/{name}" } }
        });
        fixture.Vm.OpenStableCatalog = () => new GitHubReleaseUpdateService(new StableFixture(stableMetadata, () => stableChecks++));
        var staged = Path.Combine(destination, name);
        fixture.Installer.StartVerifiedUpdate = (file, digest) =>
        {
            var start = ApplicationUpdateBootstrapper.CreateSetupStartInfo(file, digest);
            File.Copy(start.FileName, staged, overwrite: false);
        };
        var shell = new CompanionWindow(fixture.Localization);
        Application.Current.MainWindow = shell;
        try
        {
            shell.Show(); Pump();
            shell.AttachViewModel(fixture.Vm);
            fixture.Vm.OpenOptionsPage("MissionUpdate");
            var view = (CompanionOptionsView)shell.FindName("InlineOptions");
            var tabs = (TabControl)view.FindName("UpdatesTabs");
            var tab = tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, fixture.Vm.L["C.Upd.TabApp"]));
            ((ISelectionItemProvider)new TabItemAutomationPeer(tab, new TabControlAutomationPeer(tabs)).GetPattern(PatternInterface.SelectionItem)!).Select();
            shell.UpdateLayout(); Pump();
            Button CommandButton(System.Windows.Input.ICommand command) => VisualDescendants(view).OfType<Button>().Single(b => ReferenceEquals(b.Command, command));
            ClickCatalogButton(CommandButton(fixture.Vm.BrowseBuildsCommand));
            WaitCatalog(() => fixture.Vm.HasCatalogBuilds && !fixture.Vm.IsBusy);
            var box = VisualDescendants(view).OfType<ComboBox>().Single(b => ReferenceEquals(b.ItemsSource, fixture.Vm.CatalogBuilds));
            Check(box.SelectedItem is null && !CommandButton(fixture.Vm.InstallCatalogBuildCommand).IsEnabled, "Catalog preselected a release");
            void SelectRow(CatalogBuildRow row)
            {
                var peer = new ComboBoxAutomationPeer(box);
                ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)!).Expand();
                shell.UpdateLayout(); Pump();
                ((ISelectionItemProvider)new ListBoxItemAutomationPeer(row, peer).GetPattern(PatternInterface.SelectionItem)!).Select();
                if (box.IsDropDownOpen) ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)!).Collapse();
                Pump();
                Check(ReferenceEquals(fixture.Vm.SelectedCatalogBuild, row), "Window selection did not reach the bound command");
            }
            var chosen = fixture.Vm.CatalogBuilds.Single(r => r.Update.BuildNumber == 317);
            Check(fixture.Vm.CatalogBuilds.Any(r => r.Update.BuildNumber == 318), "Missing later alternative");
            SelectRow(chosen);
            var install = CommandButton(fixture.Vm.InstallCatalogBuildCommand);
            var before = File.ReadAllBytes(fixture.SettingsPath);
            ConfirmFromCatalog(shell, install, chosen.Label, false);
            Check(setupRequests == 0 && !File.Exists(staged) && before.SequenceEqual(File.ReadAllBytes(fixture.SettingsPath)), "Decline changed settings or staged a setup");
            ConfirmFromCatalog(shell, install, chosen.Label, true);
            WaitCatalog(() => !fixture.Vm.IsBusy && File.Exists(staged));
            Check(setupRequests == 1 && fixture.Store.Load().PendingApplicationPin.EndsWith("/" + chosenId, StringComparison.Ordinal),
                "Unexpected downloaded asset or persisted pin");
            Console.WriteLine("WINDOW PASSED: x64 Companion shell and modal HWNDs; declined then accepted build 317 with 318 available. One verified setup handed off.");

            var stable = fixture.Vm.CatalogBuilds.Single(r => r.Update.Channel == "stable");
            SelectRow(stable);
            var pinned = File.ReadAllBytes(fixture.SettingsPath);
            ConfirmFromCatalog(shell, install, stable.Label, true);
            WaitCatalog(() => fixture.Vm.BuildCatalogStatus == fixture.Vm.L["C.Upd.UnprovenCompatibility"]);
            Check(stableChecks == 2 && setupRequests == 1 && pinned.SequenceEqual(File.ReadAllBytes(fixture.SettingsPath)), "Unqualified stable return changed user data or fetched an installer");
            Console.WriteLine("STABLE GATE PASSED: confirmed equal-version stable revalidated, compatibility warning shown, settings preserved.");
        }
        finally { shell.ExitApplication(); Pump(); }
    }

    private static void ClickCatalogButton(Button button)
    {
        button.BringIntoView();
        Check(button.IsVisible && button.IsEnabled, "Expected a visible, enabled catalog control");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    }

    private static void ConfirmFromCatalog(Window owner, Button install, string label, bool accept)
    {
        var observed = false;
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w != owner && w.IsVisible);
            if (dialog is null) return;
            timer.Stop();
            try
            {
                Check(dialog.Owner == owner && dialog.Content is OperationPrompt && new WindowInteropHelper(owner).Handle != IntPtr.Zero &&
                    new WindowInteropHelper(dialog).Handle != IntPtr.Zero, "Expected real shell and confirmation windows");
                var prompt = (OperationPrompt)dialog.Content;
                Check(((TextBox)prompt.FindName("Message")).Text.Contains(label, StringComparison.Ordinal), "Confirmation names a different build");
                ClickCatalogButton((Button)prompt.FindName(accept ? "AcceptAction" : "CancelAction"));
                observed = true;
            }
            catch (Exception error) { failure = error; dialog.Close(); }
        };
        timer.Start();
        try { ClickCatalogButton(install); WaitCatalog(() => observed || failure is not null); }
        finally { timer.Stop(); }
        if (failure is not null) throw failure;
    }

    private static void WaitCatalog(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready() && clock.Elapsed < TimeSpan.FromMinutes(3)) { Pump(); Thread.Sleep(10); }
        Check(ready(), "Timed out waiting for the catalog window or updater");
    }

    private sealed class StableFixture(byte[] metadata, Action checkedRelease) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath != "/repos/KeKKERUUU/RandomEverywhereCompanion/releases/latest")
                throw new InvalidOperationException("Unexpected stable payload request");
            checkedRelease();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(metadata) });
        }
    }

    private sealed class CatalogTraffic(Uri root, string selected, byte[] catalog, Action downloading)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url == new Uri(root, "test/catalog.json"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(catalog) });
            if (!root.IsBaseOf(url)) throw new IOException("Unexpected archived origin");
            if (url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (url != new Uri(root, $"test/builds/{selected}/{AppEdition.SetupAssetName}")) throw new IOException("Unselected setup requested");
                downloading();
            }
            return base.SendAsync(request, token);
        }
    }
}
