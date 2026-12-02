using System.Security.Principal;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Read-only identity/path context. Never enumerates other profiles or records credentials.</summary>
public static class ExecutionDiagnostics
{
    public static string Capture()
    {
        var identity = "Identity: unavailable";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var current = WindowsIdentity.GetCurrent();
                identity = $"EffectiveUser: {current.Name}; SID: {current.User?.Value}; ElevatedAdmin: {new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator)}";
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            { identity = "Identity unavailable: " + error.GetType().Name; }
        }
        return identity + Environment.NewLine +
            "UserProfile: " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + Environment.NewLine +
            "LocalAppData: " + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Environment.NewLine +
            "RoamingAppData: " + Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    public static string FileContext(string path, Exception error)
    {
        string attributes;
        try { attributes = File.GetAttributes(path).ToString(); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        { attributes = "Unavailable (" + failure.GetType().Name + ")"; }
        return $"Path: {Path.GetFullPath(path)}; Attributes: {attributes}; HResult: 0x{error.HResult:X8}; Error: {error.Message}";
    }
}
