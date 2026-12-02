using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SettingsRelocation()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bootstrap = Path.Combine(root, "AppData", "settings.json");
            var store = new CompanionSettingsStore(bootstrap, true);
            var original = new CompanionSettings { Culture = "it-IT", AudioStoragePath = "keep-audio", PttVk = 42 };
            store.Save(original);
            var oldBytes = File.ReadAllBytes(bootstrap);
            var destination = Path.Combine(root, "OtherDiskData");
            original.DataStoragePath = destination;
            store.Save(original);
            True(oldBytes.SequenceEqual(File.ReadAllBytes(bootstrap)), "Migration modified the original settings.");
            var restarted = new CompanionSettingsStore(bootstrap, true);
            Equal(destination, restarted.Load().DataStoragePath);
            Equal("keep-audio", restarted.Load().AudioStoragePath);
            Equal(42, restarted.Load().PttVk);
            original.Culture = "fr-FR";
            restarted.Save(original);
            Equal("fr-FR", new CompanionSettingsStore(bootstrap, true).Load().Culture);

            var retryDestination = Path.Combine(root, "RetryData");
            original.DataStoragePath = retryDestination;
            using (var lockedLocator = new FileStream(bootstrap + ".location.json", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var switchFailed = false;
                try { restarted.Save(original); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { switchFailed = true; }
                True(switchFailed, "Locator fault did not interrupt the switch.");
                Equal(destination, new CompanionSettingsStore(bootstrap, true).Load().DataStoragePath);
                True(File.Exists(Path.Combine(retryDestination, "settings.json")), "Verified copy was lost after failed switch.");
            }
            restarted.Save(original);
            destination = retryDestination;
            Equal(destination, new CompanionSettingsStore(bootstrap, true).Load().DataStoragePath);

            var collision = Directory.CreateDirectory(Path.Combine(root, "Collision")).FullName;
            var collisionFile = Path.Combine(collision, "settings.json");
            File.WriteAllText(collisionFile, "preserve unrelated configuration");
            original.DataStoragePath = collision;
            var rejected = false;
            try { restarted.Save(original); } catch (IOException) { rejected = true; }
            True(rejected, "Conflicting settings were overwritten.");
            Equal("preserve unrelated configuration", File.ReadAllText(collisionFile));
            Equal(destination, restarted.Load().DataStoragePath);

            // An unavailable selected disk must not silently start with defaults.
            File.Move(Path.Combine(destination, "settings.json"), Path.Combine(destination, "saved.json"));
            rejected = false;
            try { restarted.Load(); } catch (IOException) { rejected = true; }
            True(rejected, "Unavailable selected settings silently fell back.");
        }
        finally { Directory.Delete(root, true); }
    }
}
