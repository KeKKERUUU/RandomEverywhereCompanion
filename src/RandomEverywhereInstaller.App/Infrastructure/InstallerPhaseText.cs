using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Localization;

namespace RandomEverywhereInstaller.App.Infrastructure;

internal static class InstallerPhaseText
{
    internal static string Get(ILocalizationService localization, InstallerProgress progress)
    {
        var phase = progress.Phase switch
        {
            "Validation" => "Preparing",
            "DiskSpace" => "DiskSpace",
            "Staging" or "Extraction" or "AndrewUpdate" => "Staging",
            "Originals" => "Originals",
            "Merge" => "Merge",
            "Layouts" => "Layouts",
            "MissionIndex" => "MissionIndex",
            "Verification" => "Verification",
            "Commit" => "Commit",
            "Rollback" => "Rollback",
            "Completed" => "Completed",
            _ => null
        };
        return phase is null ? progress.Message : localization.GetText("Install.Phase." + phase);
    }
}
