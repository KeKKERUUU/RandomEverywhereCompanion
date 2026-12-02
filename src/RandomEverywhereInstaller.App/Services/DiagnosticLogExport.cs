using System.IO;
using System.Windows;
using Microsoft.Win32;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Services;

internal static class DiagnosticLogExport
{
    internal static string? ChooseDestination(string title)
    {
        var picker = new SaveFileDialog { Title = title, Filter = "Diagnostic log (*.log)|*.log", DefaultExt = ".log", AddExtension = true,
            FileName = "RandomEverywhereCompanion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".log", OverwritePrompt = true };
        return picker.ShowDialog() == true ? picker.FileName : null;
    }

    // The runtime part alone may be 2 MB (the whole session), plus the application part and the headers.
    internal const int MaximumSavedCharacters = 3 * 1024 * 1024;
    // The automatic session log also holds what was moved from memory to disk: it may be much larger.
    internal const int MaximumAutoSavedCharacters = 256 * 1024 * 1024;

    // Only callers handling an explicit export click may invoke this method.
    internal static bool SaveSnapshot(string? path, string contents, int limit = MaximumSavedCharacters)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".diagnostic-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, BoundedLogBuffer.Sanitize(contents, limit));
            File.Move(temporary, destination, overwrite: true);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void OfferAfterFailure(string title, string message, string details)
    {
        // Explicit exports remain separate from best-effort background recovery checkpoints.
        if (MessageBox.Show(message + "\n\n" + FatalTexts.T("C.Fatal.SavePrompt", "Save a diagnostic log now? A local recovery checkpoint may contain earlier messages."), title,
            MessageBoxButton.YesNo, MessageBoxImage.None, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { SaveSnapshot(ChooseDestination(FatalTexts.T("C.Fatal.SaveTitle", "Save diagnostic log")), details); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { MessageBox.Show(FatalTexts.T("C.Fatal.NotSaved", "The log could not be saved: {0}", error.Message), title, MessageBoxButton.OK, MessageBoxImage.None); }
    }
}
