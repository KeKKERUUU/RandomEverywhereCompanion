using System;
using RandomEverywhereInstaller.Diagnostics;

namespace HPGMissionCompanion
{
    internal static class ReportedFailure
    {
        // Preserve the existing user-facing severity/text, but retain the actual
        // exception (including stack/inner exceptions) before any presentation limits.
        internal static void Report(Exception error, Action present)
        {
            SessionDiagnostics.ReportError(error, "Worker");
            present();
        }
    }
}
