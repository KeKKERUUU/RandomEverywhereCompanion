using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Infrastructure.Installer;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Issue 112: the mission pack carries Soundai overlays in the DE/IT ambulance folders; without a vehicle pack they must not read as "Incomplete".
    private static void MissionPackSoundOverlaysAreNotVehiclePacks()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            foreach (var marker in new[] { "68ponyGT_DE_Ambulance1_LP", "68ponyGT_IT_Ambulance1_LP" })
            {
                var overlay = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack", "Simobjects", "Airplanes", marker, "Soundai"));
                File.WriteAllText(Path.Combine(overlay.FullName, "soundai.xml"), "<x/>");
            }
            using var engine = new InstallerEngine();
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020);
            foreach (var id in new[] { "DE_VEHICLES", "IT_VEHICLES" })
                Equal(PackageState.OptionalMissing, inventory.Single(result => result.Definition.Id == id).State);

            // A real vehicle pack folder without its aircraft.cfg is still reported as damaged.
            // Keep the Windows casing regression; Unix uses the actual canonical
            // directory spelling for this damaged-package fixture.
            var simObjects = OperatingSystem.IsWindows() ? "Simobjects" : "SimObjects";
            Directory.CreateDirectory(Path.Combine(community, "68ponygt-actionpack-vehicles-de-lp", simObjects, "Airplanes", "68ponyGT_DE_Ambulance1_LP"));
            var damaged = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020).Single(result => result.Definition.Id == "DE_VEHICLES");
            Equal(PackageState.Incomplete, damaged.State);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
