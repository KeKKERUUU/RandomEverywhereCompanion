using System.Text;
using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void RunBasepackPlacementContracts()
    {
        Run("Basepack sound counts reject unsafe partial mappings and empty WAVs", BasepackMappingTruthful);
        RunWindows("Basepack mappings reject NTFS alternate data streams", BasepackMappingRejectsAlternateStreams, "Requires Windows filename and alternate-stream semantics; runs in Windows CI.");
        RunWindows("Basepack updates resolve Store and linked-package destinations without duplicate audio", BasepackStoreLinkedUpdate, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Basepack review and recovery reject a retargeted package link", BasepackRetargetedPackage, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
    }

    private static void BasepackMappingTruthful()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = Directory.CreateDirectory(Path.Combine(root, MissionSoundCheck.PackFolder)).FullName;
            var mapping = Path.Combine(package, "SoundMappings.xml");
            File.WriteAllText(mapping, "<SoundList><Sound LocalVar='TEST' FileName='good.wav'/></SoundList>");
            var missingFolder = MissionSoundCheck.Inspect(root);
            True(missingFolder.Present && !missingFolder.Complete && missingFolder.Missing.SequenceEqual(["good.wav"]), "Missing Sound directory was hidden.");
            var sound = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound")).FullName;
            File.WriteAllBytes(Path.Combine(sound, "good.wav"), []);
            True(!MissionSoundCheck.Inspect(root).Complete, "Zero-byte audio was reported installed.");
            File.WriteAllText(Path.Combine(sound, "good.wav"), "fixture");
            True(MissionSoundCheck.Inspect(root).Complete, "Valid mapping was not counted.");
            foreach (var invalid in new[] { "../escape", "bad/", "", "bad." })
            {
                File.WriteAllText(mapping, "<SoundList><Sound FileName='good.wav'/><Sound FileName='" + invalid + "'/></SoundList>");
                False(MissionSoundCheck.Inspect(root).MappingValid, "Bad mapped file was silently discarded: " + invalid);
            }
            File.WriteAllText(mapping, "<!DOCTYPE SoundList [<!ENTITY ext SYSTEM 'file:///missing'>]><SoundList><Sound FileName='&ext;'/></SoundList>");
            False(MissionSoundCheck.Inspect(root).MappingValid, "DTD mapping was accepted.");
            File.WriteAllText(mapping, "<SoundList><Sound FileName='good.wav'/></SoundList>");
            using (var held = new FileStream(mapping, FileMode.Open, FileAccess.Read, FileShare.None))
                MapFailure(() => MissionSoundCheck.Inspect(root));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void BasepackMappingRejectsAlternateStreams()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = Directory.CreateDirectory(Path.Combine(root, MissionSoundCheck.PackFolder)).FullName;
            File.WriteAllText(Path.Combine(package, "SoundMappings.xml"), "<SoundList><Sound FileName='good.wav'/><Sound FileName='stream:ads'/></SoundList>");
            False(MissionSoundCheck.Inspect(root).MappingValid, "NTFS alternate stream was accepted as a mapped filename.");
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class LinkedBasepackFixture : IDisposable
    {
        internal string Root = CreateTemporaryDirectory();
        internal string PhysicalCache => Path.Combine(Root, "Physical");
        internal string CacheLink => Path.Combine(Root, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache");
        internal string Community => Path.Combine(CacheLink, "Packages", "Community");
        internal string Package => Path.Combine(Root, "Basepack");
        internal string Link => Path.Combine(Community, MissionSoundCheck.PackFolder);
        internal string Sound => Path.Combine(Package, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
        internal string Data => Path.Combine(Root, "Data");
        internal string Backup => Path.Combine(Data, "Backups", "Sounds");
        internal byte[] Replacement = Encoding.UTF8.GetBytes("replacement effect bytes");
        internal byte[] Crash = Encoding.UTF8.GetBytes("new crash effect bytes");
        internal HttpClient Client;
        internal BasepackSoundUpdateService Service;
        internal LinkedBasepackFixture()
        {
            Directory.CreateDirectory(PhysicalCache); Directory.CreateDirectory(Path.GetDirectoryName(CacheLink)!);
            CreateTestJunction(CacheLink, PhysicalCache); Directory.CreateDirectory(Community); Directory.CreateDirectory(Sound);
            File.WriteAllText(Path.Combine(Sound, "AND.NEW.DISPATCH.wav"), "original effect");
            File.WriteAllText(Path.Combine(Sound, "SoundMappings.xml"), "<SoundList><Sound LocalVar='NOTICE' FileName='AND.NEW.DISPATCH.wav'/><Sound LocalVar='CRYAPP1' FileName='AND.crash.cough1.wav'/></SoundList>");
            File.WriteAllText(Path.Combine(Package, "layout.json"), "{\"content\":[]}");
            File.WriteAllText(Path.Combine(Package, "manifest.json"), "{\"total_package_size\":\"0\"}");
            CreateTestJunction(Link, Package);
            var commit = new string('a', 40);
            var tree = System.Text.Json.JsonSerializer.Serialize(new { sha = commit, truncated = false, tree = new[]
            {
                new { path = "sound/AND.NEW.DISPATCH.wav", type = "blob", mode = "100644", size = Replacement.Length, sha = GitBlob(Replacement) },
                new { path = "sound/AND.crash.cough1.wav", type = "blob", mode = "100644", size = Crash.Length, sha = GitBlob(Crash) }
            }});
            Client = new HttpClient(new StubHandler(url => url == "https://commit.test/" ? Encoding.UTF8.GetBytes("{\"sha\":\"" + commit + "\"}") :
                url == "https://tree.test/" + commit ? Encoding.UTF8.GetBytes(tree) :
                url.EndsWith("/AND.NEW.DISPATCH.wav", StringComparison.Ordinal) ? Replacement :
                url.EndsWith("/AND.crash.cough1.wav", StringComparison.Ordinal) ? Crash : null));
            Service = new(Client, "https://tree.test/{commit}", "https://raw.test/", "https://commit.test/") { SimulatorRunning = () => false };
        }
        public void Dispose()
        {
            Client.Dispose();
            if (Directory.Exists(Link)) Directory.Delete(Link);
            Directory.Delete(CacheLink);
            Directory.Delete(Root, true);
        }
    }

    private static void BasepackStoreLinkedUpdate()
    {
        using var f = new LinkedBasepackFixture();
        var before = MissionSoundCheck.Inspect(f.Community);
        Equal(f.Sound, before.SoundFolder); Equal(2, before.Total); Equal(1, before.Missing.Count);
        var plan = f.Service.PlanAsync(f.Community, CancellationToken.None).GetAwaiter().GetResult();
        Equal(f.Package, plan.SourcePackage);
        var result = f.Service.ApplyAsync(f.Community, plan, f.Backup, f.Data, true, CancellationToken.None).GetAwaiter().GetResult();
        Equal(1, result.Added); Equal(1, result.Replaced);
        True(MissionSoundCheck.Inspect(f.Community).Complete, "Installed effects were not immediately visible.");
        True(File.ReadAllBytes(Path.Combine(f.Sound, "AND.crash.cough1.wav")).SequenceEqual(f.Crash), "New crash sound not installed.");
        True(File.Exists(result.BackupPath!), "Changed sound lost its backup.");
        False(Directory.Exists(Path.Combine(f.Data, "Audio", "audio")), "A duplicate synthetic sound library was created.");
        Equal(0, f.Service.PlanAsync(f.Community, CancellationToken.None).GetAwaiter().GetResult().Count);
    }

    private static void BasepackRetargetedPackage()
    {
        using var f = new LinkedBasepackFixture();
        var other = Directory.CreateDirectory(Path.Combine(f.Root, "OtherBasepack")).FullName;
        var plan = f.Service.PlanAsync(f.Community, CancellationToken.None).GetAwaiter().GetResult();
        Directory.Delete(f.Link); CreateTestJunction(f.Link, other);
        MapFailure(() => f.Service.ApplyAsync(f.Community, plan, f.Backup, f.Data, true, CancellationToken.None).GetAwaiter().GetResult());
        False(Directory.EnumerateFileSystemEntries(other).Any(), "Changed link received writes before approval.");
        Directory.Delete(f.Link); CreateTestJunction(f.Link, f.Package);
        var original = RecoverySnapshot(f.Package);
        f.Service.Checkpoint = point =>
        {
            if (point != "sound:0") return;
            Directory.Delete(f.Link); CreateTestJunction(f.Link, other);
        };
        MapFailure(() => f.Service.ApplyAsync(f.Community, plan, f.Backup, f.Data, true, CancellationToken.None).GetAwaiter().GetResult());
        True(BasepackSoundUpdateService.HasPendingRecovery(f.Data), "Retargeted recovery was discarded.");
        MapFailure(() => BasepackSoundUpdateService.RecoverPending(f.Community, f.Data, () => false));
        False(Directory.EnumerateFileSystemEntries(other).Any(), "Recovery wrote into the foreign link target.");
        Directory.Delete(f.Link); CreateTestJunction(f.Link, f.Package);
        Equal(1, BasepackSoundUpdateService.RecoverPending(f.Community, f.Data, () => false));
        AssertRecoverySnapshot(f.Package, original);
    }
}
