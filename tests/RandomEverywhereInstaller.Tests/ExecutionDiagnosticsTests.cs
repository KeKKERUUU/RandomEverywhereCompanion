using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void ExecutionContextIsReadOnly()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var file = Path.Combine(root, "UserCfg.opt");
            File.WriteAllText(file, "private configuration contents");
            var original = File.ReadAllBytes(file);
            var context = ExecutionDiagnostics.Capture();
            True(context.Contains(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.Ordinal), "Resolved local profile missing.");
            True(context.Contains("UserProfile:", StringComparison.Ordinal) && context.Contains("RoamingAppData:", StringComparison.Ordinal), "Profile context missing.");
            if (OperatingSystem.IsWindows()) True(context.Contains("SID:", StringComparison.Ordinal) && context.Contains("ElevatedAdmin:", StringComparison.Ordinal), "Token identity missing.");
            var details = ExecutionDiagnostics.FileContext(file, new UnauthorizedAccessException("fixture denied"));
            True(details.Contains("HResult: 0x80070005", StringComparison.Ordinal), "Access error code missing.");
            True(details.Contains("Attributes:", StringComparison.Ordinal) && details.Contains(file, StringComparison.Ordinal), "File context missing.");
            True(!details.Contains("private configuration", StringComparison.Ordinal), "File content leaked to diagnostic.");
            True(original.SequenceEqual(File.ReadAllBytes(file)), "Diagnostics mutated configuration.");
            File.Delete(file);
            True(ExecutionDiagnostics.FileContext(file, new IOException("fixture")).Contains("Unavailable", StringComparison.Ordinal), "Missing diagnostic target raised instead of reporting.");
        }
        finally { Directory.Delete(root, true); }
    }
}
