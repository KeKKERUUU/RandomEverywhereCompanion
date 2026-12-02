using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using RandomEverywhereInstaller.App;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void NumericVersionAndTenCharacterBuildIdentity()
    {
        Check(AppEdition.ParseBuildId("1.2.64+AbCdEf1234") == "abcdef1234", "Build ID is not ten normalized hexadecimal characters");
        foreach (var value in new string?[] { null, "1.2.64", "1.2.64+123456789", "1.2.64+12345678901", "1.2.64+not-a-hash", "1.2.64+123456789g", "1.2.64+1234567890.extra" })
            Check(AppEdition.ParseBuildId(value).Length == 0, "Invalid build ID accepted: " + value);
        Check(System.Version.TryParse(AppEdition.Version, out _), "Updater version is no longer numeric");
        var offered = new RandomEverywhereInstaller.Core.Updates.ApplicationUpdateInfo(new Version(1, 2, 64), "local-build-307", "x.exe", new Uri("file:///x.exe"), 1, new string('A', 64))
        { BuildId = "05512204f5", Channel = "local", Sequence = 307, BuildNumber = 307 };
        Check(AppEdition.UpdateLabel(offered) == "1.2.64 (build 307)", "An offered local build is not labelled with its progressive build number");
        Check(AppEdition.UpdateLabel(new RandomEverywhereInstaller.Core.Updates.ApplicationUpdateInfo(new Version(1, 2, 64), "t", "x.exe", new Uri("https://x.example/x.exe"), 1, new string('A', 64)) { BuildId = "05512204f5", Channel = "test", Sequence = 5 }) == "1.2.64+05512204f5", "A published build lost its identity label");
        Check(AppEdition.ParseBuildNumber("304") == "304"&& AppEdition.ParseBuildNumber("0007") == "7" && AppEdition.ParseBuildNumber("0") == "0", "Progressive build number not normalized");
        foreach (var value in new string?[] { null, "", "a5d6c9c", "12345678", "-3", "3.4" })
            Check(AppEdition.ParseBuildNumber(value).Length == 0, "Invalid progressive build number accepted: " + value);
        Check(AppEdition.BuildNumber.Length == 0 || AppEdition.UiVersion == AppEdition.Version + " (build " + AppEdition.BuildNumber + ")", "Home version label does not use the progressive number");
        Check(!AppEdition.UiVersion.Contains('+'), "Home version label still carries the hexadecimal build id");
        var metadata = typeof(AppEdition).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var pieces = metadata.Split('+', 2);
        Check(pieces[0] == "1.0.0", "Application master version differs from the authorized patch version");
        if (pieces.Length == 2)
            Check(AppEdition.BuildId.Length == 10 && metadata.EndsWith("+" + AppEdition.BuildId, StringComparison.Ordinal), "Compiled application metadata did not use the ten-character source ID");
        Check(AppEdition.DisplayVersion == AppEdition.Version + (AppEdition.BuildId.Length == 0 ? "" : "+" + AppEdition.BuildId), "Display identity changed updater semantics");
        var buildSettings = typeof(AppEdition).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        var channels = buildSettings.Where(setting => setting.Key == "CompanionUpdateChannel").ToArray();
        Check(channels.Length == 1 && channels[0].Value is "test" or "stable", "Compiled application does not identify exactly one supported update channel");
        Check(AppEdition.UpdateChannel == channels[0].Value, "Application update channel differs from its compiled metadata");
        var testSources = buildSettings.Where(setting => setting.Key == "CompanionTestUpdateBaseUrl").ToArray();
        Check(testSources.Length == 1 && AppEdition.TestUpdateBaseUrl == testSources[0].Value &&
            Uri.TryCreate(AppEdition.TestUpdateBaseUrl, UriKind.Absolute, out var feed) && feed.Scheme == "https",
            "The public preview channel requires a configured HTTPS feed");
        using var f = new Fixture();
        Check(System.Version.TryParse(f.Vm.Version, out _) && f.Vm.Version == AppEdition.Version, "View-model version is no longer numeric");
        var window = new CompanionWindow(f.Vm);
        try
        {
            window.Measure(new Size(1180, 760)); window.Arrange(new Rect(0, 0, 1180, 760)); window.UpdateLayout(); Pump();
            var label = (TextBlock)window.FindName("BuildIdentityLabel");
            Check(label.Text == "v" + f.Vm.UiVersion, "Compiled footer does not display the progressive build number");
            Check(label.GetBindingExpression(TextBlock.TextProperty)!.ParentBinding.Path.Path == "UiVersion", "Footer still shows the hexadecimal build id instead of the progressive number");
        }
        finally { window.CloseAfterUpdate(); Pump(); }
    }
}
