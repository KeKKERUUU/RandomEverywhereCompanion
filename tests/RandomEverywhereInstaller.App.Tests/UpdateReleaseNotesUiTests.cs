using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void UpdateField(CompanionViewModel vm, string name, object? value) =>
        typeof(CompanionViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
    private static void RefreshNotes(CompanionViewModel vm) =>
        typeof(CompanionViewModel).GetMethod("RefreshUpdateRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null);
    private static ApplicationUpdateInfo AppTarget(string notes, int build = 3) => new(new Version(9, 7, build), "v9.7." + build,
        "RandomAndEverywhereCompanion.exe", new Uri("https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/v9.7." + build + "/RandomAndEverywhereCompanion.exe"), 42, new string('A', 64)) { Notes = notes };
    private static MissionUpdateInfo MissionTarget(string notes, string build = "169.99") => new(new("0.997", build, null), "v0.997-" + build, notes,
        new Uri("https://github.com/davierosoft/HEMS-random-everywhere-mission/releases/download/v0.997-" + build + "/everywhere_all.json"), 4096, null, "fixture");
    private static void PopulateReleaseNotes(Fixture f)
    {
        UpdateField(f.Vm, "_appUpdate", AppTarget("App 9.7.3\n<b>still plain text</b>"));
        UpdateField(f.Vm, "_appChecked", true);
        UpdateField(f.Vm, "_publishedMission", MissionTarget("Mission 169.99\nOnly this mission"));
        UpdateField(f.Vm, "_installedMissionRevision", new AndrewUpdateVersion("0.997", "169.45", null));
        UpdateField(f.Vm, "_missionPrimaryInstalled", true);
        UpdateField(f.Vm, "_missionCheckCommunity", f.Vm.CommunityPath);
        var pack = f.Vm.PackUpdates[0];
        pack.Info = new PackUpdateInfo("EN", 30, 30, "voicepack-EN", "Pack EN30 only", "fixture", [], "fixture");
        pack.Published = 30;
        RefreshNotes(f.Vm);
    }

    /// <summary>The notes sit beside the name of a row in whichever tab shows it: open that tab, press the button and hand back the popup text.</summary>
    private static (System.Windows.Controls.Primitives.ToggleButton Toggle, System.Windows.Controls.FlowDocumentScrollViewer Text) NotesControls(FrameworkElement view, UpdateItemRow row)
    {
        var tabs = VisualDescendants(view).OfType<TabControl>().First(item => item.Items.Count == 4);
        for (var index = 0; index < tabs.Items.Count; index++)
        {
            tabs.SelectedIndex = index; view.UpdateLayout(); Pump();
            var toggle = VisualDescendants(view).OfType<System.Windows.Controls.Primitives.ToggleButton>().FirstOrDefault(item => item.Name == "NotesToggle" && ReferenceEquals(item.DataContext, row));
            if (toggle is null) continue;
            toggle.IsChecked = true; view.UpdateLayout(); Pump();
            var popup = VisualDescendants(view).OfType<System.Windows.Controls.Primitives.Popup>().First(item => ReferenceEquals(item.DataContext, row));
            return (toggle, (System.Windows.Controls.FlowDocumentScrollViewer)((Border)popup.Child).Child);
        }
        throw new InvalidOperationException("No tab shows the notes of " + row.Title);
    }

    private static void UnifiedReleaseNotesAreSelectable()
    {
        using var f = new Fixture(savedCommunity: true); PopulateReleaseNotes(f);
        var view = f.Options(); view.SelectPage("MissionUpdate");
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture);
            RenderShell(view, new Size(1100, 650));
            for (var index = 0; index < 3; index++)
            {
                var row = f.Vm.UpdateRows[index];
                var (toggle, text) = NotesControls(view, row);
                Check(row.HasNotes && toggle.Visibility == Visibility.Visible && toggle.Content as string == f.Vm.L["C.MissionUpdate.Notes"], "Notes control is absent/unlocalized for " + row.Title);
                Check(BindingOperations.GetBinding(text, System.Windows.Controls.FlowDocumentScrollViewer.DocumentProperty)?.Mode == BindingMode.OneWay,
                    "Release notes are not the common read-only formatted control");
                Check(text.IsSelectionEnabled && new System.Windows.Documents.TextRange(text.Document.ContentStart, text.Document.ContentEnd).Text.Trim().ReplaceLineEndings("\n") == row.Notes, "Release notes cannot be selected for copying");
                Check(text.MaxHeight <= 260 && double.IsFinite(text.Width), "Notes lost their bounded viewport");
                toggle.IsChecked = false;
            }
        }
        Check(f.Vm.UpdateRows[0].Detail.Contains("9.7.3", StringComparison.Ordinal) && f.Vm.UpdateRows[0].Notes.StartsWith("App 9.7.3", StringComparison.Ordinal), "App notes use another target");
        Check(f.Vm.UpdateRows[1].Detail.Contains("169.99", StringComparison.Ordinal) && f.Vm.UpdateRows[1].Notes.StartsWith("Mission 169.99", StringComparison.Ordinal), "Mission notes use another target");
        Check(f.Vm.UpdateRows[2].Notes == "Pack EN30 only", "App/mission notes replaced the pack body");
    }

    private static void UnifiedReleaseNotesFollowTheirTarget()
    {
        using var f = new Fixture(savedCommunity: true); PopulateReleaseNotes(f);
        UpdateField(f.Vm, "_appUpdate", AppTarget("New app 9.7.4", 4));
        UpdateField(f.Vm, "_publishedMission", MissionTarget("New mission 169.100", "169.100")); RefreshNotes(f.Vm);
        Check(f.Vm.UpdateRows[0].Notes == "New app 9.7.4" && f.Vm.UpdateRows[1].Notes == "New mission 169.100", "Recheck retained earlier release notes");
        UpdateField(f.Vm, "_appUpdate", AppTarget(" \r\n "));
        UpdateField(f.Vm, "_publishedMission", MissionTarget("\t \n"));
        foreach (var culture in f.Localization.SupportedCultures)
        {
            f.Localization.SetCulture(culture); RefreshNotes(f.Vm);
            Check(f.Vm.UpdateRows.Take(2).All(row => row.HasNotes && row.Notes == f.Vm.L["C.MissionUpdate.NoNotes"]), "Empty target body has no localized fallback");
        }
        PopulateReleaseNotes(f); UpdateField(f.Vm, "_appUpdate", null); UpdateField(f.Vm, "_appCheckFailed", true); RefreshNotes(f.Vm);
        Check(f.Vm.UpdateRows[0].Notes == f.Vm.L["C.MissionUpdate.NoNotes"], "Failed app check retained stale notes");
        UpdateField(f.Vm, "_installedMissionRevision", new AndrewUpdateVersion("0.997", "170.1", null)); RefreshNotes(f.Vm);
        Check(f.Vm.UpdateRows[1].Notes == f.Vm.L["C.MissionUpdate.NoNotes"], "Older published mission is mislabeled as the installed revision");
        PopulateReleaseNotes(f);
        var other = Path.Combine(Path.GetDirectoryName(f.WorkFolder)!, "other-community"); Directory.CreateDirectory(other);
        typeof(CompanionViewModel).GetMethod("SetCommunity", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, [other, SimulatorType.Msfs2024]);
        Check(f.Vm.UpdateRows[1].Notes == f.Vm.L["C.MissionUpdate.NoNotes"] && f.Vm.MissionUpdateNotes == f.Vm.L["C.MissionUpdate.NoNotes"], "Community change retained another mission's notes");
    }

    private static void ReleaseNotesLanguages()
    {
        const string source = "# Release 9.7.3\nShared notice\n## English\nEnglish fix\n```text\n## Italiano\nLiteral code, not a translation\n```\n### Details\nEnglish detail\n## Italiano\nCorrezione italiana\n## Safety\nShared safety notice";
        var italian = ReleaseNotesText.Select(source, "it-IT");
        Check(italian.Contains("Correzione italiana", StringComparison.Ordinal) && !italian.Contains("English fix", StringComparison.Ordinal) && italian.Contains("Shared notice", StringComparison.Ordinal) && italian.Contains("Shared safety notice", StringComparison.Ordinal), "Translation selection lost common notices or selected the wrong section");
        var english = ReleaseNotesText.Select(source, "en-US");
        Check(english.Contains("English fix", StringComparison.Ordinal) && english.Contains("Literal code", StringComparison.Ordinal) && !english.Contains("Correzione italiana", StringComparison.Ordinal), "Code fences became language boundaries");
        Check(ReleaseNotesText.Select(source, "fr-FR") == english, "Unavailable translation did not fall back to published English");
        foreach (var (heading, culture) in new[] { ("English", "en-US"), ("Italiano", "it-IT"), ("Deutsch", "de-DE"), ("Français", "fr-FR"), ("Español", "es-ES") })
            Check(ReleaseNotesText.Select("## " + heading + "\nChosen\n## zz-ZZ\nShared footer", culture).Contains("Chosen", StringComparison.Ordinal), "Supported locale heading was rejected: " + culture);
        const string plain = "Plain original\r\n<do not execute>";
        Check(ReleaseNotesText.Select(plain, "it-IT") == plain && ReleaseNotesText.Select(null, "it-IT") == string.Empty, "Unmarked original was changed or null became an empty control");
        const string ambiguous = "## English\nParent\n### Italiano\nNested\n";
        Check(ReleaseNotesText.Select(ambiguous, "it-IT") == ambiguous, "Ambiguous nested languages hid source content");
        Check(ReleaseNotesText.Select("## Italiano\n \n## English\nEnglish fallback", "it-IT").Contains("English fallback", StringComparison.Ordinal), "Empty localized section hid available English notes");
        var repeated = string.Join('\n', Enumerable.Range(0, 2000).Select(index => "## English\nEnglish part " + index + "\n## Italiano\nParte italiana " + index));
        var repeatedItalian = ReleaseNotesText.Select(repeated, "it-IT");
        Check(repeatedItalian.Contains("Parte italiana 0\n", StringComparison.Ordinal) && repeatedItalian.Contains("Parte italiana 1999", StringComparison.Ordinal) && !repeatedItalian.Contains("English part", StringComparison.Ordinal), "Repeated language sections were truncated or mixed");
        using var f = new Fixture(savedCommunity: true); PopulateReleaseNotes(f);
        UpdateField(f.Vm, "_appUpdate", AppTarget(source)); UpdateField(f.Vm, "_publishedMission", MissionTarget(source));
        f.Localization.SetCulture("it-IT"); RefreshNotes(f.Vm);
        Check(f.Vm.UpdateRows[0].Notes == italian && f.Vm.UpdateRows[1].Notes == italian && f.Vm.MissionUpdateNotes == italian, "Published language selection did not reach both rows and mission detail");
        f.Localization.SetCulture("de-DE"); Check(f.Vm.UpdateRows[0].Notes == english && f.Vm.UpdateRows[1].Notes == english, "Changing UI language retained the previous note translation");
    }

    private sealed class MetadataUpdates : IApplicationUpdateService, IApplicationReleaseNotesSource
    {
        public ApplicationReleaseNotes? Published { get; set; }
        public ApplicationReleaseNotes? LastReleaseNotes { get; private set; }
        public ApplicationUpdateInfo? Candidate { get; set; }
        public bool Fail { get; set; }
        public string FailureCode { get; set; } = "UPDATE-CHECK";
        public int Downloads { get; private set; }
        public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version current, string asset, CancellationToken token)
        {
            LastReleaseNotes = null;
            if (Fail) throw new ApplicationUpdateException(FailureCode, "fixture metadata failure");
            LastReleaseNotes = Published;
            if (Candidate is not null) return Task.FromResult<ApplicationUpdateInfo?>(Candidate);
            return Task.FromResult(Published is { } release && release.Version > current
                ? new ApplicationUpdateInfo(release.Version, release.TagName, asset, new Uri("https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/" + release.TagName + "/" + asset), 42, new string('A', 64))
                {
                    Notes = release.Notes, Channel = release.Channel, BuildId = release.BuildId,
                    ReleaseTag = release.ReleaseTag, Sequence = release.Sequence
                }
                : null);
        }
        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destination, IProgress<ApplicationUpdateProgress>? progress, CancellationToken token)
        {
            Downloads++;
            throw new InvalidOperationException("Reading notes must not download an update");
        }
    }

    private static void CurrentReleaseNotesDoNotOfferReinstall()
    {
        var updates = new MetadataUpdates(); using var f = new Fixture(applicationUpdates: updates);
        void CheckRelease() => AwaitWizardTask((Task)typeof(CompanionViewModel).GetMethod("CheckApplicationReleaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Vm, null)!);
        var current = Version.Parse(f.Vm.Version);
        updates.Published = new(current, "v" + current, "Notes of the already installed version"); CheckRelease();
        Check(f.Vm.UpdateRows[0].Notes == updates.Published.Notes && !f.Vm.UpdateRows[0].HasUpdate && !f.Vm.UpdateAllCommand.CanExecute(null), "Current notes require or enable a reinstall");
        updates.Published = new(new Version(0, 0, 0), "v0.0.0", "Old release notes");
        Check(updates.Published.Version < current, "Older-release fixture is not older than the entry assembly"); CheckRelease();
        Check(f.Vm.UpdateRows[0].Notes == f.Vm.L["C.MissionUpdate.NoNotes"] && !f.Vm.UpdateRows[0].HasUpdate, "An older release's body was attributed to the installed version");
        updates.Published = new(new Version(9, 7, 4), "v9.7.4", "Newer release notes"); CheckRelease();
        Check(f.Vm.UpdateRows[0].Notes == updates.Published.Notes && f.Vm.UpdateRows[0].HasUpdate, "Newer target notes did not follow the update");
        updates.Fail = true; CheckRelease();
        Check(f.Vm.UpdateRows[0].Notes == f.Vm.L["C.MissionUpdate.NoNotes"] && !f.Vm.UpdateRows[0].HasUpdate && f.Installer.LastApplicationReleaseNotes is null, "Failed recheck reused stale checked metadata");
    }
}
