using System.Xml.Linq;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    // Reported 2026-11-10 (kingle, "EXE.xml has an unexpected root"): launch lists written by other tools differ in letter case or leave the type out.
    private static void AutostartAcceptsLaunchListVariants()
    {
        foreach (var variant in new[]
        {
            "<SimBase.Document version=\"1,0\"><Disabled>False</Disabled></SimBase.Document>",
            "<SimBase.Document Type=\"launch\" version=\"1,0\"><Disabled>False</Disabled></SimBase.Document>",
            "<simbase.document type=\"Launch\"><Disabled>False</Disabled></simbase.document>",
            "<SimBase.Document Type=\"SimConnect\" version=\"1,0\"><Descr>SimConnect</Descr><Filename>SimConnect.xml</Filename><Disabled>False</Disabled></SimBase.Document>",
            "<SimBase.Document Type=\" Launch \"><Disabled>False</Disabled></SimBase.Document>"
        })
        {
            var root = CreateTemporaryDirectory();
            try
            {
                File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
                var exe = Path.Combine(root, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "not executed");
                var target = new SimulatorStartupTarget("Fixture", root);
                File.WriteAllText(target.FilePath, "<?xml version=\"1.0\"?>" + variant);
                True(SimulatorAutostartService.SetEnabled(target, exe, true) is not null, "The launch list was not accepted: " + variant);
                True(SimulatorAutostartService.IsEnabled(target), "Autostart did not enable: " + variant);
            }
            finally { Directory.Delete(root, true); }
        }
        // Another document is still left alone, and the message says what the root was.
        var other = CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(other, "UserCfg.opt"), "fixture");
            var exe = Path.Combine(other, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "not executed");
            var target = new SimulatorStartupTarget("Fixture", other);
            const string foreign = "<?xml version=\"1.0\"?><Settings Type=\"Launch\"><Disabled>False</Disabled></Settings>";
            File.WriteAllText(target.FilePath, foreign);
            InvalidDataException? error = null;
            try { SimulatorAutostartService.SetEnabled(target, exe, true); } catch (InvalidDataException caught) { error = caught; }
            True(error is not null, "A foreign root was accepted");
            True(error!.Message.Contains("Settings", StringComparison.Ordinal) && error.Message.Contains("not changed", StringComparison.Ordinal), "The message names the root: " + error.Message);
            Equal(foreign, File.ReadAllText(target.FilePath));
        }
        finally { Directory.Delete(other, true); }
    }

    private static void AutostartRoundtrip()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
            var exe = Path.Combine(root, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "not executed");
            var target = new SimulatorStartupTarget("Fixture", root);
            False(SimulatorAutostartService.IsEnabled(target), "Autostart must default to disabled");
            False(File.Exists(target.FilePath), "Reading status created EXE.xml");
            const string original = "<?xml version=\"1.0\"?><SimBase.Document Type=\"Launch\" version=\"1,0\"><!--keep--><Disabled>False</Disabled><Launch.Addon><Name>Other add-on</Name><Path>D:\\Another app.exe</Path><CommandLine>--custom</CommandLine></Launch.Addon></SimBase.Document>";
            File.WriteAllText(target.FilePath, original);
            var other = XDocument.Parse(original).Root!.Element("Launch.Addon")!;
            var backup = SimulatorAutostartService.SetEnabled(target, exe, true);
            Equal(original, File.ReadAllText(backup!));
            True(SimulatorAutostartService.IsEnabled(target), "Autostart did not enable");
            var document = XDocument.Load(target.FilePath);
            True(XNode.DeepEquals(other, document.Root!.Elements("Launch.Addon").First()), "Another add-on was changed");
            Equal(2, document.Root.Elements("Launch.Addon").Count());
            Equal("--from-msfs", document.Root.Elements("Launch.Addon").Last().Element("CommandLine")!.Value);
            var enabled = File.ReadAllText(target.FilePath);
            True(SimulatorAutostartService.SetEnabled(target, exe, true) is null, "Repeated enable should be idempotent");
            Equal(enabled, File.ReadAllText(target.FilePath));
            var disabledBackup = SimulatorAutostartService.SetEnabled(target, exe, false);
            Equal(enabled, File.ReadAllText(disabledBackup!));
            False(SimulatorAutostartService.IsEnabled(target), "Autostart did not disable");
            document = XDocument.Load(target.FilePath);
            Equal(1, document.Root!.Elements("Launch.Addon").Count());
            True(XNode.DeepEquals(other, document.Root.Element("Launch.Addon")), "Disabling changed another add-on");
            True(document.Root.Nodes().OfType<XComment>().Any(), "Comment lost");
            Equal("not executed", File.ReadAllText(exe));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void AutostartEditsEncryptedExeXml()
    {
        if (OperatingSystem.IsWindows()) EncryptedExeXmlScenario();
        else throw new TestRun.UnavailableException("Requires Windows EFS.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EncryptedExeXmlScenario()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
            var exe = Path.Combine(root, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "not executed");
            var target = new SimulatorStartupTarget("Fixture", root);
            const string original = "<?xml version=\"1.0\"?><SimBase.Document Type=\"Launch\" version=\"1,0\"><Launch.Addon><Name>Other add-on</Name><Path>D:\\Another app.exe</Path></Launch.Addon></SimBase.Document>";
            File.WriteAllText(target.FilePath, original);
            try { File.Encrypt(target.FilePath); }
            catch (Exception error) when (error is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            { throw new TestRun.UnavailableException("EFS is unavailable on this test volume: " + error.GetType().Name); }
            True(File.GetAttributes(target.FilePath).HasFlag(FileAttributes.Encrypted), "Fixture is not encrypted");
            var backup = SimulatorAutostartService.SetEnabled(target, exe, true);
            Equal(original, File.ReadAllText(backup!));
            True(SimulatorAutostartService.IsEnabled(target), "Encrypted EXE.xml was not edited");
            SimulatorAutostartService.SetEnabled(target, exe, false);
            False(SimulatorAutostartService.IsEnabled(target), "Encrypted EXE.xml was not restored");
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Issue 82 audit: a duplicate or old entry of the companion in EXE.xml is repaired into one, other add-ons untouched.</summary>
    private static void AutostartRepairsDuplicateAndOldEntries()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
            var exe = Path.Combine(root, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "fixture");
            var target = new SimulatorStartupTarget("Fixture", root);
            const string ours = "<Launch.Addon><Name>Random &amp; Everywhere Companion</Name><Disabled>False</Disabled><Path>C:\\old.exe</Path><CommandLine>{0}</CommandLine></Launch.Addon>";
            const string other = "<Launch.Addon><Name>Other add-on</Name><Path>D:\\Another app.exe</Path></Launch.Addon>";
            File.WriteAllText(target.FilePath, "<SimBase.Document Type=\"Launch\" version=\"1,0\">" + other + ours.Replace("{0}", "") + ours.Replace("{0}", "--from-msfs") + "</SimBase.Document>");
            False(SimulatorAutostartService.IsEnabled(target) && false, "fixture");
            True(SimulatorAutostartService.SetEnabled(target, exe, true) is not null, "The duplicate entries were not repaired");
            var document = XDocument.Load(target.FilePath);
            Equal(2, document.Root!.Elements("Launch.Addon").Count());
            Equal(1, document.Root.Elements("Launch.Addon").Count(e => e.Element("Name")!.Value == "Random & Everywhere Companion"));
            Equal(1, document.Root.Elements("Launch.Addon").Count(e => e.Element("Name")!.Value == "Other add-on"));
            True(SimulatorAutostartService.IsEnabled(target), "The repaired entry is not enabled");
            // Turning it off removes every entry of ours and nothing else.
            File.WriteAllText(target.FilePath, "<SimBase.Document Type=\"Launch\" version=\"1,0\">" + other + ours.Replace("{0}", "") + ours.Replace("{0}", "--from-msfs") + "</SimBase.Document>");
            SimulatorAutostartService.SetEnabled(target, exe, false);
            Equal(1, XDocument.Load(target.FilePath).Root!.Elements("Launch.Addon").Count());
        }
        finally { Directory.Delete(root, true); }
    }

    private static void AutostartRejectsDamagedAndLinkedFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "UserCfg.opt"), "fixture");
            var target = new SimulatorStartupTarget("Fixture", root);
            var exe = Path.Combine(root, "RandomAndEverywhereCompanion.exe"); File.WriteAllText(exe, "fixture");
            foreach (var bad in new[]
            {
                "<broken",
                "<!DOCTYPE doc [<!ENTITY leak SYSTEM 'file:///C:/Windows/win.ini'>]><SimBase.Document Type='Launch'>&leak;</SimBase.Document>",
                "<WrongRoot/>",
                "<SimBase.Document Type='Launch'><Disabled>True</Disabled></SimBase.Document>",
                "<SimBase.Document Type='Launch'><Launch.Addon><Name>Random &amp; Everywhere Companion</Name><CommandLine>someone-else</CommandLine></Launch.Addon></SimBase.Document>"
            })
            {
                File.WriteAllText(target.FilePath, bad);
                var rejected = false;
                try { SimulatorAutostartService.SetEnabled(target, exe, true); }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Xml.XmlException) { rejected = true; }
                True(rejected, "Unsafe XML accepted");
                Equal(bad, File.ReadAllText(target.FilePath));
            }
            var actual = Directory.CreateDirectory(Path.Combine(root, "actual")).FullName;
            File.WriteAllText(Path.Combine(actual, "UserCfg.opt"), "fixture");
            var link = Path.Combine(root, "linked-profile");
            CreateTestJunction(link, actual);
            try
            {
                var resolved = SimulatorAutostartService.ResolveProfile("Store profile", link);
                Equal(actual, resolved.Folder);
                Equal("Store profile", resolved.ToString());
                False(SimulatorAutostartService.IsEnabled(resolved), "Resolving a profile enabled autostart");
                RejectWorld(() => SimulatorAutostartService.SetEnabled(new("Linked", link), exe, true));
            }
            finally { Directory.Delete(link); }
            False(File.Exists(Path.Combine(actual, "exe.xml")), "Linked profile was written");
        }
        finally { Directory.Delete(root, true); }
    }
}
