using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void IncompletePackageNeverSatisfiesTheWizard()
    {
        var definition = PackageCatalog.All.First(item => item.Required);
        var incomplete = new PackageScanResult(definition, PackageState.Incomplete, null, [], "files missing");
        True(!incomplete.RequirementSatisfied && !incomplete.CanInstall, "An incomplete package neither satisfies a requirement nor looks installable");
        True(new PackageScanResult(definition, PackageState.Installed, null, [], "").RequirementSatisfied, "An installed package satisfies its requirement");
    }
}
