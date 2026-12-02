using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundXmlDonorEvidence() => SoundXmlDonorEvidence(false);
    private static void SoundXmlStoreLinkedService() => SoundXmlDonorEvidence(true);
    private static void SoundXmlReceiptRecovery() => SoundXmlDonorEvidence(false, true);

    private static void SoundXmlDonorEvidence(bool storeLinked, bool failReceipt = false)
    {
        var root = CreateTemporaryDirectory();
        var links = new List<string>();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            if (storeLinked)
            {
                var physicalCache = Directory.CreateDirectory(Path.Combine(root, "StorePhysical")).FullName;
                var storePackage = Directory.CreateDirectory(Path.Combine(root, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe")).FullName;
                var cacheLink = Path.Combine(storePackage, "LocalCache");
                CreateTestJunction(cacheLink, physicalCache);
                links.Add(cacheLink);
                community = Directory.CreateDirectory(Path.Combine(cacheLink, "Packages", "Community")).FullName;
            }
            var missing = SoundXmlDonorDiscovery.Inspect(community, CancellationToken.None);
            True(missing.Xml is null && missing.Problems.Single().Contains("Andrew", StringComparison.Ordinal), "Missing donor did not identify the package to download.");
            var donorFolder = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack", "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound")).FullName;
            var donorFile = Path.Combine(donorFolder, "sound.xml");
            var creators = new[] { "ANDREW", "KEKKERU", "KEKRADIO", "ITALIAN", "DUSTIN" };
            var donor = "<SoundInfo><SimVarSounds>" + string.Concat(creators.Select(c =>
                $"<Sound WwiseEvent='custom_misc_sound_01' LocalVar='CPL{c}1' FileName='{c}.voice'/><Sound WwiseEvent='custom_misc_sound_01' LocalVar='{c}DISPATCH' FileName='shared.alert'/>")) + "</SimVarSounds></SoundInfo>";
            File.WriteAllText(donorFile, donor);
            File.WriteAllText(Path.Combine(donorFolder, "shared.alert.wav"), "fixture");
            Equal(0, SoundXmlDonorDiscovery.Inspect(community, CancellationToken.None).InstalledCreators.Count);
            var voiceFolder = Directory.CreateDirectory(Path.Combine(community, "custom-name", "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound")).FullName;
            File.WriteAllText(Path.Combine(voiceFolder, "KEKKERU.voice.wav"), "recording fixture");
            var targetPackage = storeLinked ? Path.Combine(root, "external-sound-pack") : Path.Combine(community, "base");
            var targetFolder = Directory.CreateDirectory(Path.Combine(targetPackage, "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound")).FullName;
            var targetFile = Path.Combine(targetFolder, "sound.xml");
            const string original = "<SoundInfo><SimVarSounds/></SoundInfo>";
            File.WriteAllText(targetFile, original);
            File.WriteAllText(Path.Combine(targetPackage, "layout.json"), "{\"content\":[]}");
            if (storeLinked)
            {
                var packageLink = Path.Combine(community, "base");
                CreateTestJunction(packageLink, targetPackage);
                links.Add(packageLink);
            }
            var simulatorRunning = true;
            using var service = new SoundXmlIntegrationService(() => simulatorRunning);
            var data = Path.Combine(root, "data");
            var deferred = service.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Deferred, deferred.State);
            Equal(original, File.ReadAllText(targetFile));
            simulatorRunning = false;
            var offered = service.RunAsync(community, data, false, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Offered, offered.State);
            Equal(original, File.ReadAllText(targetFile));
            var receiptBlocker = Path.Combine(data, "PackageIntegrity");
            if (failReceipt) { Directory.CreateDirectory(data); File.WriteAllText(receiptBlocker, "fixture blocks receipt directory"); }
            var applied = service.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult();
            if (failReceipt)
            {
                Equal(SoundXmlIntegrationState.Pending, applied.State);
                Equal(2, applied.ChangedFiles);
                True(applied.BlocksAutomaticExit && applied.BackupDirectory is not null, "Committed receipt failure hid changes or allowed exit.");
                True(SoundXmlIntegrationService.HasPendingRecovery(data), "Pending receipt did not survive in the journal.");
                Equal(0, SoundXmlPatchTransaction.Pending(data).Count);
                Equal(1, SoundXmlPatchTransaction.PendingReceipts(data).Count);
                var after = File.ReadAllBytes(targetFile);
                var afterLayout = File.ReadAllBytes(Path.Combine(targetPackage, "layout.json"));
                var afterTime = File.GetLastWriteTimeUtc(targetFile);
                var operation = applied.BackupDirectory;
                using var retry = new SoundXmlIntegrationService(() => false);
                True(retry.RunAsync(community, data, false, CancellationToken.None).GetAwaiter().GetResult().BlocksAutomaticExit, "A repeated receipt failure was ignored.");
                File.Delete(receiptBlocker);
                applied = retry.RunAsync(community, data, false, CancellationToken.None).GetAwaiter().GetResult();
                Equal(operation, applied.BackupDirectory);
                True(File.ReadAllBytes(targetFile).SequenceEqual(after) && File.ReadAllBytes(Path.Combine(targetPackage, "layout.json")).SequenceEqual(afterLayout), "Receipt retry reapplied or rolled back committed simulator files.");
                Equal(afterTime, File.GetLastWriteTimeUtc(targetFile));
                False(SoundXmlIntegrationService.HasPendingRecovery(data), "Completed receipt still blocks exit.");
                Equal(1, Directory.GetDirectories(Path.Combine(data, "SoundXmlRecovery")).Length);
            }
            Equal(SoundXmlIntegrationState.Applied, applied.State);
            Equal(2, applied.ChangedFiles);
            True(applied.BackupDirectory is not null && Directory.Exists(applied.BackupDirectory), "Service omitted backup summary.");
            True(applied.BackupDirectory!.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Backup escaped selected app data.");
            True(!Directory.Exists(Path.Combine(community, "SoundXmlRecovery")) &&
                !Directory.Exists(Path.Combine(Path.GetDirectoryName(community)!, "SoundXmlRecovery")) &&
                !Directory.Exists(Path.Combine(targetPackage, "SoundXmlRecovery")), "Recovery data was created inside or beside simulator packages.");
            True(!Directory.EnumerateFiles(targetPackage, "*.tmp", SearchOption.AllDirectories).Any(), "A staging file remained in the sound package.");
            using var restartedService = new SoundXmlIntegrationService(() => false);
            Equal(SoundXmlIntegrationState.Ready, restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult().State);
            // A later soundpack update removes the entries: automatic re-evaluation restores them.
            File.WriteAllText(targetFile, original);
            Equal(SoundXmlIntegrationState.Applied, restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult().State);
            var installed = SoundXmlDonorDiscovery.Inspect(community, CancellationToken.None);
            Equal("KEKKERU", installed.InstalledCreators.Single());
            Equal(donor, installed.Xml);
            File.Delete(Path.Combine(voiceFolder, "KEKKERU.voice.wav"));
            Equal(0, SoundXmlDonorDiscovery.Inspect(community, CancellationToken.None).InstalledCreators.Count);
            var retained = File.ReadAllBytes(targetFile);
            Equal(SoundXmlIntegrationState.Ready, restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult().State);
            True(File.ReadAllBytes(targetFile).SequenceEqual(retained), "Removing a voice pack removed XML entries.");
            File.WriteAllText(donorFile, "<SoundInfo><SimVarSounds/></SoundInfo>");
            True(SoundXmlDonorDiscovery.Inspect(community, CancellationToken.None).Xml is null, "Incomplete donor accepted.");
            var blocked = restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Pending, blocked.State);
            True(blocked.BlocksAutomaticExit, "Pending error allowed automatic shutdown.");
            // A partial donor cannot prove which missing creators are installed.
            File.WriteAllText(Path.Combine(voiceFolder, "KEKKERU.voice.wav"), "recording fixture");
            File.WriteAllText(targetFile, original);
            File.WriteAllText(donorFile, "<SoundInfo><SimVarSounds><Sound WwiseEvent='custom_misc_sound_01' LocalVar='CPLKEKKERU1' FileName='KEKKERU.voice'/></SimVarSounds></SoundInfo>");
            var layoutFile = Path.Combine(targetPackage, "layout.json");
            var beforeLayout = File.ReadAllBytes(layoutFile);
            var beforeRecovery = Directory.GetFiles(data, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
            var partial = restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Pending, partial.State);
            Equal(0, partial.ChangedFiles);
            True(partial.BlocksAutomaticExit && partial.Messages.Any(message => message.Contains("Andrew mission/Basepack ZIP", StringComparison.Ordinal)),
                "Partial donor must identify the package to redownload and block automatic exit.");
            Equal(original, File.ReadAllText(targetFile));
            True(File.ReadAllBytes(layoutFile).SequenceEqual(beforeLayout), "Partial donor changed target layout.");
            Equal(beforeRecovery.Count, Directory.GetFiles(data, "*", SearchOption.AllDirectories).Length);
            True(beforeRecovery.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)), "Partial donor changed retained recovery evidence.");
            File.WriteAllText(donorFile, donor);
            var retried = restartedService.RunAsync(community, data, CancellationToken.None).GetAwaiter().GetResult();
            Equal(SoundXmlIntegrationState.Applied, retried.State);
            True(retried.BackupDirectory is not null && Directory.Exists(retried.BackupDirectory), "Valid donor retry omitted its backup.");
            True(File.ReadAllText(targetFile).Contains("CPLKEKKERU1", StringComparison.Ordinal), "Valid donor retry did not restore installed creator entries.");
        }
        finally
        {
            foreach (var link in links.AsEnumerable().Reverse()) if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, true);
        }
    }
}
