using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void ProjectAttribution()
    {
        const string copyright = "Copyright © 2026 Cicers and Andrea Daviero.";
        var assembly = typeof(CompanionWindow).Assembly;
        Check(assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright == copyright,
            "Host metadata does not carry the approved shared copyright.");
        Check(assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ==
            "Cicers and Andrea Daviero / davierosoft", "Host metadata omits a developer.");

        using var fixture = new Fixture();
        var view = fixture.Options();
        view.SelectPage("General");
        foreach (var culture in new[] { "en-US", "it-IT", "de-DE", "fr-FR", "es-ES" })
        {
            fixture.Localization.SetCulture(culture);
            foreach (var width in new[] { 800d, 1000d })
            {
                view.Measure(new Size(width, 640));
                view.Arrange(new Rect(0, 0, width, 640));
                view.UpdateLayout(); Pump();
                var credits = (TextBlock)view.FindName("GeneralCredits");
                Check(credits.Text == fixture.Vm.L["C.Settings.Credits"] &&
                    credits.Text.Contains("Cicers", StringComparison.Ordinal) &&
                    credits.Text.Contains("Andrea Daviero / davierosoft", StringComparison.Ordinal) &&
                    credits.Text.Contains(copyright, StringComparison.Ordinal) &&
                    !credits.Text.Contains("KeKKERUUU", StringComparison.Ordinal),
                    culture + ": localized credits do not identify the approved developers.");
                var position = credits.TranslatePoint(new Point(), view);
                Check(credits.ActualHeight > 0 && position.Y >= 0 &&
                    position.Y + credits.ActualHeight <= 640 &&
                    credits.TextWrapping == TextWrapping.Wrap,
                    culture + ": project credits are clipped or do not wrap.");
            }
        }
    }
}
