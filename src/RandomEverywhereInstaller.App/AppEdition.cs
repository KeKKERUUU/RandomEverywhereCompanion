using System.Reflection;

namespace RandomEverywhereInstaller.App;

/// <summary>
/// Defines the companion identity and the exact GitHub release asset name.
/// </summary>
internal static class AppEdition
{
    public const string ProductName = "Random & Everywhere Companion";
    public const string RuntimeDirectoryName = "RandomAndEverywhereInstaller";
    public const string ExecutableAssetName = "RandomAndEverywhereCompanion.exe";
    public const string SetupAssetName = "RandomEverywhereCompanionSetup.exe";


    public static string Version { get; } = ResolveVersion();
    public static string BuildId { get; } = ParseBuildId(typeof(AppEdition).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
    public static string DisplayVersion => BuildId.Length == 0 ? Version : Version + "+" + BuildId;
    /// <summary>Progressive build number (commit count) set at build time; empty when it could not be read.</summary>
    public static string BuildNumber { get; } = ParseBuildNumber(ReadBuildSetting("CompanionBuildNumber"));
    /// <summary>Home-page label: the version and a plain progressive number, no hexadecimal id (reports and updates keep <see cref="DisplayVersion"/>).</summary>
    public static string UiVersion => BuildNumber.Length == 0 ? Version : Version + " (build " + BuildNumber + ")";

    /// <summary>Label of an offered build for the screen: version and progressive build number when the source carries one (a local folder or a published test manifest).</summary>
    internal static string UpdateLabel(RandomEverywhereInstaller.Core.Updates.ApplicationUpdateInfo update) =>
        update.BuildNumber > 0 ? update.Version + " (build " + update.BuildNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : update.DisplayVersion;

    internal static string ParseBuildNumber(string? value) =>
        value is { Length: > 0 and <= 7 } && value.All(char.IsAsciiDigit) ? value.TrimStart('0').PadLeft(1, '0') : string.Empty;

    // These public build settings contain no credentials. A test build never falls back to the stable feed.
    public static string UpdateChannel { get; } = ReadBuildSetting("CompanionUpdateChannel") ?? "stable";
    public static string TestUpdateBaseUrl { get; } = ReadBuildSetting("CompanionTestUpdateBaseUrl") ?? string.Empty;

    private static string? ReadBuildSetting(string key) => typeof(AppEdition).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key.Equals(key, StringComparison.Ordinal))?.Value;

    internal static string ParseBuildId(string? informational)
    {
        var suffix = informational?.Split('+', 2);
        return suffix is { Length: 2 } && suffix[1].Length == 10 && suffix[1].All(Uri.IsHexDigit)
            ? suffix[1].ToLowerInvariant() : string.Empty;
    }

    private static string ResolveVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString(3) ?? "0.0.0"
            : informational.Split('+', 2)[0];
    }
}
