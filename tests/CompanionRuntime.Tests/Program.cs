using System;
using System.IO;
using System.Linq;
using HPGMissionCompanion;

internal static class Program
{
    private static int checks;
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--model") return RuntimeAuditTests.FakePiper(args);
        if (args.Length == 2 && args[0] == "--speech-test-worker") return LocalSpeechTests.Child(args[1]);
        if (args.Length == 2 && args[0] == "--diagnostic-recovery-worker") return DiagnosticRecoveryTests.Child(args[1]);
        if (args.Length > 0 && args[0] == "--pack-contract")
        {
            try { PackSemanticContractTests.Published(args.Skip(1).ToArray(), Require); Console.WriteLine("All " + checks + " published-pack checks passed."); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        try { args = TestRun.Configure(args); }
        catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return 2; }
        if (args.Length != 0) { Console.Error.WriteLine("Unknown test arguments: " + string.Join(" ", args)); return 2; }
        var root = Path.Combine(Path.GetTempPath(), "RECompanionTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "hello.wav"), "not played by tests");
            Run("Runtime startup and imports", () => InitialChecks(root));
            Run("RecordedPlaybackTests", () => RecordedPlaybackTests.Run(root, Require));
            Run("RecordedLibraryTests", () => RecordedLibraryTests.Run(root, Require));
            Run("SyntheticEngineTests", () => SyntheticEngineTests.Run(root, Require));
            Run("BasepackPlaybackContractTests", () => BasepackPlaybackContractTests.Run(root, Require));
            Run("NamedCrewTests", () => NamedCrewTests.Run(root, Require));
            Run("NamedCrewCommandTests", () => NamedCrewCommandTests.Run(root, Require));
            Run("RuntimePayloadTests", () => RuntimePayloadTests.Run(Require));
            Run("FeedbackTests", () => FeedbackTests.Run(root, Require));
            Run("SpeechCommandTests", () => SpeechCommandTests.Run(Require));
            Run("MissionSpeechBridgeTests", () => MissionSpeechBridgeTests.Run(Require));
            Run("MissionSpeechContractTests", () => MissionSpeechContractTests.Run(Require));
            Run("SpeechControllerTests", () => SpeechControllerTests.Run(Require));
            Run("PttSoundsWatcherTests", () => PttSoundsWatcherTests.Run(Require));
            Run("SpeechExtraPhraseTests", () => SpeechExtraPhraseTests.Run(Require));
            Run("SpeechAcousticTests", () => SpeechAcousticTests.Run(Require));
            Run("SpeechTrainingTests", () => SpeechTrainingTests.Run(Require));
            Run("SpeechCalibrationTests", () => SpeechCalibrationTests.Run(Require));
            Run("LocalSpeechTests", () => LocalSpeechTests.Run(Require));
            Run("WhisperRecognizerTests", () => WhisperRecognizerTests.Run(Require));
            Run("PttFeedbackPreviewTests", () => PttFeedbackPreviewTests.Run(Require));
            Run("PttSoundFilesTests", () => PttSoundFilesTests.Run(Require));
            Run("ProfileCrewTests", () => ProfileCrewTests.Run(Require));
            Run("CrewMissionContractTests", () => CrewMissionContractTests.Run(root, Require));
            Run("RadioContractTests", () => RadioContractTests.Run(root, Require));
            Run("RadioPreviewContractTests", () => RadioPreviewContractTests.Run(Require));
            Run("VoxBurstTests", () => VoxBurstTests.Run(Require));
            Run("AmbientNoiseTests", () => AmbientNoiseTests.Run(Require));
            Run("SchedulerContractTests", () => SchedulerContractTests.Run(root, Require));
            Run("WorldRevisionContractTests", () => WorldRevisionContractTests.Run(root, Require));
            Run("RuntimeMetadataTests", () => RuntimeMetadataTests.Run(root, Require));
            Run("LanguageKeyTests", () => LanguageKeyTests.Run(Require));
            Run("VoiceLanguageLvarTests", () => VoiceLanguageLvarTests.Run(Require));
            Run("PackSemanticContractTests", () => PackSemanticContractTests.Run(root, Require));
            Run("MemoryLogTests", () => MemoryLogTests.Run(root, Require));
            Run("ServerLimitTests", () => ServerLimitTests.Run(Require));
            Run("RuntimeAuditTests", () => RuntimeAuditTests.Run(root, Require));
            Run("DiagnosticRecoveryTests", () => DiagnosticRecoveryTests.Run(root, Require));
            if (!TestRun.HasSelection()) return 2;
            TestRun.ReportTimings();
            Console.WriteLine("All " + TestRun.Count + " runtime/audio scenarios passed. No audio device, simulator or UI was started.");
            if (TestRun.Verbose) Console.WriteLine("Assertions passed: " + checks);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(root, true); }
    }
    private static void InitialChecks(string root)
    {
        var xml = Path.Combine(root, "SoundMappings.xml");
        File.WriteAllText(xml, "<SoundList category=\"Test\"><Sound LocalVar=\"CPLAND1\" FileName=\"hello,missing\"/></SoundList>");
        var pack = RecordedAudio.Load(xml);
        Require(pack.Name == "Test", "Pack category");
        Require(pack.Mappings.Count == 1, "Playable mapping retained");
        Require(pack.Mappings[0].Variable == "L:CPLAND1", "Local variable normalization");
        Require(pack.Mappings[0].Files.Count == 1 && pack.Warnings.Count == 1, "Missing variants are warnings");
        File.WriteAllText(xml, "<SoundList><Sound LocalVar=\"X\" FileName=\"../outside.wav\"/></SoundList>");
        pack = RecordedAudio.Load(xml);
        Require(pack.Mappings.Count == 0 && pack.Warnings.Count == 1, "Traversal rejected");
        var settings = new Settings { AudioFolder = "user-audio", WorkFolder = "user-work" };
        settings.AudioOut.HeadsetDevice = "user-device";
        Profiles.Apply(Profiles.Recommended(), settings);
        Require(settings.AudioFolder == "user-audio" && settings.WorkFolder == "user-work" && settings.AudioOut.HeadsetDevice == "user-device", "Profiles preserve machine-specific paths and outputs");
        int major, minor;
        Require(VersionCompatibility.ParseVersion("v0.19", out major, out minor) && major == 0 && minor == 19, "Protocol versions use integer components");
        var previousPackRoot = Ctx.BaseDir;
        var previousPacks = VoicePacks.Packs;
        try
        {
            Ctx.BaseDir = Path.Combine(root, "pack-compatibility");
            Directory.CreateDirectory(VoicePacks.Dir);
            var installedPack = Path.Combine(VoicePacks.Dir, "EN.xml");
            const string originalPack = "<voicepack name=\"EN\" version=\"1\"/>";
            File.WriteAllText(installedPack, originalPack);
            var futurePack = Path.Combine(root, "future-pack.xml");
            File.WriteAllText(futurePack, "<voicepack name=\"EN\" version=\"999\" minapp=\"999.0\"/>");
            var incompatibleRejected = false;
            try { VoicePacks.Install(futurePack, _ => true); }
            catch (InvalidOperationException error) { incompatibleRejected = error.Message.Contains("program 999.0"); }
            Require(incompatibleRejected, "Future engine requirements reject even the base EN pack before replacement");
            Require(File.ReadAllText(installedPack) == originalPack && !Directory.Exists(VoicePacks.ObsoleteDir),
                "Incompatible imports preserve installed bytes and create no archive");
            VoicePacks.Packs = new System.Collections.Generic.List<VoicePack> { new VoicePack { Name = "EN", Version = 24 } };
            var translationPath = Path.Combine(root, "translation.xml");
            File.WriteAllText(translationPath, "<voicepack name=\"DE\" version=\"2\" basever=\"25\"/>");
            var translationRejected = false;
            try { VoicePacks.Install(translationPath, _ => true); }
            catch (InvalidOperationException) { translationRejected = true; }
            Require(translationRejected && !File.Exists(Path.Combine(VoicePacks.Dir, "DE.xml")),
                "Translation needing a newer EN base is rejected before installation");
            File.WriteAllText(Path.Combine(VoicePacks.Dir, "DE.xml"), "<voicepack name=\"DE\" version=\"2\" basever=\"23\"/>");
            File.WriteAllText(translationPath, "<voicepack name=\"DE\" version=\"2\" basever=\"23\"/>");
            var compatibleConfirmation = false;
            VoicePacks.Install(translationPath, _ => { compatibleConfirmation = true; return false; });
            Require(compatibleConfirmation, "Older translation with English fallback must remain importable");
            foreach (var invalidBase in new[] { "unknown", "0", "-1", "99999999999999999999" })
            {
                File.WriteAllText(translationPath, "<voicepack name=\"DE\" version=\"3\" basever=\"" + invalidBase + "\"/>");
                var invalidBaseRejected = false;
                try { VoicePacks.Install(translationPath, _ => true); }
                catch (InvalidOperationException) { invalidBaseRejected = true; }
                Require(invalidBaseRejected && VoicePacks.Load(Path.Combine(VoicePacks.Dir, "DE.xml")).Version == 2 &&
                    !Directory.Exists(VoicePacks.ObsoleteDir), "Malformed declared base version cannot bypass compatibility: " + invalidBase);
            }
            foreach (var malformedMinimum in new[] { "unknown", "0.39suffix", "999999999999999999999.0" })
            {
                File.WriteAllText(futurePack, "<voicepack name=\"EN\" version=\"999\" minapp=\"" + malformedMinimum + "\"/>");
                Require(!VoicePacks.Load(futurePack).Usable, "Malformed minimum engine version is not silently ignored: " + malformedMinimum);
                var invalidMinimumRejected = false;
                try { VoicePacks.Install(futurePack, _ => true); }
                catch (InvalidOperationException) { invalidMinimumRejected = true; }
                Require(invalidMinimumRejected && File.ReadAllText(installedPack) == originalPack && !Directory.Exists(VoicePacks.ObsoleteDir),
                    "Invalid compatibility metadata preserves installed pack and avoids backup mutation");
            }
            var replacementBytes = System.Text.Encoding.Unicode.GetBytes("<voicepack name=\"EN\" version=\"2\"/>");
            File.WriteAllText(futurePack, "<voicepack name=\"EN\" version=\"1\"/>");
            var concurrentWriteBlocked = false;
            var declined = VoicePacks.Install(futurePack, _ =>
            {
                try { File.WriteAllText(futurePack, "changed after validation"); }
                catch (IOException) { concurrentWriteBlocked = true; }
                return false;
            });
            Require(concurrentWriteBlocked && declined.StartsWith("Not installed:", StringComparison.Ordinal),
                "Import holds the validated source against writes during confirmation");
            Require(File.ReadAllText(installedPack) == originalPack && !Directory.Exists(VoicePacks.ObsoleteDir),
                "Declined import leaves original pack and backups untouched");
            var lockedRejected = false;
            using (var locked = new FileStream(installedPack, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { RuntimeAtomicFile.WriteBytes(installedPack, replacementBytes); }
                catch (IOException) { lockedRejected = true; }
            }
            Require(lockedRejected && File.ReadAllText(installedPack) == originalPack,
                "Atomic pack replacement preserves old bytes when target is locked");
            Require(Directory.GetFiles(VoicePacks.Dir, "*.new").Length == 0,
                "Failed atomic pack replacement cleans its own temporary file");
            File.WriteAllText(futurePack, "<voicepack name=\"EN\" version=\"2\"/>");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var importFailed = false;
                using (var locked = new FileStream(installedPack, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { VoicePacks.Install(futurePack, _ => true); }
                    catch (IOException) { importFailed = true; }
                }
                Require(importFailed && File.ReadAllText(installedPack) == originalPack,
                    "Full import failure leaves the original pack usable on attempt " + attempt);
            }
            var retainedBackups = Directory.GetFiles(VoicePacks.ObsoleteDir, "*.xml");
            Require(retainedBackups.Length == 2 && File.ReadAllText(retainedBackups[0]) == originalPack &&
                File.ReadAllText(retainedBackups[1]) == originalPack,
                "Repeated failed imports retain distinct verified original backups");
            Require(Directory.GetFiles(VoicePacks.Dir, "*.new", SearchOption.AllDirectories).Length == 0,
                "Failed full imports leave no temporary files in live or backup directories");
            RuntimeAtomicFile.WriteBytes(installedPack, replacementBytes);
            Require(Convert.ToBase64String(File.ReadAllBytes(installedPack)) == Convert.ToBase64String(replacementBytes),
                "Atomic pack replacement preserves exact source encoding and bytes");
            File.WriteAllText(installedPack, originalPack);
            const string updatedPack = "<voicepack name=\"EN\" version=\"2\"><message key=\"FIXTURE\"><o>Updated text</o></message></voicepack>";
            File.WriteAllText(futurePack, updatedPack);
            var installedMessage = VoicePacks.Install(futurePack, _ => true);
            Require(installedMessage.StartsWith("Installed EN version 2", StringComparison.Ordinal) &&
                File.ReadAllText(installedPack) == updatedPack && VoicePacks.Find("EN").Version == 2,
                "Successful full import commits exact XML and refreshes installed version");
            Require(VoicePacks.Find("EN").Messages.ContainsKey("FIXTURE"), "Imported messages are available after runtime refresh");
            var allBackups = Directory.GetFiles(VoicePacks.ObsoleteDir, "*.xml");
            Require(allBackups.Length == 3 && allBackups.All(path => File.ReadAllText(path) == originalPack),
                "Successful retry preserves previous failed-attempt backups and archives original content");
            Require(Directory.GetFiles(VoicePacks.Dir, "*.new", SearchOption.AllDirectories).Length == 0,
                "Successful full import leaves no temporary files");
            Ctx.BaseDir = Path.Combine(root, "translation-prerequisites");
            Directory.CreateDirectory(VoicePacks.Dir);
            var originals = new System.Collections.Generic.Dictionary<string, string> {
                { "EN", "<voicepack name='EN' version='41'/>" }, { "FR", "<voicepack name='FR' version='25' basever='41'/>" },
                { "DE", "<voicepack name='DE' version='27' basever='41'/>" } };
            foreach (var entry in originals) File.WriteAllText(Path.Combine(VoicePacks.Dir, entry.Key + ".xml"), entry.Value);
            VoicePacks.Refresh();
            const string french = "<voicepack name='FR' version='29' basever='43'/>";
            File.WriteAllText(translationPath, french);
            string reason = "";
            try { VoicePacks.Install(translationPath, _ => true); }
            catch (InvalidOperationException error) { reason = error.Message; }
            Require(reason.Contains("English base pack version 43") && reason.Contains("installed English pack is version 41") &&
                originals.All(entry => File.ReadAllText(Path.Combine(VoicePacks.Dir, entry.Key + ".xml")) == entry.Value) &&
                !Directory.Exists(VoicePacks.ObsoleteDir), "Rejected translation names the required and installed English versions and preserves all original packs");
            foreach (var content in new[] { "<voicepack name='EN' version='43'/>", french, "<voicepack name='DE' version='28' basever='43'/>" })
            {
                File.WriteAllText(translationPath, content);
                VoicePacks.Install(translationPath, _ => true);
            }
            var archives = Directory.GetFiles(VoicePacks.ObsoleteDir, "*.xml").Select(File.ReadAllText).ToArray();
            Require(VoicePacks.Find("EN").Version == 43 && VoicePacks.Find("FR").Version == 29 && VoicePacks.Find("DE").Version == 28 &&
                archives.Length == 3 && originals.Values.All(value => archives.Contains(value)),
                "EN-first installation refreshes all three versions and archives each original");

        }
        finally { Ctx.BaseDir = previousPackRoot; VoicePacks.Packs = previousPacks; Say.Reload(); }
        File.WriteAllText(xml, "<!DOCTYPE voicepack [<!ENTITY x SYSTEM 'file:///C:/Windows/win.ini'>]><voicepack name='Untrusted' version='1'>&x;</voicepack>");
        Require(!VoicePacks.Load(xml).Usable, "External XML entities are rejected");
        var escaped = false;
        try { RuntimeFileSafety.ManagedPath(root, "../outside"); }
        catch (InvalidDataException) { escaped = true; }
        Require(escaped, "Managed runtime paths reject traversal");
        RandomEverywhereInstaller.Storage.CompanionStoragePaths.PreflightDownloads(root);
        var outputSession = PiperOutputStorage.Create(root);
        Require(outputSession.StartsWith(Path.Combine(root, "Temp", "Piper") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Piper output stays in selected audio storage");
        var outputWav = Path.Combine(outputSession, "speech.wav");
        File.WriteAllText(outputWav, "fixture");
        Require(PiperOutputStorage.ValidateOutput(outputSession, outputWav) == outputWav, "Piper accepts its own output");
        var outsideOutputBlocked = false;
        try { PiperOutputStorage.ValidateOutput(outputSession, Path.Combine(root, "hello.wav")); }
        catch (IOException) { outsideOutputBlocked = true; }
        Require(outsideOutputBlocked, "Piper rejects output outside its session");
        var retainedOutput = Path.Combine(outputSession, "unknown.txt");
        File.WriteAllText(retainedOutput, "preserve");
        PiperOutputStorage.Cleanup(outputSession);
        Require(!File.Exists(outputWav) && File.Exists(retainedOutput) && File.Exists(Path.Combine(root, "hello.wav")), "Piper cleanup preserves unknown files and other audio");
        File.Delete(retainedOutput);
        PiperOutputStorage.Cleanup(outputSession);
        Require(!Directory.Exists(outputSession), "Empty Piper output session is removed");
        Require(!RuntimeFileSafety.HasReparsePoint(Path.Combine(root, "not-yet-created", "voice.onnx")), "Missing descendants are not treated as reparse points");
        Require(RuntimeFileSafety.ManagedPath(root, @"voices\piper\en_US-ryan-high.onnx").StartsWith(root, StringComparison.OrdinalIgnoreCase), "Worker accepts managed voice destinations");
        var oldBaseDir = Ctx.BaseDir;
        var progressCalls = 0;
        try
        {
            Ctx.BaseDir = Path.Combine(root, "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "Packages", ".RandomEverywhereCompanion", "Audio");
            var blocked = false;
            try { Profiles.Download(new ProfileNeeds { Engine = true }, message => progressCalls++, (label, done, total) => progressCalls++); }
            catch (IOException) { blocked = true; }
            Require(blocked && progressCalls == 0, "Unsafe profile storage fails once before any download or progress");
            Require(!Directory.Exists(Ctx.BaseDir), "Failed profile preflight creates no simulator folders");
        }
        finally { Ctx.BaseDir = oldBaseDir; }
        Require(!SimLink.Connected, "Simulator connection is false before a real session");
    }

    private static void Run(string name, Action test)
    {
        if (!TestRun.Matches(name)) return;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var passed = false;
        try { test(); passed = true; }
        finally { TestRun.Record(name, timer, passed); }
    }

    private static void Require(bool value, string name)
    {
        if (!value) throw new Exception(name);
        checks++;
        if (TestRun.Verbose) Console.WriteLine("CHECK " + name);
    }
}
