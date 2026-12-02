using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
using System.Windows;
using System.Xml;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.App.Infrastructure;

/// <summary>Only expected operational failures belong at a command boundary.
/// Programming/invariant errors still reach the normal application failure path.</summary>
internal static class CommandFailure
{
    internal static bool IsRecoverable(Exception error)
    {
        // A failed operation plus failed rollback is still recoverable when all
        // recorded causes are operational. Never hide a programmer failure among
        // IO errors, and retain the original aggregate when reporting it.
        if (error is AggregateException aggregate)
            return aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsRecoverable);
        return error is IOException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or Win32Exception
            or HttpRequestException or TimeoutException or FormatException
            or JsonException or XmlException or InstallerException
            or OperationCanceledException || error is ArgumentException and not ArgumentNullException;
    }

    internal static void Report(Exception error, Action<Exception>? onError)
    {
        if (error is not OperationCanceledException)
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(error);
        if (onError is not null)
        {
            onError(error);
            return;
        }

        // A command may supply its view model's localized status/dialog handler.
        // Commands without one still report the actual failure locally, never via
        // the fatal dispatcher handler. Diagnostics remain in the RAM buffer.
        if (error is OperationCanceledException) return;
        MessageBox.Show(error.Message, AppEdition.ProductName, MessageBoxButton.OK, Services.ErrorNotificationSound.Shared.NextImage());
    }
}
