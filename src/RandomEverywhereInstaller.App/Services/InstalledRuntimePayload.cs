using System.IO;
using System.Security.Cryptography;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>Installed builds use verified sidecar binaries, never extract a second executable.</summary>
internal static class InstalledRuntimePayload
{
    internal static string Resolve(string appDirectory, TextReader manifest)
    {
        var directory = Path.Combine(appDirectory, "Runtime");
        CompanionStoragePaths.RejectLinks(directory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? line;
        while ((line = manifest.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split('|');
            if (fields.Length != 2 || fields[0].Length == 0 || fields[0] is "." or ".." ||
                Path.GetFileName(fields[0]) != fields[0] || fields[0].Contains(':') ||
                fields[1].Length != 64 || !fields[1].All(Uri.IsHexDigit) || !names.Add(fields[0]))
                throw new InvalidDataException("Invalid installed runtime manifest.");
            var file = Path.Combine(directory, fields[0]);
            CompanionStoragePaths.RejectLinks(file);
            using var stream = File.OpenRead(file);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(fields[1])))
                throw new InvalidDataException("Installed runtime verification failed: " + fields[0] + ". Repair the installation.");
        }
        if (!names.Contains("CompanionRuntime.exe") || !names.Contains("SimConnect.dll"))
            throw new InvalidDataException("Installed runtime manifest is incomplete.");
        return Path.Combine(directory, "CompanionRuntime.exe");
    }
}
