using System.IO;
using System.IO.Compression;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.App.ViewModels;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Services;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Core.Wizard;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void CommandErrorsAreRecoverable()
    {
        using var fixture = new Fixture(savedCommunity: true);
        var dialogs = new CommandAuditDialogs();
        using var installer = new MainWindowViewModel(fixture.Localization, new WizardState(),
            new WindowsFolderPickerService(), dialogs, fixture.Engine, new CommandAuditUpdates(), ownsEngine: false);
        // Existing Community inspection also yields the UI now; keep dispatching.
        AwaitWizardTask(installer.PrepareCompanionWorkflowAsync(fixture.WorkFolder, SimulatorType.Msfs2024,
            InstallerMode.FullInstallation));
        var archivePath = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "pack vehicles fr.zip");
        WriteCommandAuditArchive(archivePath);
        Check(installer.AcceptZipDrop([archivePath]), "The temporary archive was not accepted");
        // The scan runs on the files page: required packages are still missing, so Next asks (the dialog answers no) and stays.
        RunCommand(installer.ScanAgainCommand);
        Check(installer.CurrentStep == WizardStep.ZipFolder && installer.CanMoveNext,
            "The valid archive did not stay on the files page after the scan");
        Check(installer.Packages.Any(package => package.Result.CanInstall),
            "The initial scan did not recognize the fixture package");
        Check(installer.CommunityPackages.Any(package => package.HasZip),
            "The files page did not mark the package whose archive is present");

        File.Delete(archivePath);
        RunCommand(installer.ScanAgainCommand);
        Check(Unhandled.Count == 0, "Missing archive escaped to the dispatcher: " +
            string.Join(Environment.NewLine, Unhandled));
        var expectedMessage = fixture.Localization.GetText("Error.ZipFileMissing");
        Check(dialogs.Errors.Count == 1 && dialogs.Errors[0].Contains(expectedMessage, StringComparison.Ordinal),
            "Missing archive did not produce the localized operational error");
        Check(installer.StatusMessage.Contains("ZIP-001", StringComparison.Ordinal) &&
            installer.StatusMessage.Contains(expectedMessage, StringComparison.Ordinal),
            "The review page did not retain the recoverable error");
        Check(installer.CurrentStep == WizardStep.ZipFolder && !installer.IsBusy &&
            !installer.CanStartInstallation,
            "Failed re-scan left stale downstream navigation or an installation plan enabled");
        Check(installer.ZipArchives.Count == 1 && installer.ZipArchives[0].FullPath == archivePath &&
            installer.ScanAgainCommand.CanExecute(null),
            "Recoverable failure discarded the input or disabled retry");

        WriteCommandAuditArchive(archivePath);
        RunCommand(installer.ScanAgainCommand);
        Check(dialogs.Errors.Count == 1 && Unhandled.Count == 0,
            "Successful retry added another error");
        Check(installer.CanMoveNext && !installer.IsBusy &&
            installer.Packages.Any(package => package.Result.CanInstall),
            "Restoring the source did not restore a valid package review");
        Check(installer.StatusMessage == fixture.Localization.GetText("Status.PackageScanComplete"),
            "Successful retry retained the missing-source error");
    }

    private static void PackageListOrderIsRequiredFirstInstalledLast()
    {
        var both = new HashSet<SimulatorType> { SimulatorType.Msfs2024 };
        PackageStatusViewModel Row(string id, bool required, PackageState state, string zip = "") =>
            new(new PackageScanResult(new PackageDefinition(id, id, required, 1, ".*", both, "https://example.test", "A", "1.5"), state, null, [], null), "s", "r", string.Empty, zip, "or above");
        var rows = new[]
        {
            Row("installed", true, PackageState.Installed), Row("optionalZip", false, PackageState.OptionalMissing, "a.zip"), Row("requiredZip", true, PackageState.RequiredMissing, "b.zip"),
            Row("optional", false, PackageState.OptionalMissing), Row("required", true, PackageState.RequiredMissing)
        };
        var order = string.Join(",", rows.OrderBy(row => row.SortRank).Select(row => row.Name));
        Check(order == "required,requiredZip,optional,optionalZip,installed", "Unexpected package order: " + order);
        var pending = string.Join(",", rows.Where(row => !row.IsInPlace).OrderBy(row => row.SortRank).Select(row => row.Name));
        Check(rows[0].IsInPlace && pending == "required,requiredZip,optional,optionalZip", "Only the installed addon counts as in place; the list hides it by default: " + pending);
        Check(rows[2].HasZip && rows[0].MinimumVersionText.Length == 0 && rows[4].MinimumVersionText == " · v1.5 (or above)", "Version text or archive flag wrong");
    }

    private static void WriteCommandAuditArchive(string path)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in new[] { "manifest.json", "layout.json" })
        {
            using var writer = new StreamWriter(archive.CreateEntry("br-mission-dynamicobjectsample/" + file).Open());
            writer.Write("{}");
        }
        // Original FR inventory content witness; the filename alone must not authorize a package.
        using var content = new StreamWriter(archive.CreateEntry(
            "br-mission-dynamicobjectsample/SimObjects/Airplanes/hpg-fr-assistance-rte-off/ai.cfg").Open());
        content.Write("fixture payload");
    }

    private sealed class CommandAuditDialogs : IUserDialogService
    {
        public List<string> Errors { get; } = [];
        public bool Confirm(string title, string message) => false;
        public void ShowError(string title, string message) => Errors.Add(message);
        public void ShowInformation(string title, string message) =>
            throw new InvalidOperationException("Unexpected informational dialog: " + message);
    }

    private sealed class CommandAuditUpdates : IApplicationUpdateService
    {
        public Task<ApplicationUpdateInfo?> CheckForUpdateAsync(Version version, string asset, CancellationToken token) =>
            throw new InvalidOperationException("The command audit must not check for application updates.");
        public Task<string> DownloadAsync(ApplicationUpdateInfo update, string destination,
            IProgress<ApplicationUpdateProgress>? progress, CancellationToken token) =>
            throw new InvalidOperationException("The command audit must not download application updates.");
    }
}
