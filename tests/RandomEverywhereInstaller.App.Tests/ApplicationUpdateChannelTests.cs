using System.Net;
using System.Net.Http;
using System.Reflection;
using RandomEverywhereInstaller.App;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Diagnostics;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void CheckCompanionApplicationRelease(CompanionViewModel vm) =>
        AwaitWizardTask((Task)typeof(CompanionViewModel).GetMethod("CheckApplicationReleaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null)!);

    private static string DifferentTestBuildId => AppEdition.BuildId == "1111111111" ? "2222222222" : "1111111111";

    private static ApplicationUpdateInfo SameVersionTestTarget(string notes)
    {
        var version = Version.Parse(AppEdition.Version);
        var buildId = DifferentTestBuildId;
        var tag = "v" + version + "-test." + buildId;
        var asset = ApplicationUpdateBootstrapper.UpdateAssetName;
        return new(version, tag, asset,
            new Uri("https://updates.example.invalid/test/builds/" + buildId + "/" + asset), 42, new string('a', 64))
        {
            Channel = "test", BuildId = buildId, ReleaseTag = tag, Sequence = 42, Notes = notes
        };
    }

    private static void CatalogDeclineAndPin()
    {
        var dialogs = new RejectingDialogs();
        var updates = new MetadataUpdates { Candidate = SameVersionTestTarget("chosen") };
        using var f = new Fixture(dialogs: dialogs, applicationUpdates: updates);
        var before = System.IO.File.ReadAllBytes(f.SettingsPath);
        f.Vm.SelectedCatalogBuild = new CatalogBuildRow(updates.Candidate, "Chosen build", "chosen", false);
        RunCommand(f.Vm.InstallCatalogBuildCommand);
        Check(dialogs.Confirmations == 1 && updates.Downloads == 0 && before.SequenceEqual(System.IO.File.ReadAllBytes(f.SettingsPath)),
            "Declining the catalog changed settings or downloaded a build");
        const string installed = "stable/1.0.0", chosen = "test/1.2.64/1111111111";
        var settings = f.Store.Load();
        settings.PinnedApplicationBuild = installed;
        settings.PendingApplicationPin = chosen;
        f.Store.Save(settings);
        var restored = f.Store.Load();
        Check(CompanionViewModel.IsPinnedBuild(restored, installed) && CompanionViewModel.IsPinnedBuild(restored, chosen) &&
            !CompanionViewModel.IsPinnedBuild(restored, "test/1.2.64/2222222222"), "After restart the pin followed an unselected build");
        f.Installer.IsBuildPinned = () => CompanionViewModel.IsPinnedBuild(restored, chosen);
        CheckCompanionApplicationRelease(f.Vm);
        Check(!f.Vm.UpdateRows[0].HasUpdate && !f.Vm.UpdateAllCommand.CanExecute(null), "Pinned build still received an aggregate application offer");
    }

    private static void ReleaseChannelNeedsConfirmation()
    {
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(dialogs: dialogs);
        Check(f.Vm.FollowedRing == "stable", "The first channel is not stable");
        var newer = true;
        f.Vm.OpenTestCatalog = () => new R2TestReleaseUpdateService("https://updates.example.invalid", null, new IndicatorFeed(() => newer));
        void RefreshIndicators() => AwaitWizardTask(f.Vm.RefreshRingIndicatorsAsync());
        string[] Dots() => f.Vm.ReleaseRingChoices.Where(choice => choice.HasUpdate).Select(choice => choice.Id).ToArray();
        RefreshIndicators();
        Check(Dots().SequenceEqual(["candidate", "alpha"]), "Eligible alternative channels were not marked");
        var preview = new MetadataUpdates { Candidate = SameVersionTestTarget("preview") };
        using var router = new ApplicationUpdateServiceFactory.StableEditionUpdates(new MetadataUpdates(), preview);
        ApplicationUpdateInfo? Offer() => router.CheckForUpdateAsync(Version.Parse(AppEdition.Version), AppEdition.SetupAssetName, CancellationToken.None).GetAwaiter().GetResult();
        Check(Offer() is null, "A fresh stable edition offered a preview");
        f.Vm.FollowedRing = "alpha";
        Check(dialogs.Confirmations == 1 && f.Vm.FollowedRing == "stable", "A declined warning changed the channel");
        dialogs.Result = true;
        f.Vm.FollowedRing = "candidate";
        Check(dialogs.Confirmations == 2 && f.Store.Load().ReleaseRing == "candidate", "The accepted channel was not saved");
        Check(Dots().SequenceEqual(["alpha"]), "The followed channel retained an update dot");
        Check(Offer() == preview.Candidate, "Candidate selection did not reach the preview source");
        f.Vm.FollowedRing = "alpha";
        Check(f.Store.Load().ReleaseRing == "alpha" && Offer() == preview.Candidate, "Alpha selection did not reach the preview source");
        f.Vm.FollowedRing = "stable";
        newer = false;
        RefreshIndicators();
        Check(Dots().Length == 0, "Withdrawn builds retained update dots");
        Check(Offer() is null && dialogs.Confirmations == 3 && f.Store.Load().ReleaseRing == "stable", "Returning to stable asked for confirmation");
    }

    private sealed class IndicatorFeed(Func<bool> newer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var ring = System.IO.Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            if (!newer() || ring is not ("candidate" or "alpha"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            var build = ring == "candidate" ? "1111111111" : "2222222222";
            var asset = ApplicationUpdateBootstrapper.UpdateAssetName;
            var manifest = new
            {
                schemaVersion = 1, application = "RandomAndEverywhereCompanion", channel = "test",
                version = "9.0.0", buildId = build, sourceCommit = build + new string('a', 30),
                releaseTag = "v9.0.0-test." + build, sequence = 42, publishedAtUtc = DateTimeOffset.UtcNow,
                notes = "Preview", assets = new[] { new { name = asset, path = $"test/builds/{build}/{asset}", size = 42, sha256 = new string('a', 64) } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(manifest))
            });
        }
    }

    private static void TestReleaseNotesRequireCurrentBuildIdentity()
    {
        var updates = new MetadataUpdates();
        using var f = new Fixture(applicationUpdates: updates);
        var current = Version.Parse(f.Vm.Version);
        updates.Published = new(current, "v" + current + "-test." + DifferentTestBuildId, "Another build's notes")
        {
            Channel = "test", BuildId = DifferentTestBuildId, Sequence = 41
        };
        CheckCompanionApplicationRelease(f.Vm);
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture);
            RefreshNotes(f.Vm);
            Check(f.Vm.UpdateRows[0].Notes == f.Vm.L["C.MissionUpdate.NoNotes"] && !f.Vm.UpdateRows[0].HasUpdate,
                "A different test build with the same numeric version supplied the installed build's notes");
        }

        updates.Published = new(current, "v" + current + "-test." + AppEdition.BuildId, "This exact build's notes")
        {
            Channel = "test", BuildId = AppEdition.BuildId, Sequence = 40
        };
        CheckCompanionApplicationRelease(f.Vm);
        // A source checkout without Git identity is intentionally not treated as a published test build.
        var expected = AppEdition.BuildId.Length == 10 ? updates.Published.Notes : f.Vm.L["C.MissionUpdate.NoNotes"];
        Check(f.Vm.UpdateRows[0].Notes == expected && !f.Vm.UpdateRows[0].HasUpdate && !f.Vm.UpdateAllCommand.CanExecute(null),
            "Exact-build notes were lost, an anonymous build acquired published notes, or notes enabled a reinstall");
        Check(updates.Downloads == 0, "A metadata check downloaded an application update");
    }

    private static void SameVersionTestUpdatePreservesMetadataAndConfirmation()
    {
        var target = SameVersionTestTarget("New test build only");
        var updates = new MetadataUpdates
        {
            Candidate = target,
            Published = new(target.Version, "unrelated-metadata", "Do not attribute this body to the target")
        };
        var dialogs = new RejectingDialogs();
        using var f = new Fixture(applicationUpdates: updates, dialogs: dialogs);
        CheckCompanionApplicationRelease(f.Vm);

        var metadata = f.Installer.LastApplicationReleaseNotes;
        Check(metadata is not null && metadata.Version == target.Version && metadata.TagName == target.TagName &&
            metadata.Notes == target.Notes && metadata.Channel == target.Channel && metadata.BuildId == target.BuildId &&
            metadata.ReleaseTag == target.ReleaseTag && metadata.Sequence == target.Sequence && metadata.DisplayVersion == target.DisplayVersion,
            "QueryApplicationUpdateAsync lost the returned test build's notes or release identity");
        var row = f.Vm.UpdateRows[0];
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture);
            RefreshNotes(f.Vm);
            Check(row.HasUpdate && row.Notes == target.Notes && row.Detail.Contains("v" + AppEdition.UiVersion, StringComparison.Ordinal) &&
                row.Detail.Contains("v" + target.DisplayVersion, StringComparison.Ordinal),
                "The update row hid the installed or offered identity when numeric versions are equal");
            Check(row.Detail.Contains(f.Vm.L[AppEdition.UpdateChannel == "test" ? "C.Upd.ChannelTest" : "C.Upd.ChannelStable"], StringComparison.Ordinal),
                "The application update row omitted its localized channel");
        }
        RunCommand(f.Vm.UpdateAllCommand);
        Check(dialogs.Confirmations == 1 && dialogs.Message.Contains(AppEdition.UiVersion, StringComparison.Ordinal) &&
            dialogs.Message.Contains(target.DisplayVersion, StringComparison.Ordinal),
            "Same-version test update confirmation omitted the installed or target build identity");
        Check(updates.Downloads == 0 && !f.Vm.IsBusy && row.HasUpdate,
            "Rejecting the test update confirmation downloaded a file or discarded the available update");
    }

    private sealed class UnavailableReleaseFeed : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
    }

    private static void ApplicationUpdateHttpFailureReachesRowAndDiagnostics()
    {
        using var stable = new GitHubReleaseUpdateService(new UnavailableReleaseFeed());
        using var test = new R2TestReleaseUpdateService("https://updates.example.invalid/", DifferentTestBuildId, new UnavailableReleaseFeed());
        foreach (var service in new IApplicationUpdateService[] { stable, test })
        {
            using var f = new Fixture(applicationUpdates: service);
            f.Localization.SetCulture("it-IT");
            try
            {
                AwaitWizardTask(f.Installer.QueryApplicationUpdateAsync(CancellationToken.None));
                throw new InvalidOperationException("An unavailable feed reported a successful check");
            }
            catch (InstallerException error)
            {
                Check(error.Code == "UPDATE-CHECK" && error.Message == f.Vm.L["Update.CheckFailed"] &&
                    error.InnerException is ApplicationUpdateException { Code: "UPDATE-CHECK" } cause &&
                    cause.Message.Contains("503", StringComparison.Ordinal),
                    "The localized check error lost its original HTTP failure");
            }

            CheckCompanionApplicationRelease(f.Vm);
            var row = f.Vm.UpdateRows[0];
            Check(row.State == f.Vm.L["C.Upd.StateOffline"] && !row.HasUpdate && !row.Selected &&
                f.Vm.UpdatesSummary == f.Vm.L["C.Upd.CheckFailed"], "A 503 did not reach the localized unavailable state");
            var log = SessionDiagnostics.Snapshot();
            var warning = log.LastIndexOf("[WARN] [UPDATE] check failed", StringComparison.Ordinal);
            Check(warning >= 0 && log[warning..].Contains("code=UPDATE-CHECK", StringComparison.Ordinal) &&
                log[warning..].Contains("ApplicationUpdateException", StringComparison.Ordinal) &&
                log[warning..].Contains("HTTP 503", StringComparison.Ordinal) &&
                log[warning..].Contains(service.GetType().Name, StringComparison.Ordinal),
                "The latest check warning lost the service exception, HTTP status or originating stack");
        }
    }

    private static void ApplicationUpdateFailuresStayExplicit()
    {
        var updates = new MetadataUpdates();
        using var f = new Fixture(applicationUpdates: updates);
        foreach (var (code, stateKey, noteKey, failed) in new[]
        {
            ("UPDATE-CONFIG", "C.Upd.StateUnconfigured", "Update.TestNotConfigured", true),
            ("UPDATE-TEST-BUILD-UNKNOWN", "C.Upd.StateBuildUnknown", "Update.TestBuildUnknown", true),
            ("UPDATE-TEST-NO-RELEASE", "C.Upd.StateNoRelease", "C.Upd.AppNoTestRelease", false),
            ("UPDATE-NO-RELEASE", "C.Upd.StateNoRelease", "C.Upd.AppNoPublicRelease", false)
        })
        {
            updates.Fail = false;
            updates.Candidate = SameVersionTestTarget("Previous successful check");
            CheckCompanionApplicationRelease(f.Vm);
            Check(f.Vm.UpdateRows[0].HasUpdate, "Error-state fixture did not start with a selected update");
            updates.Fail = true;
            updates.FailureCode = code;
            foreach (var culture in f.Localization.SupportedCultures)
            {
                f.Localization.SetCulture(culture);
                CheckCompanionApplicationRelease(f.Vm);
                var row = f.Vm.UpdateRows[0];
                Check(row.State == f.Vm.L[stateKey] && row.State != f.Vm.L["C.Upd.StateOk"] && row.Notes == f.Vm.L[noteKey],
                    code + " was presented as up to date or lost its localized explanation in " + culture);
                Check(!row.State.StartsWith('[') && !row.Notes.StartsWith('['),
                    code + " displayed an unresolved localization key in " + culture);
                Check(!row.HasUpdate && !row.Selected && !f.Vm.UpdateAllCommand.CanExecute(null) && f.Installer.LastApplicationReleaseNotes is null,
                    code + " retained a previous update or release notes");
                if (failed)
                    Check(f.Vm.UpdatesSummary == f.Vm.L["C.Upd.CheckFailed"] && f.Vm.UpdatesSummary != f.Vm.L["C.Upd.Current"] &&
                        f.Vm.UpdateAllLabel != f.Vm.L["C.Upd.UpToDate"],
                        code + " was hidden behind an up-to-date summary");
            }
        }
        updates.Fail = false;
        updates.Candidate = SameVersionTestTarget("Recovered check");
        CheckCompanionApplicationRelease(f.Vm);
        Check(f.Vm.UpdateRows[0].HasUpdate && f.Vm.UpdateRows[0].State == f.Vm.L["C.Upd.StateNew"] &&
            f.Vm.UpdateRows[0].Notes == updates.Candidate.Notes && updates.Downloads == 0,
            "A successful recheck retained the earlier configuration/build error or triggered a download");
    }

    private static void ApplicationUpdateFactoryDoesNotFallBackBetweenChannels()
    {
        Check(Environment.GetEnvironmentVariable("RE_NO_NETWORK") == "1", "Update routing regression must run without real network access");
        foreach (var (channel, source) in new (string Channel, string? Source)[]
        {
            ("test", null), ("test", string.Empty), ("unsupported", "https://updates.example.invalid/")
        })
        {
            var service = ApplicationUpdateServiceFactory.Create(channel, source, "0123456789");
            try
            {
                try
                {
                    service.CheckForUpdateAsync(new Version(1, 2, 64), AppEdition.SetupAssetName, CancellationToken.None).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Unconfigured update channel reported a successful check");
                }
                catch (ApplicationUpdateException error)
                {
                    Check(error.Code == "UPDATE-CONFIG", "Unconfigured channel attempted another feed or network access: " + error.Code);
                }
                Check(service is not IApplicationReleaseNotesSource notes || notes.LastReleaseNotes is null,
                    "Unconfigured update source retained release notes");
            }
            finally { (service as IDisposable)?.Dispose(); }
        }

        var stable = ApplicationUpdateServiceFactory.Create("stable", "not a valid test source", "0123456789");
        var test = ApplicationUpdateServiceFactory.Create("test", "https://updates.example.invalid/", "0123456789");
        try
        {
            Check(stable is ApplicationUpdateServiceFactory.StableEditionUpdates && test is R2TestReleaseUpdateService,
                "An explicit update channel selected the other channel's service");
        }
        finally
        {
            (stable as IDisposable)?.Dispose();
            (test as IDisposable)?.Dispose();
        }
    }
}
