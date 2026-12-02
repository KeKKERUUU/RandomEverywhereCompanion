using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void WorkFolderDiscoveryLayouts()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            string Make(string profile, params string[] parts)
            {
                var path = Path.Combine([root, profile, .. parts]);
                Directory.CreateDirectory(path);
                return path;
            }

            // Nothing installed: nothing found, and the places searched are named so the person can see where the program looked.
            var empty = CompanionWorkFolderService.Discover(Path.Combine(root, "none-local"), Path.Combine(root, "none-roaming"));
            Equal(0, empty.Found.Count);
            True(empty.Missing.Count >= 4 && empty.Searched.Count == 0 && empty.Refused.Count == 0, "An empty profile must list the missing search places");
            True(CompanionWorkFolderService.LastDiscovery == empty, "The last search must be kept for the message shown to the person");

            // MSFS 2020 from the Microsoft Store.
            var store = Make("store", "local", "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalState", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            var found = CompanionWorkFolderService.Discover(Path.Combine(root, "store", "local"), Path.Combine(root, "store", "roaming"));
            Equal(1, found.Found.Count);
            Equal(store, found.Found[0]);

            // A Store package id that is not the usual one.
            var other = Make("other", "local", "Packages", "Microsoft.FlightSimulator_abcdef12345", "LocalState", "WASM", "hpg-airbus-h160-ap", "work");
            Equal(other, CompanionWorkFolderService.Discover(Path.Combine(root, "other", "local"), Path.Combine(root, "other", "roaming")).Found.Single());

            // MSFS 2020 from Steam, under the roaming profile.
            var steam = Make("steam", "roaming", "Microsoft Flight Simulator", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Equal(steam, CompanionWorkFolderService.Discover(Path.Combine(root, "steam", "local"), Path.Combine(root, "steam", "roaming")).Found.Single());

            // An unusual extra level: the usual layout gives nothing, the search goes a few levels deeper.
            var deep = Make("deep", "roaming", "Microsoft Flight Simulator", "WASM", "extra", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Equal(deep, CompanionWorkFolderService.Discover(Path.Combine(root, "deep", "local"), Path.Combine(root, "deep", "roaming")).Found.Single());

            // Both simulators present: both are listed.
            Make("both", "roaming", "Microsoft Flight Simulator", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Make("both", "roaming", "Microsoft Flight Simulator 2024", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Equal(2, CompanionWorkFolderService.Discover(Path.Combine(root, "both", "local"), Path.Combine(root, "both", "roaming")).Found.Count);

            // A work folder behind a junction is never used, but it is reported as refused instead of disappearing.
            var linked = Make("linked", "roaming", "Microsoft Flight Simulator", "WASM", "MSFS2020", "hpg-airbus-h145-ap");
            var target = Make("linked", "elsewhere");
            var link = Path.Combine(linked, "work");
            CreateTestJunction(link, target);
            if (Directory.Exists(link))
            {
                var result = CompanionWorkFolderService.Discover(Path.Combine(root, "linked", "local"), Path.Combine(root, "linked", "roaming"));
                Equal(0, result.Found.Count);
                Equal(link, result.Refused.Single());
                True(CompanionWorkFolderService.Reject(link) is { Length: > 0 }, "A work folder behind a junction must be rejected with a reason");
                Directory.Delete(link); // removes the junction only
            }

            // Issue 82: a redirected profile (the roaming folder itself is a junction to another drive) must not hide the folder.
            var realRoaming = Make("moved", "elsewhere-roaming", "Microsoft Flight Simulator", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Directory.CreateDirectory(Path.Combine(root, "moved", "local"));
            var roamingLink = Path.Combine(root, "moved", "roaming");
            CreateTestJunction(roamingLink, Path.Combine(root, "moved", "elsewhere-roaming"));
            if (Directory.Exists(roamingLink))
            {
                var viaLink = CompanionWorkFolderService.Discover(Path.Combine(root, "moved", "local"), roamingLink);
                Equal(1, viaLink.Found.Count);
                Equal(0, viaLink.Refused.Count);
                Directory.Delete(roamingLink);
            }
            True(realRoaming.Length > 0, "fixture");

            // The package exists but the mission has not created its work folder yet: the search says so.
            Make("fresh", "roaming", "Microsoft Flight Simulator", "WASM", "MSFS2020", "hpg-airbus-h145-ap");
            var fresh = CompanionWorkFolderService.Discover(Path.Combine(root, "fresh", "local"), Path.Combine(root, "fresh", "roaming"));
            Equal(0, fresh.Found.Count);
            Equal(1, CompanionWorkFolderService.LastPackagesWithoutWork.Count);

            // Both simulators: the folder of the chosen one is picked, by profile and not by sub-folder name (MSFS 2024 keeps an MSFS2020 sub-folder).
            var s2020 = Path.Combine(root, "x", "local", "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalState", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            var s2024 = Path.Combine(root, "x", "local", "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalState", "WASM", "MSFS2020", "hpg-airbus-h145-ap", "work");
            Equal(RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020, CompanionWorkFolderService.EditionOf(s2020));
            Equal(RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2024, CompanionWorkFolderService.EditionOf(s2024));
            Equal(s2020, CompanionWorkFolderService.FirstFor([s2024, s2020], RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020));
            Equal(null, CompanionWorkFolderService.FirstFor([s2024], RandomEverywhereInstaller.Core.Models.SimulatorType.Msfs2020));

            // A folder that is not called work is rejected with a reason; a real one is accepted.
            True(CompanionWorkFolderService.Reject(Path.Combine(root, "store")) is { Length: > 0 }, "A folder not named work must be rejected");
            True(CompanionWorkFolderService.Reject(store) is null, "A real work folder must be accepted");
        }
        finally { Directory.Delete(root, true); }
    }
}
