using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Core.Installer;

public static class InstallationFlowPolicy
{
    public static bool CanContinueFromArchiveStep(
        InstallerMode mode,
        int inputCount,
        bool exitAvailable) =>
        mode == InstallerMode.FullInstallation || inputCount > 0 || exitAvailable;

    /// <param name="inScope">The packages this installation is about (the mission packages, the voices, or both); all of them when omitted.</param>
    /// <param name="wanted">Optional packages that must be installed too: the recorded voices the user asked for.</param>
    public static bool RequiredPackagesSatisfied(IReadOnlyCollection<PackageScanResult> packages, Func<PackageScanResult, bool>? inScope = null, Func<PackageScanResult, bool>? wanted = null)
    {
        var scoped = inScope is null ? packages.ToArray() : packages.Where(inScope).ToArray();
        var required = scoped.Where(package => package.Definition.Required).ToArray();
        var asked = wanted is null ? [] : scoped.Where(package => !package.Definition.Required && wanted(package)).ToArray();
        var optionalsDone = asked.All(package => package.State == PackageState.Installed);
        // A scope without required packages (only recorded voices) is complete when every wanted one is installed.
        return required.Length > 0
            ? required.All(package => package.RequirementSatisfied) && optionalsDone
            : asked.Length > 0 && optionalsDone;
    }

    public static bool HasPendingChanges(
        IReadOnlyCollection<PackageScanResult> packages,
        AndrewUpdateInspection? cumulativeUpdate) =>
        packages.Any(package => package.CanInstall) || cumulativeUpdate is not null;

    public static bool ShouldExitBeforeAddingInputs(
        IReadOnlyCollection<PackageScanResult> communityInventory,
        int inputCount,
        Func<PackageScanResult, bool>? inScope = null,
        Func<PackageScanResult, bool>? wanted = null) =>
        inputCount == 0 && RequiredPackagesSatisfied(communityInventory, inScope, wanted);

    public static bool ShouldExitAfterScan(
        IReadOnlyCollection<PackageScanResult> scanResults,
        AndrewUpdateInspection? cumulativeUpdate,
        bool inputsScanned,
        Func<PackageScanResult, bool>? inScope = null,
        Func<PackageScanResult, bool>? wanted = null) =>
        inputsScanned &&
        RequiredPackagesSatisfied(scanResults, inScope, wanted) &&
        !HasPendingChanges(scanResults, cumulativeUpdate);
}