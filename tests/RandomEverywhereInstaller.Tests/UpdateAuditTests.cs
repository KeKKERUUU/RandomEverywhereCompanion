using System.Diagnostics;
using System.Net;
using System.Text;
using RandomEverywhereInstaller.Infrastructure.Updates;
using RandomEverywhereInstaller.Core.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SetupReleaseSelectionAndMissingRelease()
    {
        const string asset = "RandomEverywhereCompanionSetup.exe";
        var stableTag = "v1.2.7";
        using var service = new GitHubReleaseUpdateService(new StubHttpMessageHandler(request =>
        {
            Equal("https://api.github.com/repos/KeKKERUUU/RandomEverywhereCompanion/releases/latest",
                request.RequestUri!.AbsoluteUri);
            var response = JsonResponse(CreateReleaseJson(stableTag, asset, 42, new string('A', 64)));
            response.RequestMessage = request;
            return response;
        }));
        var update = service.CheckForUpdateAsync(new Version(1, 2, 6), asset, CancellationToken.None).GetAwaiter().GetResult();
        Equal(asset, update!.AssetName);

        stableTag = "v1.0.0";
        var preview = new Version(1, 2, 64);
        var firstStable = new Version(1, 0, 0);
        Equal(firstStable, service.RecommendedStableAsync(asset, CancellationToken.None).GetAwaiter().GetResult().Version);
        True(service.CheckForUpdateAsync(preview, asset, CancellationToken.None).GetAwaiter().GetResult() is null,
            "A preview using the stable feed must not automatically downgrade to the first stable setup.");
        True(service.CheckForUpdateAsync(firstStable, asset, CancellationToken.None).GetAwaiter().GetResult() is null,
            "The first stable setup must not offer itself after a manual installation.");
        stableTag = "v1.0.1";
        var patch = service.CheckForUpdateAsync(firstStable, asset, CancellationToken.None).GetAwaiter().GetResult();
        Equal(new Version(1, 0, 1), patch!.Version);
        Equal(asset, patch.AssetName);
        Equal($"https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/{stableTag}/{asset}",
            patch.DownloadUri.AbsoluteUri);

        using var missing = new GitHubReleaseUpdateService(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        try
        {
            missing.CheckForUpdateAsync(new Version(1, 2, 6), asset, CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("Missing stable release was silently accepted.");
        }
        catch (ApplicationUpdateException error) { Equal("UPDATE-NO-RELEASE", error.Code); }
    }

    private static void SetupOwnsOnlyProgramFiles()
    {
        var script = File.ReadAllLines(Path.Combine(FindRepositoryRoot(), "tools", "setup", "Companion.iss"));
        var active = script.Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith(';')).ToArray();
        True(active.Contains("PrivilegesRequired=admin"), "Program Files setup needs elevation");
        True(active.Contains(@"DefaultDirName={autopf}\Random & Everywhere Companion"), "Setup destination drifted");
        True(active.Contains("DisableDirPage=no") && active.Contains("UsePreviousAppDir=yes"), "Setup must show the folder choice and remember the previous install");
        True(!active.Any(line => line.Contains("if not Registered then", StringComparison.Ordinal) ||
            line.Contains("ExpandConstant('{tmp}')", StringComparison.Ordinal) ||
            line.Contains("'\\community\\'", StringComparison.Ordinal)), "Setup must not prohibit populated, temporary or simulator destinations");
        True(active.Any(line => line.Contains("GetFinalPathNameByHandleW", StringComparison.Ordinal)) &&
            active.Contains("#include PayloadChecks"), "Windows protection must resolve links and check actual payload destinations");
        True(!active.Contains("[UninstallDelete]") && !active.Contains("[InstallDelete]"), "Setup deletes user data");
        // The only programs started are the Companion itself: optionally at the end of setup, and --remove-autostart at uninstall.
        var launches = active.Where(line => line.StartsWith("Filename:", StringComparison.Ordinal)).ToArray();
        Equal(2, launches.Length);
        True(launches.All(line => line.Contains(@"{app}\RandomAndEverywhereCompanion.exe", StringComparison.Ordinal)), "Setup launches something other than the Companion");
        True(launches.Any(line => line.Contains("postinstall", StringComparison.Ordinal) && line.Contains("skipifsilent", StringComparison.Ordinal) && line.Contains(@"{win}\explorer.exe", StringComparison.Ordinal)), "The launch after setup must be optional, never silent and handed to the user's Explorer so it is not elevated");
        True(launches.Any(line => line.Contains("--remove-autostart", StringComparison.Ordinal)), "Uninstall must remove the simulator startup entry");
        True(launches.Any(line => line.Contains("Check: CanRemoveUserState", StringComparison.Ordinal)) &&
            active.Any(line => line.Contains("'--verify-user-context'", StringComparison.Ordinal)) &&
            active.Contains("VerifiedUninstallUser := Code = 0;") && active.Contains("if not VerifiedUninstallUser then Exit;"),
            "Uninstall must verify interactive identity before autostart or per-user deletion");
        True(active.Any(line => line.Contains("SafeUserDataTree(Folder, 0)", StringComparison.Ordinal)) &&
            active.Any(line => line.Contains("Entry.Attributes and FILE_ATTRIBUTE_REPARSE_POINT", StringComparison.Ordinal)),
            "Uninstall must retain trees containing nested links");
        var appSource = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "RandomEverywhereInstaller.App", "App.xaml.cs"));
        // Capture can be passed to StartupPhase as a method group. Check its
        // presence/order, not one spelling of the invocation; -1 is never valid.
        var capture = appSource.IndexOf("InteractiveUserContext.Capture", StringComparison.Ordinal);
        var profileLoad = appSource.IndexOf("CompanionSettingsStore.CreateDefault().Load()", StringComparison.Ordinal);
        True(capture >= 0 && profileLoad >= 0 && capture < profileLoad &&
            appSource.Contains("if (!userContext.CanUseProfile(allowElevation: true))", StringComparison.Ordinal) &&
            appSource.Contains("if (!userContext.CanUseProfile())", StringComparison.Ordinal),
            "Profile work must be gated before reading current-account settings");
        // User data go only when the uninstall question is answered Yes (never silently, never through a link).
        True(active.Any(line => line.Contains("CurUninstallStepChanged", StringComparison.Ordinal)) &&
            active.Any(line => line.Contains("or UninstallSilent then Exit", StringComparison.Ordinal)) &&
            active.Any(line => line.Contains("MB_YESNO or MB_DEFBUTTON2", StringComparison.Ordinal)) &&
            active.Any(line => line.Contains("CompareText(AddBackslash(ResolvedBase) + Name, ResolvedFolder)", StringComparison.Ordinal)), "Uninstall must ask before removing data, keep them when silent and refuse links");
        var files = active.Where(line => line.StartsWith("Source:", StringComparison.Ordinal)).ToArray();
        Equal(2, files.Length);
        True(active.Contains("#include PayloadFiles"), "Setup must include the validated per-file payload manifest");
        var builder = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "tools", "Build-Setup.ps1"));
        True(builder.Contains("Setup requires InstalledWinX64 output", StringComparison.Ordinal) &&
            builder.Contains("ReparsePoint", StringComparison.Ordinal) &&
            builder.Contains("installed-payload-hashes.json", StringComparison.Ordinal), "Setup builder must verify sidecar payloads and links");
        True(files.All(line => line.Contains("DestDir: \"{app}\"", StringComparison.Ordinal) &&
            !line.Contains('*') && !line.Contains("recursesubdirs", StringComparison.OrdinalIgnoreCase)), "Setup contains broad or external file entries");
        True(active.Any(line => line.Contains("IsDotNetInstalled(net48, 0)", StringComparison.Ordinal)), "Worker prerequisite check is missing");
    }

    private static void UpdateCacheCannotFollowJunctions()
    {
        var root = CreateTemporaryDirectory();
        var cache = Path.Combine(root, "cache");
        var outside = Path.Combine(root, "outside");
        var link = Path.Combine(cache, "linked");
        var rootLink = Path.Combine(root, "root-link");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "RandomAndEverywhereCompanion.exe");
        File.WriteAllText(sentinel, "unrelated user file");
        try
        {
            CreateTestJunction(link, outside);
            CreateTestJunction(rootLink, outside);
            UpdateCacheCleanup.Clean(cache, "RandomAndEverywhereCompanion.exe");
            Equal("unrelated user file", File.ReadAllText(sentinel));
            UpdateCacheCleanup.Clean(rootLink, "RandomAndEverywhereCompanion.exe");
            Equal("unrelated user file", File.ReadAllText(sentinel));
            var nested = Directory.CreateDirectory(Path.Combine(outside, "nested")).FullName;
            var nestedSentinel = Path.Combine(nested, "RandomAndEverywhereCompanion.exe");
            File.WriteAllText(nestedSentinel, "linked ancestor");
            UpdateCacheCleanup.Clean(Path.Combine(rootLink, "nested"), "RandomAndEverywhereCompanion.exe");
            Equal("linked ancestor", File.ReadAllText(nestedSentinel));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(rootLink)) Directory.Delete(rootLink);
            Directory.Delete(root, true);
        }
    }

    private static void CreateTestJunction(string path, string target)
    {
        // Both paths are generated under the test's own unique temporary root.
        // Windows keeps its junction coverage; Unix exercises the same link
        // ownership/rejection contract using a native directory symbolic link.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            True(new DirectoryInfo(path).LinkTarget is not null, "Symbolic-link fixture was not created.");
            return;
        }
        var start = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /J \"{path}\" \"{target}\"",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        True(process.ExitCode == 0, $"Junction fixture failed: {stdout} {stderr}");
    }

    private static void UpdateCachePreservesUnknownAndActiveFiles(bool verifyActiveFile)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var version = Directory.CreateDirectory(Path.Combine(root, "1.2.0")).FullName;
            var asset = Path.Combine(version, "RandomAndEverywhereCompanion.exe");
            File.WriteAllText(asset, "old helper");
            File.WriteAllText(asset + ".partial", "partial");
            File.WriteAllText(Path.Combine(root, "update-error.log"), "diagnostic");
            File.WriteAllText(Path.Combine(version, "personal.txt"), "preserve");
            if (verifyActiveFile)
            {
                using var active = new FileStream(asset, FileMode.Open, FileAccess.Read, FileShare.None);
                UpdateCacheCleanup.Clean(root, "RandomAndEverywhereCompanion.exe");
                True(File.Exists(asset), "An active helper must remain intact.");
            }
            UpdateCacheCleanup.Clean(root, "RandomAndEverywhereCompanion.exe");
            False(File.Exists(asset), "An unlocked obsolete helper should be removed.");
            False(File.Exists(asset + ".partial"), "Partial downloads should be removed.");
            Equal("diagnostic", File.ReadAllText(Path.Combine(root, "update-error.log")));
            Equal("preserve", File.ReadAllText(Path.Combine(version, "personal.txt")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void GitHubUpdaterRejectsWrongDigest()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var payload = Encoding.UTF8.GetBytes("corrupted download");
            var destination = Path.Combine(root, "RandomAndEverywhereCompanion.exe");
            File.WriteAllText(destination, "previous verified executable");
            using var service = new GitHubReleaseUpdateService(new StubHttpMessageHandler(request =>
                new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(payload) }));
            var update = new ApplicationUpdateInfo(new Version(1, 2, 0), "v1.2.0", Path.GetFileName(destination),
                new Uri("https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/v1.2.0/RandomAndEverywhereCompanion.exe"),
                payload.Length, new string('0', 64));
            try
            {
                service.DownloadAsync(update, root, null, CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("An incorrect digest was accepted.");
            }
            catch (ApplicationUpdateException exception) { Equal("UPDATE-HASH", exception.Code); }
            Equal("previous verified executable", File.ReadAllText(destination));
            False(File.Exists(destination + ".partial"), "Rejected bytes must not remain staged.");
        }
        finally { Directory.Delete(root, true); }
    }
}
