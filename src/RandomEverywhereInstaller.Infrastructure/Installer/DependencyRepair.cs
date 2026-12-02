using RandomEverywhereInstaller.Core.Installer;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

public sealed partial class InstallerEngine
{
    private IReadOnlyList<SharedPackageProtection.Repair> InspectDependencyRepairs(string community)
    {
        var repairs = SharedPackageProtection.Default.InspectRepairs(Path.Combine(community, SharedPackageProtection.PackageName));
        if (repairs.Count > 0) Log.Warning("DEP-REPAIR", "Installed shared objects do not match the verified HEMS precedence.",
            repairs.Select(item => new { item.RelativePath, LocalPatchAvailable = item.LocalSource is not null }));
        return repairs;
    }
    private static InstallerException DependencyZipRequired(int count) => new("DEP-001",
        $"{count} shared HEMS object file(s) need repair and no verified local copy is available. Download the 68ponyGT HEMS Objects ZIP again and add it to the installer. " +
        PackageCatalog.All.Single(package => package.Id == "H145_HEMS_OBJECTS").DownloadUrl);

    private void RepairDependencies(string community, string stage, InstallTransaction transaction, CancellationToken cancellationToken)
    {
        var repairs = InspectDependencyRepairs(community);
        if (repairs.Count == 0) return;
        if (repairs.Any(item => item.LocalSource is null)) throw DependencyZipRequired(repairs.Count(item => item.LocalSource is null));
        cancellationToken.ThrowIfCancellationRequested();
        SharedPackageProtection.Default.StageLocalRepairs(Path.Combine(community, SharedPackageProtection.PackageName), stage, repairs);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.MergePackage(stage, SharedPackageProtection.PackageName, sharedOwner: true); // verified canonical HEMS Objects copies only
        if (InspectDependencyRepairs(community).Count != 0) throw new InstallerException("DEP-002", "Dependency repair verification failed.");
        Log.Success("DEP-REPAIRED", "Verified shared objects restored locally after package ordering.", repairs.Count);
    }
}
