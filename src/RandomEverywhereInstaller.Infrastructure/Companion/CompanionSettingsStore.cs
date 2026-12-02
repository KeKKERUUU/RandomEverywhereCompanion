using System.Text.Json;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed class CompanionSettingsStore(string path, bool selectableStorage = false)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public static CompanionSettingsStore CreateDefault() => new(
        Path.Combine(CompanionStoragePaths.DefaultDataRoot, "settings.json"), true);
    private string LocatorPath => path + ".location.json";
    private string ResolvePath()
    {
        if (!selectableStorage) return path;
        CompanionStoragePaths.RejectLinks(LocatorPath);
        if (!File.Exists(LocatorPath)) return path;
        var root = JsonSerializer.Deserialize<string>(File.ReadAllText(LocatorPath))
            ?? throw new IOException("The settings storage locator is invalid.");
        var resolved = CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(root), "settings.json");
        if (!File.Exists(resolved)) throw new IOException("The selected settings storage is unavailable: " + resolved);
        return resolved;
    }

    public CompanionSettings Load()
    {
        var active = ResolvePath();
        if (selectableStorage) CompanionStoragePaths.RejectLinks(active);
        try
        {
            if (!File.Exists(active)) return new();
            var settings = JsonSerializer.Deserialize<CompanionSettings>(File.ReadAllText(active));
            if (settings is null && selectableStorage) throw new IOException("The selected settings file is invalid: " + active);
            return settings ?? new();
        }
        catch (Exception exception) when (!selectableStorage && exception is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(CompanionSettings settings)
    {
        var active = ResolvePath();
        var destination = selectableStorage && !string.IsNullOrWhiteSpace(settings.DataStoragePath)
            ? CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(settings.DataStoragePath, settings.CommunityPath), "settings.json")
            : path;
        var moving = !Path.GetFullPath(active).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase);
        var content = JsonSerializer.Serialize(settings, Options);
        if (selectableStorage) CompanionStoragePaths.RejectLinks(destination);
        // A failed/interrupted switch leaves the old locator active. A verified
        // identical copy may be reused on retry; differing settings are never replaced.
        if (moving && File.Exists(destination))
        {
            if (!File.ReadAllText(destination).Equals(content, StringComparison.Ordinal))
                throw new IOException("Settings already exist at the destination; nothing was overwritten: " + destination);
        }
        else WriteVerified(destination, content, overwrite: !moving);
        if (selectableStorage)
            WriteVerified(LocatorPath, JsonSerializer.Serialize(Path.GetDirectoryName(Path.GetFullPath(destination))));
    }

    private static void WriteVerified(string destination, string content, bool overwrite = true)
    {
        CompanionStoragePaths.RejectLinks(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (File.ReadAllText(temporary) != content) throw new IOException("Settings verification failed.");
            CompanionStoragePaths.RejectLinks(destination);
            File.Move(temporary, destination, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
