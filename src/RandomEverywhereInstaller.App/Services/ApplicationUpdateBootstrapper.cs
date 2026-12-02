using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>
/// Applies a verified executable update from a short-lived copy after the main process exits.
/// </summary>
internal static class ApplicationUpdateBootstrapper
{
    private const string ApplySwitch = "--apply-update";
    public static string UpdateAssetName => UsesSetup(Environment.ProcessPath ?? string.Empty)
        ? AppEdition.SetupAssetName : AppEdition.ExecutableAssetName;

    internal static bool UsesSetup(string executable) =>
        !string.IsNullOrEmpty(executable) &&
        (IsRegisteredInstall(executable, RegisteredInstallDirectory()) ||
         CompanionStoragePaths.IsWithin(executable, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
         CompanionStoragePaths.IsWithin(executable, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)));

    internal static bool IsRegisteredInstall(string executable, string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) &&
        Path.GetFileName(executable).Equals(AppEdition.ExecutableAssetName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(executable))?.TrimEnd('\\'),
            Path.GetFullPath(directory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string? RegisteredInstallDirectory()
    {
        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var entry = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B86291CF-DB21-4A36-B093-889D2E4761C5}_is1");
            return entry?.GetValue("InstallLocation") as string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }
    private static string UpdateCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppEdition.RuntimeDirectoryName,
        "Updates");
    public static string FailureDetails { get; private set; } = string.Empty;

    public static bool IsApplyRequest(IReadOnlyCollection<string> arguments) =>
        arguments.Contains(ApplySwitch, StringComparer.OrdinalIgnoreCase);

    public static void StartApply(string downloadedExecutable, string expectedSha256)
    {
        var target = Environment.ProcessPath
            ?? throw new InvalidOperationException("The current executable path is unavailable.");
        ValidateExecutablePath(downloadedExecutable, nameof(downloadedExecutable));
        ValidateExecutablePath(target, nameof(target));
        if (UsesSetup(target))
        {
            _ = Process.Start(CreateSetupStartInfo(downloadedExecutable, expectedSha256))
                ?? throw new InvalidOperationException("The verified setup could not be started.");
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = downloadedExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(downloadedExecutable)!
        };
        startInfo.ArgumentList.Add(ApplySwitch);
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(target);
        startInfo.ArgumentList.Add("--wait-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--expected-sha256");
        startInfo.ArgumentList.Add(expectedSha256);

        _ = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The verified update helper could not be started.");
    }

    internal static ProcessStartInfo CreateSetupStartInfo(string setup, string expectedSha256)
    {
        ValidateExecutablePath(setup, nameof(setup));
        ValidateHash(expectedSha256);
        if (!Path.GetFileName(setup).Equals(AppEdition.SetupAssetName, StringComparison.OrdinalIgnoreCase) ||
            !ComputeSha256(setup).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The setup failed its final filename/SHA-256 verification.");
        CompanionStoragePaths.RejectLinks(setup);
        // Let Inno obtain UAC itself; explicit runas would lose original-user credentials.
        // Show the wizard so cancellation and upgrade status remain visible.
        return new ProcessStartInfo(setup)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(setup)!,
            Arguments = "/SP- /NORESTART"
        };
    }

    public static int ApplyAndRestart(IReadOnlyList<string> arguments)
    {
        try
        {
            var target = ReadArgument(arguments, "--target");
            var pidText = ReadArgument(arguments, "--wait-pid");
            var expectedHash = ReadArgument(arguments, "--expected-sha256");
            var source = Environment.ProcessPath
                ?? throw new InvalidOperationException("The update helper path is unavailable.");

            ValidateExecutablePath(source, nameof(source));
            ValidateExecutablePath(target, nameof(target));
            if (!Path.GetFileName(source).Equals(AppEdition.ExecutableAssetName, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(target).Equals(AppEdition.ExecutableAssetName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update executable does not match this application edition.");
            }
            ValidateHash(expectedHash);
            if (!ComputeSha256(source).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The update helper failed its final SHA-256 verification.");
            }

            if (!int.TryParse(pidText, out var processId) || processId <= 0)
            {
                throw new InvalidOperationException("The previous process identifier is invalid.");
            }
            WaitForProcessExit(processId, TimeSpan.FromSeconds(60));

            var targetDirectory = Path.GetDirectoryName(target)
                ?? throw new InvalidOperationException("The installation directory is invalid.");
            var staged = Path.Combine(targetDirectory, $".{Path.GetFileName(target)}.update-new");
            var backup = target + ".previous";
            RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(source, staged, overwrite: true);

            if (File.Exists(target))
            {
                File.Delete(backup);
                RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(staged, target, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(staged, target);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
                WorkingDirectory = targetDirectory
            };
            _ = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The updated application could not be restarted.");
            return 0;
        }
        catch (Exception exception)
        {
            FailureDetails = RandomEverywhereInstaller.Diagnostics.BoundedLogBuffer.Sanitize(exception.ToString(), 65536);
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.ReportError(exception, "Updater");
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync().GetAwaiter().GetResult();
            return 1;
        }
    }

    public static void CleanupPreviousExecutable()
    {
        try
        {
            var current = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(current))
            {
                File.Delete(current + ".previous");
                File.Delete(Path.Combine(Path.GetDirectoryName(current)!, $".{Path.GetFileName(current)}.update-new"));
            }

            CleanupUpdateCache();
        }
        catch
        {
            // Cleanup is best-effort and must not prevent startup.
        }
    }

    private static string ReadArgument(IReadOnlyList<string> arguments, string name)
    {
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (arguments[index].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return arguments[index + 1];
            }
        }
        throw new InvalidOperationException($"Missing update argument: {name}");
    }

    private static void WaitForProcessExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                throw new TimeoutException("The previous application instance did not close in time.");
            }
        }
        catch (ArgumentException)
        {
            // The original process already exited.
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void ValidateExecutablePath(string path, string argumentName)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The executable path is invalid.", argumentName);
        }
    }

    private static void ValidateHash(string value)
    {
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidOperationException("The expected update hash is invalid.");
        }
    }


    private static void CleanupUpdateCache()
    {
        UpdateCacheCleanup.Clean(UpdateCacheDirectory, AppEdition.ExecutableAssetName);
        UpdateCacheCleanup.Clean(UpdateCacheDirectory, AppEdition.SetupAssetName);
    }
}
