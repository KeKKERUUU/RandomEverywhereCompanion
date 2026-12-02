using System.Text;
using System.Xml;
using System.Xml.Linq;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Storage;

namespace RandomEverywhereInstaller.Infrastructure.Companion;

public sealed record SimulatorStartupTarget(string Name, string Folder)
{
    public string FilePath => Path.Combine(Folder, "exe.xml");
    public override string ToString() => Name;
}

/// <summary>Edits only the companion's opt-in EXE.xml entry, retaining other add-ons and backups.</summary>
public static class SimulatorAutostartService
{
    private const string EntryName = "Random & Everywhere Companion";
    public const string LaunchArgument = "--from-msfs";

    public static IReadOnlyList<SimulatorStartupTarget> Discover(SimulatorType simulator)
    {
        var is2024 = simulator == SimulatorType.Msfs2024;
        var label = is2024 ? "MSFS 2024" : "MSFS 2020";
        var targets = new[]
        {
            new SimulatorStartupTarget(label + " — Steam", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                is2024 ? "Microsoft Flight Simulator 2024" : "Microsoft Flight Simulator")),
            new SimulatorStartupTarget(label + " — Microsoft Store", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages", is2024 ? "Microsoft.Limitless_8wekyb3d8bbwe" : "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalCache"))
        };
        var found = new List<SimulatorStartupTarget>();
        foreach (var target in targets.Where(t => File.Exists(Path.Combine(t.Folder, "UserCfg.opt"))))
        {
            try { found.Add(ResolveProfile(target.Name, target.Folder)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { /* Manual selection remains available for inaccessible profiles. */ }
        }
        return found.DistinctBy(t => t.Folder, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Resolve Windows Store directory redirects once, before confirmation. Subsequent
    // XML reads/writes still reject new links and never follow a swapped target.
    public static SimulatorStartupTarget ResolveProfile(string name, string folder)
    {
        var physical = Path.GetFullPath(folder);
        for (var hops = 0; hops < 16; hops++)
        {
            var link = CompanionStoragePaths.FindLink(physical);
            if (link is null)
            {
                if (!File.Exists(Path.Combine(physical, "UserCfg.opt"))) throw new IOException("Select the profile containing UserCfg.opt.");
                foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
                    if (CompanionStoragePaths.IsWithin(physical, Environment.GetFolderPath(special))) throw new IOException("The profile resolves into a protected system folder.");
                return new SimulatorStartupTarget(name, physical);
            }
            var target = new DirectoryInfo(link).ResolveLinkTarget(true) ?? throw new IOException("Cannot resolve simulator profile redirect.");
            physical = Path.GetFullPath(Path.Combine(target.FullName, Path.GetRelativePath(link, physical)));
        }
        throw new IOException("Simulator profile has too many redirects.");
    }

    /// <summary>
    /// The root of the simulator's launch list: SimBase.Document of type Launch. Files written by other tools differ in letter case, leave the type out or
    /// carry "SimConnect" (the earlier HPG Mission Companion wrote its Launch.Addon entry into a SimConnect-typed EXE.xml and the simulator starts it): the
    /// simulator reads them all, so those are accepted and the type is left as it is. Any other root still stops the change and is named in the message.
    /// </summary>
    internal static bool IsLaunchRoot(XElement? root) =>
        root is not null && root.Name.LocalName.Equals("SimBase.Document", StringComparison.OrdinalIgnoreCase) &&
        root.Name.NamespaceName.Length == 0 &&
        (root.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName.Equals("Type", StringComparison.OrdinalIgnoreCase))?.Value.Trim() is not { } type
            || type.Length == 0 || type.Equals("Launch", StringComparison.OrdinalIgnoreCase) || type.Equals("SimConnect", StringComparison.OrdinalIgnoreCase));

    private static XDocument Load(SimulatorStartupTarget target, out byte[]? original)
    {
        CompanionStoragePaths.RejectLinks(target.Folder);
        CompanionStoragePaths.RejectLinks(Path.Combine(target.Folder, "UserCfg.opt"));
        CompanionStoragePaths.RejectLinks(target.FilePath);
        if (!File.Exists(Path.Combine(target.Folder, "UserCfg.opt")))
            throw new IOException("The selected simulator profile has no UserCfg.opt. Start MSFS once, then refresh Settings.");
        if (File.Exists(target.FilePath) && new FileInfo(target.FilePath).Length > 4 * 1024 * 1024)
            throw new IOException("EXE.xml exceeds the supported size.");
        original = File.Exists(target.FilePath) ? File.ReadAllBytes(target.FilePath) : null;
        if (original is null)
            return new XDocument(new XDeclaration("1.0", "utf-8", null),
                new XElement("SimBase.Document", new XAttribute("Type", "Launch"), new XAttribute("version", "1,0"),
                    new XElement("Descr", "Launch"), new XElement("Filename", "exe.xml"),
                    new XElement("Disabled", "False"), new XElement("Launch.ManualLoad", "False")));
        using var content = new MemoryStream(original);
        using var reader = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (!IsLaunchRoot(document.Root))
            throw new InvalidDataException("EXE.xml has an unexpected root (" + (document.Root?.Name.LocalName ?? "none") + ", Type=" + ((string?)document.Root?.Attribute("Type") ?? "none") + "). It was not changed.");
        return document;
    }
    /// <summary>
    /// Every entry that carries the companion's own name. A duplicate, or an entry without command line (left by an earlier build), used to make
    /// EXE.xml "ambiguous" and the switch failed for good: those are repaired into one entry. An entry with another, unknown command line may belong to
    /// somebody else and still stops the change.
    /// </summary>
    private static XElement[] FindOwned(XDocument document)
    {
        var entries = document.Root!.Elements("Launch.Addon").Where(e => (string?)e.Element("Name") == EntryName).ToArray();
        if (entries.Any(e => !string.IsNullOrWhiteSpace((string?)e.Element("CommandLine")) && (string?)e.Element("CommandLine") != LaunchArgument))
            throw new IOException("An ambiguous companion startup entry exists. EXE.xml was not changed.");
        return entries;
    }
    private static bool IsCurrent(XElement entry) => (string?)entry.Element("CommandLine") == LaunchArgument && !IsTrue(entry.Element("Disabled")) && !IsTrue(entry.Element("ManualLoad"));
    private static bool IsTrue(XElement? element) => string.Equals(element?.Value.Trim(), "True", StringComparison.OrdinalIgnoreCase);
    public static bool IsEnabled(SimulatorStartupTarget target)
    {
        var document = Load(target, out _);
        return FindOwned(document).Any(IsCurrent) &&
            !IsTrue(document.Root!.Element("Disabled")) && !IsTrue(document.Root.Element("Launch.ManualLoad"));
    }

    public static string? SetEnabled(SimulatorStartupTarget target, string executable, bool enabled)
    {
        var document = Load(target, out var original);
        var owned = FindOwned(document);
        var entry = owned.FirstOrDefault(IsCurrent) ?? owned.FirstOrDefault();
        if (enabled)
        {
            if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
                !Path.GetFileName(executable).Equals("RandomAndEverywhereCompanion.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Select the installed Companion executable, not the setup or a development host.");
            CompanionStoragePaths.RejectLinks(executable);
            if (IsTrue(document.Root!.Element("Disabled")) || IsTrue(document.Root.Element("Launch.ManualLoad")))
                throw new IOException("Automatic programs are disabled in EXE.xml. Global simulator settings were not changed.");
            var replacement = new XElement("Launch.Addon", new XElement("Name", EntryName),
                new XElement("Disabled", "False"), new XElement("ManualLoad", "False"),
                new XElement("Path", Path.GetFullPath(executable)), new XElement("CommandLine", LaunchArgument),
                new XElement("NewConsole", "False"));
            if (owned.Length == 1 && XNode.DeepEquals(owned[0], replacement)) return null;
            // One clean entry: the first of ours is replaced, any other of ours (old command line, duplicate) is dropped.
            if (entry is null) document.Root.Add(replacement); else entry.ReplaceWith(replacement);
            foreach (var extra in owned.Where(item => !ReferenceEquals(item, entry))) extra.Remove();
        }
        else
        {
            if (owned.Length == 0) return null;
            foreach (var item in owned) item.Remove();
        }
        var temporary = target.FilePath + ".re-" + Guid.NewGuid().ToString("N") + ".tmp";
        string? backup = null;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
                document.Save(writer);
            CompanionStoragePaths.RejectLinks(target.FilePath);
            // Do not overwrite edits made by the simulator or another installer meanwhile.
            if (original is null)
            {
                File.Move(temporary, target.FilePath);
            }
            else
            {
                if (!File.ReadAllBytes(target.FilePath).AsSpan().SequenceEqual(original))
                    throw new IOException("EXE.xml changed during this operation. Retry after closing MSFS.");
                backup = target.FilePath + ".re-backup-" + Guid.NewGuid().ToString("N");
                // Windows cannot swap an EFS-encrypted EXE.xml (ReplaceFile fails with "wrong parameter"): rewrite it in place and keep the copy.
                if (File.GetAttributes(target.FilePath).HasFlag(FileAttributes.Encrypted)) RewriteInPlace(temporary, target.FilePath, backup);
                else
                {
                    try { RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temporary, target.FilePath, backup); }
                    catch (IOException) when (File.Exists(target.FilePath) && !File.Exists(backup)) { RewriteInPlace(temporary, target.FilePath, backup); }
                }
            }
            return backup;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Uninstall: removes the companion entry from every known simulator profile; a profile that cannot be read or edited is left as it is.</summary>
    public static int RemoveEntries(IEnumerable<string> manualFolders)
    {
        var targets = new List<SimulatorStartupTarget>();
        foreach (var simulator in new[] { SimulatorType.Msfs2020, SimulatorType.Msfs2024 }) targets.AddRange(Discover(simulator));
        foreach (var folder in manualFolders)
        {
            try { targets.Add(ResolveProfile("Manual", folder)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }
        var removed = 0;
        foreach (var target in targets.DistinctBy(t => t.Folder, StringComparer.OrdinalIgnoreCase))
        {
            try { if (SetEnabled(target, string.Empty, false) is not null) removed++; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or XmlException) { }
        }
        return removed;
    }

    private static void RewriteInPlace(string source, string destination, string backup)
    {
        var bytes = File.ReadAllBytes(source);
        RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(destination, backup, false);
        using var output = new FileStream(destination, FileMode.Open, FileAccess.Write, FileShare.None);
        output.SetLength(0);
        output.Write(bytes);
        output.Flush(true);
    }
}
