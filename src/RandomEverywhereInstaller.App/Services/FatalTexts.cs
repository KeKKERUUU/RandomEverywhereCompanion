using System.Reflection;
using RandomEverywhereInstaller.Infrastructure.Localization;

namespace RandomEverywhereInstaller.App.Services;

// Issue 154 C12: the dialogs of the critical errors speak the language of the application. They may run before anything is loaded, so this reads only the embedded
// language files and the saved culture; when anything fails the English text given at the call is used, so an error dialog never fails because of a translation.
internal static class FatalTexts
{
    internal static string T(string key, string english, params object[] arguments)
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var service = new JsonLocalizationService(culture => assembly.GetManifestResourceStream($"RandomEverywhereInstaller.App.Localization.{culture}.json")
                ?? throw new InvalidOperationException("Missing localization resource: " + culture));
            string wanted;
            try { wanted = RandomEverywhereInstaller.Infrastructure.Companion.CompanionSettingsStore.CreateDefault().Load().Culture; }
            catch (Exception) { wanted = System.Globalization.CultureInfo.CurrentUICulture.Name; }
            var culture = service.SupportedCultures.FirstOrDefault(c => string.Equals(c, wanted, StringComparison.OrdinalIgnoreCase))
                ?? service.SupportedCultures.FirstOrDefault(c => c.StartsWith(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase))
                ?? "en-US";
            service.SetCulture(culture);
            var text = service.GetText(key, arguments);
            if (!string.IsNullOrEmpty(text) && !text.StartsWith('[')) return text;
        }
        catch (Exception) { }
        return arguments.Length == 0 ? english : string.Format(System.Globalization.CultureInfo.CurrentCulture, english, arguments);
    }
}
