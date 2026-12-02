namespace RandomEverywhereInstaller.Core.Installer;

/// <summary>Which packages an installer session lists: the mission and its objects, the recorded voice packs, or everything.</summary>
public enum PackageScope
{
    All,
    Mission,
    Voices
}

public static class PackageScopes
{
    public static bool IsVoicePack(PackageDefinition definition) => definition.Id.EndsWith("_VOICE_PACK", StringComparison.Ordinal);

    public static bool Includes(PackageScope scope, PackageDefinition definition) => scope switch
    {
        PackageScope.Voices => IsVoicePack(definition),
        PackageScope.Mission => !IsVoicePack(definition),
        _ => true
    };

    /// <summary>A required mission package that is missing: the guided setup installs it, the summary says so and the installer session opens for it.</summary>
    public static bool NeedsSetupInstall(PackageScanResult result) =>
        Includes(PackageScope.Mission, result.Definition) && result.Definition.Required && !result.RequirementSatisfied;

    /// <summary>An optional mission package that is not installed: the setup only offers it, and installs it when the user asks.</summary>
    public static bool IsOptionalMissing(PackageScanResult result) =>
        Includes(PackageScope.Mission, result.Definition) && !result.Definition.Required && !result.RequirementSatisfied;
}
