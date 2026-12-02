using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RandomEverywhereInstaller.App.Services;

internal sealed record InteractiveUserContext(string? EffectiveSid, string? ShellSid, bool? Elevated,
    bool SameSession, string? Error = null)
{
    internal const int DeniedExitCode = 5;

    // Compare token SIDs, not account names, environment variables or guessed profile paths.
    internal bool CanUseProfile(bool allowElevation = false) => Error is null && SameSession &&
        !string.IsNullOrWhiteSpace(EffectiveSid) && EffectiveSid is not ("S-1-5-18" or "S-1-5-19" or "S-1-5-20") &&
        string.Equals(EffectiveSid, ShellSid, StringComparison.Ordinal) &&
        (Elevated == false || allowElevation && Elevated == true);

    internal static InteractiveUserContext Capture()
    {
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            var elevated = ReadTokenNumber(current.AccessToken, 20) != 0; // TokenElevation
            var session = ReadTokenNumber(current.AccessToken, 12); // TokenSessionId
            var shell = GetShellWindow();
            if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out var processId) == 0 || processId == 0)
                return new(current.User?.Value, null, elevated, false, "Desktop shell unavailable");
            using var process = OpenProcess(0x1000, false, processId); // QUERY_LIMITED_INFORMATION only
            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!OpenProcessToken(process, 8, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error()); // TOKEN_QUERY
            using (token)
            using (var shellIdentity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                var sameSession = session == ReadTokenNumber(token, 12);
                if (GetShellWindow() != shell || GetWindowThreadProcessId(shell, out var latestId) == 0 || latestId != processId)
                    return new(current.User?.Value, null, elevated, false, "Desktop shell changed during verification");
                return new(current.User?.Value, shellIdentity.User?.Value, elevated, sameSession);
            }
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException)
        { return new(null, null, null, false, error.GetType().Name + ": " + error.Message); }
    }

    private static int ReadTokenNumber(SafeAccessTokenHandle token, int informationClass)
    {
        if (!GetTokenInformation(token, informationClass, out var number, sizeof(int), out var length) || length != sizeof(int))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return number;
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int information, int length, out int returnLength);
}
