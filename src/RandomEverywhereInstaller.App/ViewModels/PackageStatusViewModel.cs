using System.IO;
using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed class PackageStatusViewModel
{
    /// <param name="zipFile">An archive of this package was found (downloaded or dropped): the package is not installed yet but can be.</param>
    /// <param name="orAboveText">The localized "(or above)" shown after the version of a package that is still to be downloaded.</param>
    public PackageStatusViewModel(PackageScanResult result, string stateText, string requirementText, string version = "", string zipFile = "", string orAboveText = "", string verificationWarningText = "", bool chosen = true, string verificationDetailText = "", string outdatedWarningText = "", string outdatedDetailText = "")
    {
        Result = result;
        Version = version;
        _orAboveText = orAboveText;
        Name = result.Definition.DisplayName;
        ZipFile = zipFile;
        FileName = result.ArchivePath is null ? result.Detail ?? string.Empty : Path.GetFileName(result.ArchivePath);
        StateText = stateText;
        RequirementText = requirementText;
        Required = result.Definition.Required;
        DownloadUrl = result.Definition.DownloadUrl;
        Detail = result.Detail ?? string.Empty;
        ErrorDetail = result.State == PackageState.Found ? string.Empty : Detail;
        VerificationWarning = result.HasVerificationWarning ? (result.IsOutdated && outdatedWarningText.Length > 0 ? outdatedWarningText : verificationWarningText) : string.Empty;
        // The tooltip explaining the short message is in the program language too, never the English diagnostic text.
        VerificationTip = result.HasVerificationWarning && verificationDetailText.Length > 0 ? verificationDetailText : Detail;
        if (result.IsOutdated && outdatedDetailText.Length > 0)
            VerificationTip = outdatedDetailText + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, result.DifferingFiles);
        (StatusGlyph, StatusColor) = result.State switch
        {
            PackageState.Found => ("✓", "#38D985"),
            PackageState.Installed => ("✓", "#38D985"),
            PackageState.OptionalMissing or PackageState.RepairRequired or PackageState.Repairable or PackageState.Incomplete => ("!", "#F3BF5B"),
            PackageState.RequiredMissing => ("×", "#F46D75"),
            PackageState.Ambiguous => ("?", "#FF923D"),
            _ => ("×", "#F46D75")
        };
        if (result.HasVerificationWarning) { StatusGlyph = "!"; StatusColor = "#F3BF5B"; }
        var installed = result.State is PackageState.Installed;
        HasZip = !installed && zipFile.Length > 0;
        ShowChoice = !installed && !result.Definition.Required;
        _chosen = chosen && HasZip;
        // Required and not installed first (no archive before archive), then the optional ones the same way, the installed ones last.
        SortRank = installed ? 4 : (result.Definition.Required ? 0 : 2) + (HasZip ? 1 : 0);
        if (HasZip) StatusColor = "#F3BF5B";
        MinimumVersionText = !installed && result.Definition.MinimumVersion.Length > 0
            ? " · v" + result.Definition.MinimumVersion + (orAboveText.Length > 0 ? " (" + orAboveText + ")" : string.Empty)
            : string.Empty;
    }

    public PackageScanResult Result { get; }
    public string Name { get; }
    public string Author => Result.Definition.Author;
    public string Version { get; }
    /// <summary>Author and version info. If installed, clearly distinguishes detected version from the minimum requirement.</summary>
    public string InfoLine => string.Join(" · ", new[] { Author, VersionInfoText }.Where(part => part.Length > 0));
    private string VersionInfoText
    {
        get
        {
            var isInstalled = Result.State is PackageState.Installed;
            if (!isInstalled) return RequiredVersionText;
            if (Version.Length > 0)
            {
                var cleanVersion = Version.TrimStart('v', 'V');
                var minVersion = Result.Definition.MinimumVersion.TrimStart('v', 'V');
                var isSufficient = System.Version.TryParse(cleanVersion, out var cv) && System.Version.TryParse(minVersion, out var mv)
                    ? cv >= mv
                    : cleanVersion.Equals(minVersion, StringComparison.OrdinalIgnoreCase);
                var showRequirement = minVersion.Length > 0
                    && (Result.HasVerificationWarning || Result.IsOutdated || !isSufficient);
                var req = showRequirement
                    ? $" ({RequirementText}: v{minVersion}{OrAboveSuffix})"
                    : string.Empty;
                return $"v{cleanVersion}{req}";
            }
            return RequiredVersionText.Length > 0 ? $"{RequirementText}: {RequiredVersionText}" : string.Empty;
        }
    }
    private string OrAboveSuffix => _orAboveText.Length > 0 ? " (" + _orAboveText + ")" : string.Empty;
    private string RequiredVersionText => Result.Definition.MinimumVersion.Length > 0 ? "v" + Result.Definition.MinimumVersion + OrAboveSuffix : string.Empty;
    private readonly string _orAboveText;
    public string AuthorLine => (Author.Length > 0 ? " · " + Author : string.Empty) + MinimumVersionText;
    public string MinimumVersionText { get; }
    public bool HasPage => !string.IsNullOrWhiteSpace(DownloadUrl);
    public string ZipFile { get; }
    public bool HasZip { get; }
    /// <summary>An optional addon that is not installed is installed only when the user ticks it; the box works once its archive is there.</summary>
    public bool ShowChoice { get; }
    private bool _chosen;
    public bool IsChosen { get => _chosen; set { if (_chosen == value) return; _chosen = value; ChosenChanged?.Invoke(this); } }
    public Action<PackageStatusViewModel>? ChosenChanged { get; set; }
    public int SortRank { get; }
    /// <summary>Installed and meeting its requirement: nothing to do for this addon.</summary>
    public bool IsInPlace => Result.State is PackageState.Installed && Result.RequirementSatisfied && !Result.HasVerificationWarning;
    public string FileName { get; }
    public string StateText { get; }
    public string RequirementText { get; }
    public string StatusGlyph { get; }
    public string StatusColor { get; }
    public bool Required { get; }
    public string DownloadUrl { get; }
    public bool ShowDownload => !HasZip && Result.State is not PackageState.Found and not PackageState.Installed and not PackageState.Repairable &&
                                !string.IsNullOrWhiteSpace(DownloadUrl);
    public string Detail { get; }
    public string ErrorDetail { get; }
    public string VerificationWarning { get; }
    public string VerificationTip { get; }
    public bool HasVerificationWarning => Result.HasVerificationWarning;
}
