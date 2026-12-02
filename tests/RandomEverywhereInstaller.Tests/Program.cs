using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Reflection.Metadata;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using RandomEverywhereInstaller.Core.Installer;
using RandomEverywhereInstaller.Core.Companion;
using RandomEverywhereInstaller.Infrastructure.Companion;
using RandomEverywhereInstaller.Core.Models;
using RandomEverywhereInstaller.Core.Updates;
using RandomEverywhereInstaller.Core.Wizard;
using RandomEverywhereInstaller.Infrastructure.Localization;
using RandomEverywhereInstaller.Infrastructure.Installer;
using RandomEverywhereInstaller.Infrastructure.Updates;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static readonly List<string> Failures = [];
    private static int _passedTests;

    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--mfcc-benchmark") return BenchmarkMfccDataset(args[1], args[2]);
        if (args.Length == 4 && args[0] == "--archived-build-selection")
        {
            DownloadArchivedSelection(args[1], args[2], args[3]).GetAwaiter().GetResult();
            return 0;
        }
        // The tests never use the data folder of the installed program: a leftover journal there blocked its recovery (2026-11-15).
        Environment.SetEnvironmentVariable("RE_COMPANION_DATA_ROOT", Path.Combine(Path.GetTempPath(), "re-test-data-" + Guid.NewGuid().ToString("N")[..8]));
        Environment.SetEnvironmentVariable("RE_TEST_SIMULATOR_PROBE", "off");
        try { args = TestRun.Configure(args); }
        catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return 2; }
        if (args.Length == 1 && args[0] == "--inventory-tests")
        {
            Run("Original inventories retain all package files and archive documents", SuppliedPackageInventoriesLoad);
            RunInventoryContracts();
            return ReportTestResults();
        }
        if (args.Length == 3 && args[0] == "--error-transcript-child") return ErrorTranscriptChild(args[1], args[2]);
        if (args.Length == 1 && args[0] == "--error-transcript-tests") { RunTranscriptTests(); return ReportTestResults(); }
        if (args.Length == 3 && args[0] == "--basepack-source-crash") return BasepackSourceCrashChild(args[1], args[2]);
        if (args.Length == 3 && args[0] == "--mission-copy-crash") return MissionCopyCrashChild(args[1], args[2]);
        if (args.Length == 2 && args[0] == "--basepack-resume-crash") return BasepackResumeCrashChild(args[1]);
        if (args.Length == 1 && args[0] == "--basepack-resume-tests") { RunBasepackResumeTests(); return ReportTestResults(); }
        if (args.Length == 2 && args[0] == "--diagnostic-recovery-child") return DiagnosticRecoveryChild(args[1]);
        if (args.Length == 1 && args[0] == "--diagnostic-recovery-tests") { RunDiagnosticRecoveryTests(); return ReportTestResults(); }
        // Legacy CLI alias now checks resource contracts, never editorial wording.
        if (args.Length == 1 && args[0] == "--terminology-audit-test") { RunLocalizationContracts(); return ReportTestResults(); }
        if (args.Length == 1 && args[0] == "--release-notes-tests") { Run("Release bodies remain bound to exact app and mission targets", ReleaseBodiesFollowTheirTarget); return ReportTestResults(); }
        if (args.Length == 1 && args[0] == "--appx-install-tests") { RunAppxInstallTests(); return ReportTestResults(); }
        if (args.Length == 1 && args[0] == "--preflight-log-tests")
        {
            RunAppxInstallTests();
            Run("Diagnostic detail failures cannot interrupt operations", DiagnosticDetailsCannotInterruptOperations);
            Run("Diagnostic details are bounded before serialization", DiagnosticDetailsAreBoundedBeforeSerialization);
            return ReportTestResults();
        }
        if (args.Length == 1 && args[0] == "--package-receipt-path-tests") { RunPackageReceiptPathTests(); return ReportTestResults(); }
        if (args.Length == 1 && args[0] == "--map-repair-tests") { RunMapRepairContracts(); return ReportTestResults(); }
        if (args.Length == 1 && args[0] == "--basepack-placement-tests") { RunBasepackPlacementContracts(); return ReportTestResults(); }
        if (args.Length == 4 && args[0] == "--durable-recovery-crash-fixture")
            return DurableRecoveryCrashChild(args[1], args[2], args[3]);
        if (args.Length == 1 && args[0] == "--durable-recovery-tests")
        {
            RunDurableRecoveryTests();
            return ReportTestResults();
        }
        if (args.Length == 2 && args[0] == "--sound-crash-fixture") return SoundCrashChild(args[1]);
        if (args.Length == 3 && args[0] == "--basepack-crash-fixture") return BasepackCrashChild(args[1], args[2]);
        if (args.Length == 1 && args[0] == "--basepack-sound-tests")
        {
            RunBasepackSoundTests();
            return ReportTestResults();
        }
        if (args.Length != 0) { Console.Error.WriteLine("Unknown test arguments: " + string.Join(" ", args)); return 2; }
        RunAppxInstallTests();
        RunDiagnosticRecoveryTests();
        RunTranscriptTests();
        Run("Original inventories retain all package files and archive documents", SuppliedPackageInventoriesLoad);
        Run("No raw File.Copy or File.Replace outside EncryptionSafeFile", NoRawCopyOrReplaceOutsideEncryptionSafeFile);
        Run("EncryptionSafeFile copies and replaces, also encrypted files", () => { if (OperatingSystem.IsWindows()) EncryptionSafeFileCopiesAndReplaces(); });
        Run("Recorded mode publishes L:HMC_APP_RECORDED", RecordedModePublishesItsVariable);
        RunDurableRecoveryTests();
        RunArchiveContractTests();
        Run("MFCC DTW bounded acoustic matching and held-out synthetic signals", MfccDtwPortable);
        Run("World numeric fidelity survives serialization and planning", WorldNumericFidelity);
        Run("World database dedup respects distance names and replay", WorldDatabaseDedupContract);
        Run("Mission settings page checks global.json and saves only the edits", MissionSettingsStoreContract);
        Run("World text requires printable ASCII without silent conversion", WorldPrintableAsciiContract);
        Run("World dedup preserves distinct text-field tuples", WorldDedupKeepsDistinctTextFields);
        Run("Wizard invalidation revokes downstream reachability", WizardInvalidationRevokesDownstreamReachability);
        Run("Execution diagnostics report identity and paths without reading configuration", ExecutionContextIsReadOnly);
        RunInventoryContracts();
        RunWindows("Verified data migration preserves originals across cancellation and conflicts", VerifiedMigrationPreservesData);
        RunWindows("Legacy Store audio migration is read-only and rejects nested links", LegacyStoreAudioMigration);
        Run("Legacy storage inventory retains backups and ignores unrelated folders", LegacyStorageIsReadOnly);
        if (Environment.GetEnvironmentVariable("RE_QA_SECOND_VOLUME") is { Length: > 0 } secondVolume)
            Run("Real cross-volume replacement, rollback, cache and settings transfer", () => CrossVolumeStorage(secondVolume));
        RunWindows("Sound XML recovery survives termination of the writing process", SoundXmlProcessCrashRecovery);
        RunWindows("Sound donor discovery requires creator-specific installed audio evidence", SoundXmlDonorEvidence);
        RunWindows("Sound integration completes across Store LocalCache and linked packages", SoundXmlStoreLinkedService);
        RunWindows("Committed sound receipt failure retries without rewriting simulator files", SoundXmlReceiptRecovery);
        RunWindows("Sound receipt replay never certifies later external file changes", SoundReceiptDescribesCommittedBytes);
        RunWindows("Sound XML planning batches variants and commits matching layout metadata", SoundXmlPlanAndApply);
        RunWindows("Sound XML discovery pins linked H145 targets and excludes nested links", SoundXmlDiscovery, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        Run("Backups restore the work folder files and refuse paths outside it", BackupRestoreRoundTrip);
        Run("Restore failure rolls back earlier replacements and new files", BackupRestoreRollsBackEveryActivation);
        RunWindows("Restore retains originals and journal when rollback is locked", BackupRestoreRetainsFailedRecovery, "Requires Windows locked-file replacement semantics; runs in Windows CI.");
        Run("Restore rejects duplicate entries and simulator restart", BackupRestoreRejectsDuplicatesAndSimulatorRestart);
        Run("Sound XML merge adds missing creator entries without rewriting existing content", SoundXmlMergePreservesExisting);
        RunWindows("Sound XML transaction restores layouts and resumes locked-file recovery", SoundXmlRecovery);
        RunWindows("Settings relocation preserves originals, rejects collisions and survives restart", SettingsRelocation);
        RunWindows("Installer sessions and logs use explicit app data, never Community", InstallerSessionsUseApplicationData);
        Run("Mission cache rejects linked app storage without writing outside", MissionCacheRejectsLinkedStorage);
        Run("Backup failure preserves the installed file and existing recovery data", BackupFailurePreservesOriginal);
        Run("Stable replacement copies verified snapshots and preserves rollback data", StableReplacementUsesCopies);
        Run("Simulator autostart preserves other add-ons and original backups", AutostartRoundtrip);
        Run("EXE.xml launch lists with another letter case or without a type are accepted; another root is named and left unchanged", AutostartAcceptsLaunchListVariants);
        RunWindows("Simulator autostart edits an EFS-encrypted EXE.xml in place", AutostartEditsEncryptedExeXml, "Requires Windows EFS; runs in Windows CI.");
        Run("Simulator autostart rejects malformed XML, DTDs, conflicts and links", AutostartRejectsDamagedAndLinkedFiles);
        Run("Simulator autostart repairs duplicate and old companion entries", AutostartRepairsDuplicateAndOldEntries);
        Run("Sound mappings are generated from sound.xml for installed recordings only", SoundMappingFromSoundXml);
        Run("An empty or malformed SoundMappings.xml is set aside and written again, a valid one is never replaced (issue 104)", SoundMappingEmptyOrMalformedIsRepaired);
        Run("Installer package scopes keep voice packs apart from the mission packages", PackageScopesSeparateVoicesFromMission);
        Run("Recorded voices installation stays open while a voice pack is missing", VoicesInstallDoesNotExitBecauseTheMissionIsComplete);
        Run("Store-protected package files are not counted as damage", StoreProtectedFilesAreNotDamage);
        Run("Screen language patch replaces only the fields named by the manifest", MissionTextPatchReplacesOnlyNamedFields);
        Run("Screen language patch refuses placeholder, length and modal glyph violations", MissionTextPatchRefusesUnsafeTranslations);
        Run("Shipped screen language files (IT, DE, FR) parse and share the same keys", MissionTextShippedLanguagesAreComplete);
        Run("Screen language coverage gate reports gaps and the data kind patches every path", MissionTextCoverageGateAndDataKind);
        Run("Screen language files update from the mission repository, verified and independent of the program", MissionTextLanguageFilesUpdateFromTheMissionRepository);
        Run("Update index lists voice packs and the Basepack, and the pack check reads them without the API", UpdateIndexListsVoicePacksAndBasepackAndPackCheckUsesIt);
        Run("Language copies sit in the mission folder, follow its updates, report locked files and are removed one by one", MissionTextServiceKeepsCopiesBesideTheScript);
        Run("Earlier copies in their own folder move beside the script", MissionTextServiceMovesEarlierCopies);
        Run("Mission copy refresh repairs legacy ligatures once and preserves compatible copies", MissionCopyLegacyIndexerFolding);
        Run("Mission copy recovery preserves clone and state across interrupted writes", MissionCopyRecoveryBoundaries);
        RunWindows("Mission copy recovery preserves locked clone state", MissionCopyRecoveryLockedState, "Requires Windows locked-file replacement semantics; runs in Windows CI.");
        RunWindows("Mission copy recovery preserves linked Community ownership", MissionCopyRecoveryLinkedCommunity, "Requires Windows reparse-point inspection; runs in Windows CI.");
        Run("Mission copy recovery survives process death and preserves conflicts", MissionCopyRecoveryProcessDeath);
        Run("The setup summary promises only what is installed and offers the optional packages", SetupSummaryPromisesOnlyWhatIsInstalled);
        RunWindows("Audio storage preflight preserves existing user files", StoragePreflightPreservesFiles);
        RunWindows("Audio storage rejects MSFS, protected and aliased paths", StorageRejectsUnsafeLocations);
        RunWindows("Audio storage reports and rejects links before downloads", StorageRejectsLinksWithPreciseDiagnostics);
        Run("Setup updates select the exact asset and explain missing stable releases", SetupReleaseSelectionAndMissingRelease);
        Run("Windows setup owns only exact program files and never launches or removes user data", SetupOwnsOnlyProgramFiles);
        Run("World data preserves upstream coordinate and waypoint rules", WorldCoordinates);
        Run("Custom hospitals carry the optional ambulance and old entries mean no", HospitalAmbulanceFields);
        Run("A saved custom hospital keeps its ambulance after a reload", HospitalAmbulanceSurvivesSaveAndReload);
        Run("World local entries validate, edit, remove and retain backups", WorldLocalEditing);
        Run("World sync verifies manifests, local precedence, cache and counters", WorldVerifiedSync);
        Run("Extraction checks actual entry bytes, total output, count and cancellation", ArchiveActualOutputBudgets);
        RunWindows("Archive disk planning uses expanded staging, backup and destination volume budgets", ArchiveExpandedDiskPreflight);
        RunWindows("All archives finish staging before the first package merge", ArchiveStagesBeforeAnyMerge);
        RunWindows("Combined package/cumulative preflight sums expanded requirements on each volume", CombinedArchiveAndCumulativeBudget);
        Run("Correct-hash malformed world deltas preserve good cache and offline fallback", WorldPublishedShapeValidation);
        Run("Malformed manifest fields use clear failure or last-good fallback", WorldMalformedManifestFallback);
        Run("World sync rejects manifest traversal and cancellation", WorldSourceGuards);
        Run("World database preview apply restore preserves unrelated files", WorldDatabaseRoundtrip);
        Run("World database rejects stale plans and external changes", WorldDatabaseConflicts);
        Run("World database partial failure rolls back touched files", WorldDatabaseRollback);
        Run("World data rejects linked paths", WorldLinkGuard);
        Run("World data accepts the Store LocalState redirect of the simulator work folder", WorldStoreRedirectIsAccepted);
        Run("World database cancellation restores committed files", WorldDatabaseCancellation);
        Run("World database removal rules and backup integrity are enforced", WorldRemovalAndBackup);
        Run("Wizard starts at disclaimer", WizardStartsAtDisclaimer);
        Run("Wizard blocks future navigation", WizardBlocksFutureNavigation);
        Run("Wizard transitions through every step", WizardTransitionsThroughEveryStep);
        Run("Wizard reads Community before archive collection", WizardReadsCommunityBeforeArchives);
        Run("Wizard Andrew update mode uses the dedicated route", WizardAndrewUpdateUsesDedicatedRoute);
        Run("Companion routes exclude repeated onboarding and preserve step guards", CompanionRoutesExcludeOnboarding);
        Run("Installation review reflects merge stable cumulative and metadata scope", InstallationReviewMatchesPlan);
        Run("Full installation initial scan does not require archives", FullInstallationInitialScanDoesNotRequireArchives);
        Run("Wizard allows navigation to reached steps", WizardAllowsReachedStepNavigation);
        RunLocalizationContracts();
        Run("Diagnostic logs are bounded RAM only and remove terminal controls", MemoryLogsAreBoundedAndNeverCreateFiles);
        Run("Diagnostic detail failures cannot interrupt operations", DiagnosticDetailsCannotInterruptOperations);
        Run("Diagnostic details are bounded before serialization", DiagnosticDetailsAreBoundedBeforeSerialization);
        Run("Localization switches culture at runtime", LocalizationSwitchesCultureAtRuntime);
        Run("Package scanner detects valid and missing packages", PackageScannerDetectsPackages);
        Run("Community inventory detects packages before archive selection", CommunityInventoryDetectsInstalledPackages);
        Run("Community inventory uses the files the mission checks", CommunityInventoryUsesTheFilesTheMissionChecks);
        Run("Downloaded archives of missing packages are found, others are left alone", DownloadedArchivesAreFoundByName);
        Run("Community inventory recognizes real package roots from diagnostics", CommunityInventoryRecognizesDiagnosticRoots);
        Run("Community inventory uses layout evidence for renamed packages", CommunityInventoryUsesLayoutEvidence);
        Run("Community inventory remains distinct from archive availability", CommunityInventoryRemainsDistinctFromArchives);
        Run("Mission pack sound overlays do not make the DE/IT vehicle packs incomplete", MissionPackSoundOverlaysAreNotVehiclePacks);
        RunWindows("Offshore is excluded from the catalog while existing files are preserved", OffshoreRemovedWithoutDeletion);
        Run("Package catalog matches original filenames and requirement levels", PackageCatalogMatchesOriginalFiles);
        Run("Package scanner accepts archives from different folders", PackageScannerAcceptsDifferentFolders);
        Run("Package scanner accepts safe overlay archives", PackageScannerAcceptsOverlayArchives);
        Run("Package scanner resolves deeply nested Community roots", PackageScannerResolvesNestedCommunityRoot);
        Run("Package scanner rejects path traversal", PackageScannerRejectsTraversal);
        Run("Package scanner accepts highly compressible MSFS textures", PackageScannerAcceptsCompressedTextures);
        Run("H145 detection reports Action Pack presence", H145DetectionReportsActionPack);
        RunWindows("H145 build 500 refreshes only aircraft layouts without network", H145CurrentBuildOnlyRefreshesScopedLayouts);
        RunWindows("H145 patches only installed Base and Action packages", H145PatchRespectsActionPackPresence);
        RunWindows("H145 invalid patches restore content and layout absence", H145InvalidPatchRollsBack);
        RunWindows("H145 rejects unexpected package roots and download hosts", H145RejectsUnexpectedRootsAndRedirects);
        RunWindows("H145 cancelled maintenance restores layout and manifest metadata", H145CancelledLayoutRefreshRestoresMetadata);
        Run("Andrew updater detects cumulative and stable inputs", AndrewUpdaterDetectsInputKinds);
        Run("Andrew title release versions match upstream ordering", AndrewTitleReleaseVersions);
        Run("Andrew inspector accepts current upstream mission identity and title", AndrewTitleInspection);
        Run("Mission update metadata preserves upstream revision and release notes", MissionUpdateMetadata);
        Run("Mission download verifies digest identity revision and length", MissionDownloadValidation);
        Run("Mission download bounds stalled headers and reads but permits slow progress", MissionDownloadWaits);
        Run("Update index reads only valid parts of the published manifest", UpdateIndexParsing);
        Run("Update index answers mission and script checks without the GitHub API", UpdateIndexAnswersWithoutTheApi);
        Run("An update index without notes reads the release text and never fails the check", UpdateIndexWithoutNotesReadsTheReleaseText);
        Run("A translated voice pack update brings the English base pack it needs, installed first (issue 103)", PackUpdatePlanAddsTheEnglishPrerequisite);
        Run("Update index missing or invalid falls back to the GitHub API", UpdateIndexFallsBackToTheApi);
        Run("Update cache serves recent answers and a manual check asks again", UpdateCacheServesRecentAnswersUnlessForced);
        Run("Script versions compare as numbers and an older one is never an update", UpdateVersionsNeverRollBack);
        Run("Test runs never reach the real GitHub and a refusal served from cache is reported", UpdateNetworkIsOffInTestRuns);
        Run("Work folder discovery covers Store and Steam layouts and reports what it refused", WorkFolderDiscoveryLayouts);
        Run("Startup verification remembers files already proven instead of hashing the packages at every launch", VerifiedFileCacheSkipsUnchangedFiles);
        Run("Mission download rejects redirects before contacting unknown hosts", MissionRedirectGuard);
        Run("Mission download survives a GitHub gateway failure with retries, API and main fallbacks", MissionDownloadSurvivesGatewayFailure);
    Run("Pack check survives a GitHub gateway failure through the repository file", PackSurvivesGatewayFailure);
        Run("Mission check has no fallback source after an HTTP failure", MissionFallback);
        Run("GitHub API answers are cached by ETag and survive the rate limit", ETagCache);
        Run("train.json is checked, installed with a backup and verified before it replaces the local copy", TrainScriptCheckAndInstall);
        Run("train.json shows the version written inside the script, never the git hash", TrainScriptShowsTheVersionWrittenInsideIt);
        RunWindows("train.json backup works when the local copy is NTFS-encrypted (issue 66 C02)", TrainScriptBackupOfAnEncryptedFile, "Requires Windows EFS; runs in Windows CI.");
        Run("The update backup folder offers a newer build silently and verifies the file", LocalFolderUpdateSource);
        Run("Mission downloads preserve existing files and respect cancellation", MissionDownloadOwnership);
        RunWindows("Mission cache stays outside Community and preserves unknown files", MissionCacheOwnership);
        Run("Store LocalCache link does not block the mission download", StoreLocalCacheLinkIsTolerated);
        RunWindows("Indexing and the download cache work behind the Store LocalCache junction", StoreCommunityBehindLocalCache, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        Run("A pack committed but not released is read from the repository", PackFallsBackToRepositoryFile);
        Run("Oversized pack responses are rejected before buffering", PackRejectsOversizedBeforeBuffering);
        Run("Pack version checks validate the complete XML document", PackRequiresCompleteXml);
        Run("Pack release downloads match their channel, asset, size and digest", PackReleaseIdentityAndSize);
        Run("Pack redirects permit release CDN only and bound redirect loops", PackRedirectsStayBounded);
        Run("Pack cancellation interrupts a stalled streamed response body", PackBodyCancellation);
        Run("Andrew updater accepts a renamed cumulative JSON", AndrewUpdaterAcceptsRenamedCumulativeJson);
        Run("Andrew updater selects the newest cumulative JSON", AndrewUpdaterSelectsNewestCumulativeJson);
        RunWindows("Andrew cumulative update requires the primary package", AndrewCumulativeUpdateRequiresPrimaryPackage);
        RunWindows("Andrew cumulative update prevents a downgrade", AndrewCumulativeUpdatePreventsDowngrade);
        RunWindows("Andrew cumulative updater replaces only everywhere_all.json", AndrewCumulativeUpdateReplacesJson);
        RunWindows("Full installation applies the newest JSON after the primary package", FullInstallationAppliesJsonAfterPrimaryPackage);
        RunWindows("Full installation applies only a cumulative JSON to an installed primary package", FullInstallationAppliesOnlyCumulativeJson);
        RunWindows("Andrew stable updater replaces the complete package", AndrewStableUpdateReplacesPackage);
        Run("Installation flow exits when required packages are already installed", InstallationFlowExitsWhenRequiredPackagesAreInstalled);
        RunWindows("Transactional installer installs a valid package", TransactionalInstallerInstallsPackage);
        RunWindows("Installer preserves unrelated Community folders", InstallerPreservesUnrelatedCommunityFolders);
        Run("Shared object merges preserve canonical and unknown installed data", SharedPackageProtectionPreservesKnownAndUnknownContent);
        Run("Packs other than HEMS Objects never write the shared std-objects root", OtherPacksNeverWriteTheSharedObjects);
        RunWindows("Shared package links support Store and explicit roots but reject nested and retargeted paths", SharedPackageSupportedLinks, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker resolves bounded junction and symbolic-link roots", LinkerRootResolution, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker rejects cycles long chains and unsafe targets", LinkerRejectedChains, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker transactions retain physical identity through recovery", LinkerTransactionRecovery, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker linked write consumers update and restore real fixture files", LinkerWriteConsumers, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker retargeted map world and custom-script operations preserve both destinations", LinkerRetargetConsumers, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        RunWindows("Addons Linker hybrid inventory preserves logical identity and deduplicates aliases", LinkerHybridInventory, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        Run("Body reads end on a service deadline and keep caller cancellation (issues 132-134)", ResponseBodyDeadlines);
        Run("train.json is streamed with a hard size limit (issue 135)", TrainDownloadIsBoundedAndStreamed);
        RunWindows("Every service ends on a stalled body (issues 132-134)", EveryServiceEndsOnAStalledBody);
        Run("Malformed update-index schema versions are unavailable (issue 136)", MalformedSchemaVersionsAreUnavailable);
        Run("Invalid language files are isolated (issue 137)", InvalidLanguageFilesAreIsolated);
        Run("Null version records are unknown (issue 138)", NullVersionRecordsAreUnknown);
        Run("Retitle changes only the root identity (issue 139)", RetitleChangesOnlyTheRootIdentity);
        RunWindows("A failed session leaves no receipt that poisons a retry (issue 140)", FailedSessionReceiptsDoNotPoisonARetry);
        RunWindows("A warmed cache does not certify an unreadable file (issue 141)", WarmedCacheDoesNotCertifyAnUnreadableFile);
        Run("Structurally invalid integrity JSON is discarded (issue 142)", StructurallyInvalidIntegrityJsonIsDiscarded);
        Run("A mapping without LocalVar is repaired (issue 143)", MappingWithoutLocalVarIsRepaired);
        RunWindows("The mapping generator refuses links inside the package (issue 144)", MappingGeneratorRefusesLinksInsideThePackage);
        RunWindows("Regular installation cannot overwrite H145 core folders", RegularInstallCannotOverwriteH145Core);
        RunWindows("Transactional installer rolls back after post-processing failure", TransactionalInstallerRollsBack);
        Run("Built-in layout generator creates a complete verified layout", BuiltInLayoutGeneratorCreatesVerifiedLayout);
        Run("Native mission index matches HPG hierarchy and merges package folders", NativeIndexStructure);
        Run("Native mission index preserves Unicode for legacy Base64 consumers", NativeIndexUnicode);
        Run("Native mission index rejects invalid JSON without replacing prior output", NativeIndexFailureAtomicity);
        Run("Native mission index cancellation preserves prior output and removes partials", NativeIndexCancellation);
        RunWindows("Native mission index reads linked packages through their target", NativeIndexLinks, "Requires Windows reparse-point inspection and filesystem semantics; runs in Windows CI.");
        Run("Native mission index never executes or requires the legacy script", NativeIndexDoesNotExecuteScript);
        Run("Layout validation rejects stale content", LayoutValidationRejectsStaleContent);
        RunWindows("Installation refreshes scoped layouts and preserves unrelated add-ons", InstallationRegeneratesScopedLayoutsWithoutNetwork);
        Run("GitHub updater selects the matching newer executable", GitHubUpdaterSelectsMatchingNewerExecutable);
        Run("Release bodies remain bound to exact app and mission targets", ReleaseBodiesFollowTheirTarget);
        Run("GitHub updater ignores the installed release", GitHubUpdaterIgnoresInstalledRelease);
        Run("GitHub updater verifies the downloaded executable digest", GitHubUpdaterVerifiesDownloadedDigest);
        Run("GitHub updater rejects corrupt downloads without replacing existing files", GitHubUpdaterRejectsWrongDigest);
        RunR2TestUpdateContracts();
        Run("Update cache cleanup does not follow junctions", UpdateCacheCannotFollowJunctions);
        Run("Update cache cleanup preserves unknown files", () => UpdateCachePreservesUnknownAndActiveFiles(false));
        RunWindows("Update cache cleanup preserves unknown and active files", () => UpdateCachePreservesUnknownAndActiveFiles(true), "Requires Windows locked-file deletion semantics; runs in Windows CI.");
        RunInstallerAuditTests();

        Run("Recorded and synthetic modes stay separate", CompanionAudioModesStaySeparate);
        Run("Companion settings preserve paths and mode", CompanionSettingsPersist);
        Run("Companion startup chooses audio or installation from installed required packages", CompanionStartupUsesInstalledInventory);
        Run("Companion UI has valid translation keys and PNG controls", CompanionUiHasValidResources);
        Run("Companion and installer share one control theme", CompanionUsesOneControlTheme);
        Run("Contextual audio/settings details stay inside the shell", CompanionDetailsStayInShell);
        Run("Simulator connection controls use a reserved shell row and compact buttons", CompanionConnectionControlsStayVisible);
        Run("Recorded library controls remain separate from synthetic imports", RecordedLibraryControlsAreSeparate);
        Run("Companion assembly embeds the complete runtime payload", CompanionAssemblyEmbedsRuntime);
        Run("Bundled SimConnect is the pinned native x64 redistributable", BundledSimConnectIsThePinnedX64Redistributable);
        Run("Debug cleanup preserves user files and verifies its backup", DebugCleanupPreservesUserFiles);
        Run("Work folder cleanup kinds name only their own files", WorkCleanupKindsAreSeparate);
        Run("Backups are consolidated in one folder", BackupsAreConsolidatedInOneFolder);
        Run("Incomplete package never satisfies the wizard", IncompletePackageNeverSatisfiesTheWizard);
        RunWindows("Map fix replaces only the OSM tile sources", MapTilePatchReplacesOnlyTheTileSources);
        RunMapRepairContracts();
        RunBasepackPlacementContracts();
        Run("Mission sound check counts files against the mappings", MissionSoundCheckCountsFilesAgainstTheMappings);
        RunBasepackSoundTests();
        return ReportTestResults();
    }

    private static int ReportTestResults()
    {
        if (!TestRun.HasSelection()) return 2;
        TestRun.ReportTimings();
        Console.WriteLine();
        if (Failures.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"All {_passedTests} tests passed.");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"{Failures.Count} test(s) failed:");
        foreach (var failure in Failures)
        {
            Console.WriteLine($" - {failure}");
        }
        Console.ResetColor();
        return 1;
    }

    private static void Run(string name, Action test)
    {
        if (!TestRun.Matches(name)) return;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var passed = false;
        var skipped = false;
        try
        {
            test();
            _passedTests++;
            passed = true;
        }
        catch (TestRun.UnavailableException exception)
        {
            skipped = true;
            TestRun.Skip(name, exception.Message);
        }
        catch (Exception exception)
        {
            Failures.Add($"{name}: {exception}");
        }
        finally { if (!skipped) TestRun.Record(name, timer, passed); }
    }

    // The product's drive-letter storage and NTFS contracts stay unchanged.
    // Linux contributors run portable cases locally; Windows CI runs these cases.
    private static void RunWindows(string name, Action test, string reason = "Requires the Windows drive-letter storage contract; runs in Windows CI.")
    {
        if (!TestRun.Matches(name)) return;
        if (!OperatingSystem.IsWindows()) { TestRun.Skip(name, reason); return; }
        Run(name, test);
    }

    private static void RunInventoryContracts()
    {
        Run("Full package inventory detects missing files and same-size corruption", FullPackageInventoryDetectsDamage);
        Run("Accepted different versions warn without blocking or downgrading", AcceptedPackageVersionsHaveVisibleWarningState);
        Run("A newer or different package version is never reported as damage", NewerPackageVersionIsNotDamage);
        Run("A newer version that only adds and renames files is not a deletion", NewerVersionThatOnlyAddsAndRenamesIsNotADeletion);
        Run("A moved or missing SoundMappings.xml is never a version warning", MovedOrMissingSoundMappingsIsNeverAWarning);
        Run("Historical file timestamps never infer outdated packages", HistoricalTimestampsDoNotInferOutdated);
        Run("State-transition matrix verifies exact current, older, and different versions", StateTransitionMatrixVerification);
        Run("Shared overlay roots do not create false package update warnings", SharedOverlayDoesNotCreateFalseWarning);
        Run("Receipts persist and recover verified archive SHA-256 and version", ReceiptsPersistArchiveHashAndVersion);
        Run("PackageFileHashCache avoids recomputing hashes unless size or timestamp changes", HashCacheInvalidatesOnModification);
        Run("Package catalog schema and parser roundtrip", PackageCatalogSchemaAndParserTests);
        Run("Package catalog rejects size exceeded and malformed payloads", PackageCatalogRejectsSizeExceededAndMalformed);
        Run("Package catalog enforces endpoint security boundary", PackageCatalogAuthenticityAndSecurityBoundary);
        Run("Package catalog preserves verified cache on offline or error", () => PackageCatalogOfflineAndPreservationTestsAsync().GetAwaiter().GetResult());
        Run("Package catalog rejects stale replay and accepts valid updates", () => PackageCatalogStaleRejectionAndSuccessfulUpdateAsync().GetAwaiter().GetResult());
        Run("Package catalog resolves variant currentness and supplemental variants", PackageCatalogVariantResolutionAndInspectionTests);
        Run("A downloaded archive is an update only when newer than the installed pack", ArchiveJudgmentOfInstalledPackage);
        Run("A missing mission file, an empty file or a mostly missing package is damage", MissingMissionFileOrEmptyFileIsDamage);
        Run("A package with none of its files on disk is not installed, not damaged", PackWithNoFileOnDiskIsNotInstalledNotDamaged);
        Run("The install receipt catches corruption of versions no inventory knows", InstalledReceiptCatchesCorruptionOfUnknownVersions);
        Run("Staged verification checks every archive file whatever the version", StagedVerificationChecksEveryArchiveFileWhateverTheVersion);
    }

    private static void RunLocalizationContracts()
    {
        Run("Localization files have complete matching keys", LocalizationFilesHaveMatchingKeys);
        Run("Localization placeholders match English", LocalizationPlaceholdersMatchEnglish);
        Run("Localization files contain no duplicate keys", LocalizationFilesHaveNoDuplicateKeys);
        Run("Texts that tell the user to press a button name that button exactly, in every language", LocalizationTextsNameTheirButtons);
    }

    private static void InstallationReviewMatchesPlan()
    {
        var community = Path.Combine(Path.GetTempPath(), "review-only-community");
        var definition = new PackageDefinition("fixture", "Fixture package", true, 1, ".*",
            new HashSet<SimulatorType> { SimulatorType.Msfs2024 }, string.Empty);
        var found = new PackageScanResult(definition, PackageState.Found, "fixture.zip",
            [new DetectedPackageRoot("wrapper/root", "actual-package")], null);
        var installed = new AndrewPackageInfo(true, Path.Combine(community, "primary"), true,
            Path.Combine(community, "primary", "missions", "everywhere_all.json"));
        var cumulative = new AndrewUpdateInspection(AndrewUpdateKind.Cumulative, "input.json", null, null,
            new AndrewUpdateVersion("0.99", "1.3", "BETA"));
        var rows = InstallationReview.Build(community, [found], cumulative, installed, false);
        Equal(3, rows.Count);
        Equal(ReviewOperation.Merge, rows[0].Operation);
        Equal(Path.Combine(community, "actual-package"), rows[0].Destination);
        Equal(ReviewOperation.Cumulative, rows[1].Operation);
        Equal(installed.CumulativeTargetPath, rows[1].Destination);
        Equal(ReviewOperation.Metadata, rows[2].Operation);
        var stable = cumulative with { Kind = AndrewUpdateKind.Stable };
        var stableRows = InstallationReview.Build(community, [found], stable, installed, true);
        Equal(2, stableRows.Count);
        Equal(ReviewOperation.Replace, stableRows[0].Operation);
        Equal(installed.PackagePath, stableRows[0].Destination);
        Equal(0, InstallationReview.Build(community, [found with { State = PackageState.Installed }], null, installed, false).Count);
        var fresh = InstallationReview.Build(community, [], cumulative, null, false);
        True(fresh[0].Destination.EndsWith(Path.Combine("hpgmission", "RANDOM AND EVERYWHERE", "everywhere_all.json"), StringComparison.Ordinal),
            "Fresh primary package uses the wrong cumulative target");
    }

    private static void CompanionRoutesExcludeOnboarding()
    {
        foreach (var mode in new[] { InstallerMode.FullInstallation, InstallerMode.AndrewUpdateOnly })
        {
            var state = new WizardState();
            state.SetMode(mode);
            state.BeginCompanionWorkflow();
            Equal(WizardStep.ZipFolder, state.CurrentStep);
            Equal(1, state.GetDisplayNumber(WizardStep.ZipFolder));
            False(state.MoveBack(), "Files must be the first embedded step.");
            foreach (var excluded in new[] { WizardStep.Disclaimer, WizardStep.Language, WizardStep.Simulator })
                False(state.NavigateTo(excluded), "Repeated onboarding is reachable from the companion.");
            False(state.NavigateTo(WizardStep.Installation), "Installation must not bypass input review.");
            // The package check is part of the files page in the embedded workflow.
            var expected = new[] { WizardStep.ZipFolder, WizardStep.Installation, WizardStep.Completed };
            Equal(string.Join(',', expected), string.Join(',', state.Route));
            foreach (var step in expected.Skip(1))
            {
                True(state.MoveNext(), "Embedded route cannot advance.");
                Equal(step, state.CurrentStep);
            }
            False(state.MoveNext(), "Embedded route advanced beyond completion.");
            True(state.NavigateTo(WizardStep.ZipFolder), "Previously visited files step should remain reachable.");
            False(state.MoveBack(), "Returning to files exposed onboarding.");
        }
    }

    private static void WizardStartsAtDisclaimer()
    {
        var state = new WizardState();
        Equal(WizardStep.Disclaimer, state.CurrentStep);
        False(state.CanMoveBack, "Back must be disabled on the first step.");
        True(state.CanMoveNext, "Next must be enabled on the first step.");
    }

    private static void WizardBlocksFutureNavigation()
    {
        var state = new WizardState();
        False(state.CanNavigateTo(WizardStep.Language), "Unreached future step should be locked.");
        False(state.NavigateTo(WizardStep.Completed), "Direct jump to Completed must fail.");
        Equal(WizardStep.Disclaimer, state.CurrentStep);
    }

    private static void WizardTransitionsThroughEveryStep()
    {
        var state = new WizardState();
        foreach (var expected in state.Route.Skip(1))
        {
            True(state.MoveNext(), $"MoveNext failed before step {expected}.");
            Equal(expected, state.CurrentStep);
        }

        False(state.MoveNext(), "MoveNext must fail after Completed.");
        False(state.CanMoveNext, "CanMoveNext must be false after Completed.");
    }

    private static void WizardReadsCommunityBeforeArchives()
    {
        var state = new WizardState();
        var route = state.Route.ToArray();
        var simulator = Array.IndexOf(route, WizardStep.Simulator);
        var archives = Array.IndexOf(route, WizardStep.ZipFolder);
        True(
            simulator >= 0 && archives >= 0 && simulator < archives,
            "Simulator and Community selection must occur before archive collection.");
    }

    private static void WizardAllowsReachedStepNavigation()
    {
        var state = new WizardState();
        state.MoveNext();
        state.MoveNext();
        Equal(WizardStep.Simulator, state.CurrentStep);
        True(state.NavigateTo(WizardStep.Language), "Reached earlier step should be selectable.");
        Equal(WizardStep.Language, state.CurrentStep);
        True(state.CanNavigateTo(WizardStep.Simulator), "Previously reached step should remain selectable.");
        False(state.CanNavigateTo(WizardStep.ZipFolder), "Unreached future step should remain locked.");
    }

    private static void WizardAndrewUpdateUsesDedicatedRoute()
    {
        var state = new WizardState();
        True(state.SetMode(InstallerMode.AndrewUpdateOnly), "Andrew update mode should be selectable on the disclaimer step.");
        var expected = new[]
        {
            WizardStep.Disclaimer,
            WizardStep.Language,
            WizardStep.Simulator,
            WizardStep.ZipFolder,
            WizardStep.Installation,
            WizardStep.Completed
        };
        Equal(string.Join(',', expected), string.Join(',', state.Route));
        False(state.CanNavigateTo(WizardStep.PackageCheck), "Package check must not be part of the Andrew update route.");
    }

    private static void LocalizationFilesHaveMatchingKeys()
    {
        var files = LoadLocalizationDocuments();
        var expected = files["en-US"].RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (culture, document) in files)
        {
            var actual = document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
            var missing = expected.Except(actual).Order().ToArray();
            var extra = actual.Except(expected).Order().ToArray();
            True(missing.Length == 0, $"{culture} missing keys: {string.Join(", ", missing)}");
            True(extra.Length == 0, $"{culture} extra keys: {string.Join(", ", extra)}");
        }
    }

    private static void LocalizationPlaceholdersMatchEnglish()
    {
        var files = LoadLocalizationDocuments();
        var expected = ReadValues(files["en-US"]);
        foreach (var (culture, document) in files.Where(item => item.Key != "en-US"))
        {
            var actual = ReadValues(document);
            foreach (var key in expected.Keys)
            {
                var expectedPlaceholders = PlaceholderRegex().Matches(expected[key]).Select(match => match.Value).ToHashSet();
                var actualPlaceholders = PlaceholderRegex().Matches(actual[key]).Select(match => match.Value).ToHashSet();
                True(expectedPlaceholders.SetEquals(actualPlaceholders), $"{culture}:{key} placeholder mismatch.");
            }
        }
    }

    private static void LocalizationFilesHaveNoDuplicateKeys()
    {
        foreach (var (culture, document) in LoadLocalizationDocuments())
        {
            var duplicates = document.RootElement.EnumerateObject()
                .GroupBy(property => property.Name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToArray();
            True(duplicates.Length == 0, $"{culture} duplicate keys: {string.Join(", ", duplicates)}");
        }
    }

    /// <summary>
    /// A hint such as "Databases change only when you press Apply" must use the label of a button that exists. Each pair is a text and the label key
    /// of the button it points to; the label of the same language must appear in the text (issue 88, C03).
    /// </summary>
    private static void LocalizationTextsNameTheirButtons()
    {
        (string Text, string Button)[] references =
        [
            ("C.World.RemoveConfirm", "C.World.Apply"), ("C.World.NoWorkFolder", "Action.Browse"), ("C.World.Saved", "C.World.SaveUpdate"),
            ("C.Tools.WorkFolderEmpty", "Action.Browse"), ("C.Community.NotFound", "Action.Browse"), ("ZipFolder.Hint", "Action.Browse"),
            ("C.Upd.AutoCheckHint", "C.Upd.Recheck"), ("C.Upd.DropHint", "C.Upd.Recheck"), ("C.Rec.NoPacks", "C.Rec.Generate"),
            ("C.Tab.PiperInfo", "Action.Download"), ("C.Variants.Info", "C.Variants.Load"), ("C.Variants.Info", "C.Variants.Save"),
            ("C.Audio.RecordedEditHint", "C.Audio.Save"),
        ];
        foreach (var (culture, document) in LoadLocalizationDocuments())
        {
            var root = document.RootElement;
            foreach (var (text, button) in references)
            {
                if (!root.TryGetProperty(text, out var message) || !root.TryGetProperty(button, out var label)) throw new InvalidOperationException($"{culture}: {text} or {button} is missing");
                True(message.GetString()!.Contains(label.GetString()!, StringComparison.OrdinalIgnoreCase), $"{culture}: {text} does not name the button \"{label.GetString()}\"");
            }
        }
    }

    private static void LocalizationSwitchesCultureAtRuntime()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Localization");
        var service = new JsonLocalizationService(culture => File.OpenRead(Path.Combine(directory, $"{culture}.json")));
        var eventCount = 0;
        service.CultureChanged += (_, _) => eventCount++;

        Equal("Ready to begin", service.GetText("Status.Ready"));
        service.SetCulture("it-IT");
        Equal("it-IT", service.CurrentCulture);
        Equal("Pronto per iniziare", service.GetText("Status.Ready"));
        Equal(1, eventCount);
    }

    private static void PackageScannerDetectsPackages()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            CreateZip(Path.Combine(root, "Pack vehicles FR v2_test.zip"), CatalogArchiveFixture("FR_VEHICLES"));
            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync(Directory.EnumerateFiles(root, "*.zip").ToArray(), SimulatorType.Msfs2020, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            Equal(PackageState.Found, results.Single(result => result.Definition.Id == "FR_VEHICLES").State);
            Equal(PackageState.RequiredMissing, results.Single(result => result.Definition.Id == "ANDREW_MISSION_PACK").State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CommunityInventoryDetectsInstalledPackages()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var french = Directory.CreateDirectory(Path.Combine(community, "br-mission-dynamicobjectsample")).FullName;
            File.WriteAllText(Path.Combine(french, "manifest.json"), "{\"title\":\"French emergency vehicles\"}");
            File.WriteAllText(Path.Combine(french, "layout.json"), "{}");
            AddMarker(french, "hpg-fr-crash-vtt-down");
            var west = Directory.CreateDirectory(Path.Combine(community, "30west-hems-objects")).FullName;
            File.WriteAllText(Path.Combine(west, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(west, "layout.json"), "{}");
            AddMarker(west, "30West_Deer");
            AddMarker(west, "30West_Organcooler");
            var andrew = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack")).FullName;
            File.WriteAllText(Path.Combine(andrew, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(andrew, "layout.json"), "{}");
            var pony = Directory.CreateDirectory(Path.Combine(community, "68ponygt-actionpack-hems-construction")).FullName;
            File.WriteAllText(Path.Combine(pony, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(pony, "layout.json"), "{}");
            AddMarker(pony, "68ponyGT_Bulldozer_FD14E_LP");
            var unrelated = Directory.CreateDirectory(Path.Combine(community, "unrelated-user-package")).FullName;
            File.WriteAllText(Path.Combine(unrelated, "manifest.json"), "{\"title\":\"Keep me\"}");
            File.WriteAllText(Path.Combine(unrelated, "layout.json"), "{}");

            // This test is about detection by marker/folder; file-by-file inventories are covered by their own tests.
            using var engine = new InstallerEngine { FileInventories = new PackageFileInventory([]) };
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020);

            foreach (var id in new[] { "FR_VEHICLES", "30WEST_HEMS", "ANDREW_MISSION_PACK", "H145_HEMS_OBJECTS" })
                Equal(PackageState.Installed, inventory.Single(result => result.Definition.Id == id).State);
            // The same fixture against the real inventories is only a handful of files out of thousands: not installed.
            using var strict = new InstallerEngine();
            var strictInventory = strict.InspectCommunityPackages(community, SimulatorType.Msfs2020);
            foreach (var id in new[] { "30WEST_HEMS", "FR_VEHICLES", "ANDREW_MISSION_PACK" })
                Equal(PackageState.Incomplete, strictInventory.Single(result => result.Definition.Id == id).State);
            True(
                inventory.Where(result => result.Definition.Required).All(result => result.RequirementSatisfied),
                "Detected required Community packages must satisfy the pre-drop requirement check.");
            True(Directory.Exists(unrelated), "Community inventory must not modify unrelated folders.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AddMarker(string package, string aircraft)
    {
        var folder = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", aircraft)).FullName;
        File.WriteAllText(Path.Combine(folder, "aircraft.cfg"), "[VERSION]");
    }

    // The mission checks /VFS/Simobjects/Airplanes/30West_Deer/aircraft.cfg: the 2024 patch folder and the effects folder do not make HEMS-Objects installed.
    private static void CommunityInventoryUsesTheFilesTheMissionChecks()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            foreach (var folder in new[] { "30west-hems-objects-2024", "30west-smoke" })
            {
                var package = Directory.CreateDirectory(Path.Combine(community, folder)).FullName;
                File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(package, "layout.json"), "{\"content\":[{\"path\":\"SimObjects/Airplanes/30West_Deer/aircraft.cfg\"}]}");
            }
            AddMarker(Path.Combine(community, "30west-smoke"), "smoke");

            using var engine = new InstallerEngine { FileInventories = new PackageFileInventory([]) };
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2024);
            Equal(PackageState.RequiredMissing, inventory.Single(result => result.Definition.Id == "30WEST_HEMS").State);
            Equal(PackageState.Installed, inventory.Single(result => result.Definition.Id == "30WEST_SMOKE").State);

            AddMarker(Path.Combine(community, "30west-hems-objects-2024"), "30West_Deer");
            inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2024);
            var incomplete = inventory.Single(result => result.Definition.Id == "30WEST_HEMS");
            Equal(PackageState.Incomplete, incomplete.State);
            False(incomplete.RequirementSatisfied, "A single marker must not satisfy mission readiness.");
            True(incomplete.Detail!.Contains("30West_Organcooler", StringComparison.Ordinal), "Missing mission file must be identified.");
            AddMarker(Path.Combine(community, "30west-hems-objects-2024"), "30West_Organcooler");
            var organ = Path.Combine(community, "30west-hems-objects-2024", "SimObjects", "Airplanes", "30West_Organcooler", "aircraft.cfg");
            File.WriteAllText(organ, "");
            Equal(PackageState.Incomplete, engine.InspectCommunityPackages(community, SimulatorType.Msfs2024).Single(result => result.Definition.Id == "30WEST_HEMS").State);
            File.WriteAllText(organ, "[VERSION]");
            inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2024);
            Equal(PackageState.Installed, inventory.Single(result => result.Definition.Id == "30WEST_HEMS").State);
            True(inventory.Single(result => result.Definition.Id == "30WEST_HEMS").HasVerificationWarning, "Unknown marker-only acceptance must show the verification warning.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void DownloadedArchivesAreFoundByName()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            foreach (var name in new[] { "30west-hems-objects_Vers15_BYUm6.zip", "30west-smoke_xqP4V.zip", "holiday-photos.zip", "30west-hems-objects_Vers14.zip.crdownload" })
                File.WriteAllText(Path.Combine(root, name), "x");
            File.WriteAllText(Path.Combine(root, "everywhere_all.json"), "{}");
            var found = DownloadedArchiveFinder.Find([root], SimulatorType.Msfs2024, new HashSet<string> { "30WEST_HEMS" });
            Equal("30west-hems-objects_Vers15_BYUm6.zip", string.Join(",", found.Select(Path.GetFileName)));
            found = DownloadedArchiveFinder.Find([root], SimulatorType.Msfs2024, new HashSet<string> { "30WEST_HEMS", "30WEST_SMOKE" });
            Equal(2, found.Count);
            Equal(0, DownloadedArchiveFinder.Find([root], SimulatorType.Msfs2020, new HashSet<string> { "30WEST_SMOKE" }).Count);
            True(DownloadedArchiveFinder.DownloadFolders().All(Directory.Exists), "Download folders must exist");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CommunityInventoryRemainsDistinctFromArchives()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var archive = Path.Combine(root, "US Action Pack Vehicles v1.2_RANDOM.zip");
            CreateZip(archive, CatalogArchiveFixture("US_VEHICLES"));

            using var engine = new InstallerEngine();
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020);
            var archives = engine.ScanPackagesAsync(
                    [archive],
                    SimulatorType.Msfs2020,
                    new Progress<InstallerProgress>(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Equal(
                PackageState.OptionalMissing,
                inventory.Single(result => result.Definition.Id == "US_VEHICLES").State);
            Equal(
                PackageState.Found,
                archives.Single(result => result.Definition.Id == "US_VEHICLES").State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CommunityInventoryRecognizesDiagnosticRoots()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            foreach (var folder in new[]
                     {
                         "br-mission-dynamicobjectsample",
                         "30west-hems-objects",
                         "68ponygt-actionpack-vehicles-de-lp",
                         "68ponygt-actionpack-vehicles-it-lp",
                         "68ponygt-actionpack-vehicles-us-lp",
                         "68ponygt-actionpack-vehicles-nl-lp",
                         "68ponygt-actionpack-vehicles-uk-lp",
                         "hpg-airbus-h145-z-andrew-mission-pack",
                         "hpg-airbus-h145-z-kekkeru-voice-pack",
                         "hpg-airbus-h145-z-dustin-voice-pack",
                         "68ponygt-actionpack-hems-construction"
                     })
            {
                var package = Directory.CreateDirectory(Path.Combine(community, folder)).FullName;
                File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(package, "layout.json"), "{\"content\":[]}");
                var marker = Path.GetFileName(package) switch
                {
                    "br-mission-dynamicobjectsample" => "hpg-fr-crash-vtt-down",
                    "30west-hems-objects" => "30West_Deer",
                    "68ponygt-actionpack-hems-construction" => "68ponyGT_Bulldozer_FD14E_LP",
                    var name when name.StartsWith("68ponygt-actionpack-vehicles-", StringComparison.Ordinal) => "68ponyGT_" + name.Split('-')[3].ToUpperInvariant() + "_Ambulance1_LP",
                    _ => null
                };
                if (marker is not null) AddMarker(package, marker);
                if (marker == "30West_Deer") AddMarker(package, "30West_Organcooler");
            }

            using var engine = new InstallerEngine { FileInventories = new PackageFileInventory([]) };
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020);

            foreach (var id in new[]
                     {
                         "FR_VEHICLES",
                         "30WEST_HEMS",
                         "DE_VEHICLES",
                         "IT_VEHICLES",
                         "US_VEHICLES",
                         "NL_VEHICLES",
                         "UK_VEHICLES",
                         "ANDREW_MISSION_PACK",
                         "BUNDLE_VOICE_PACK",
                         "DUSTIN_VOICE_PACK",
                         "H145_HEMS_OBJECTS"
                     })
            {
                Equal(PackageState.Installed, inventory.Single(result => result.Definition.Id == id).State);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CommunityInventoryUsesLayoutEvidence()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var dustin = Directory.CreateDirectory(Path.Combine(community, "renamed-public-package")).FullName;
            File.WriteAllText(Path.Combine(dustin, "manifest.json"), "{}");
            File.WriteAllText(
                Path.Combine(dustin, "layout.json"),
                "{\"content\":[{\"path\":\"Simobjects/Airplanes/hpg-airbus-h145-ems/Sound/DUSTIN.test.wav\"}]}");

            var voice = Directory.CreateDirectory(Path.Combine(community, "renamed-voice-package")).FullName;
            File.WriteAllText(Path.Combine(voice, "manifest.json"), "{}");
            File.WriteAllText(
                Path.Combine(voice, "layout.json"),
                "{\"content\":[{\"path\":\"Simobjects/Airplanes/hpg-airbus-h145-ems/Sound/KEKR.KEK.cpl.all.good.wav\"}]}");

            using var engine = new InstallerEngine();
            var inventory = engine.InspectCommunityPackages(community, SimulatorType.Msfs2020);

            Equal(
                PackageState.Installed,
                inventory.Single(result => result.Definition.Id == "DUSTIN_VOICE_PACK").State);
            Equal(
                PackageState.Installed,
                inventory.Single(result => result.Definition.Id == "BUNDLE_VOICE_PACK").State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageScannerRejectsTraversal()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var entries = CatalogArchiveFixture("30WEST_HEMS");
            entries["../escape.txt"] = "blocked";
            CreateZip(Path.Combine(root, "30west-hems-objects_test.zip"), entries);
            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync(Directory.EnumerateFiles(root, "*.zip").ToArray(), SimulatorType.Msfs2020, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            Equal(PackageState.Invalid, results.Single(result => result.Definition.Id == "30WEST_HEMS").State);
            False(File.Exists(Path.Combine(Path.GetDirectoryName(root)!, "escape.txt")), "Traversal entry must never be extracted.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageScannerAcceptsCompressedTextures()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var entries = CatalogArchiveFixture("H145_HEMS_OBJECTS");
            entries["68ponygt-actionpack-hems-construction/SimObjects/Airplanes/68ponyGT_Forklift/texture/IMAGE_2.JPG.DDS"] = new('A', 2 * 1024 * 1024);
            CreateZip(Path.Combine(root, "H145 ActionPack HEMS Objects v1.1_RANDOM.zip"), entries);
            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync(Directory.EnumerateFiles(root).ToArray(), SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            Equal(PackageState.Found, results.Single(result => result.Definition.Id == "H145_HEMS_OBJECTS").State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageScannerAcceptsOverlayArchives()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var french = CatalogArchiveFixture("FR_VEHICLES", "download-wrapper/", metadata: false);
            french["download-wrapper/readme.txt"] = "documentation";
            CreateZip(Path.Combine(root, "Pack vehicules FR v2_CT23F.rar"), french);
            CreateZip(Path.Combine(root, "US Action Pack Vehicles v9_NEW.zip"), CatalogArchiveFixture("US_VEHICLES", "Community/", metadata: false));
            CreateZip(Path.Combine(root, "30 west HEMS objects release_NEW.zip"), CatalogArchiveFixture("30WEST_HEMS", metadata: false));
            CreateZip(Path.Combine(root, "68ponyGT HEMS Objects final_NEW.zip"), CatalogArchiveFixture("H145_HEMS_OBJECTS", metadata: false));
            CreateZip(Path.Combine(root, "hpg-airbus-h145-z-Dustin-voice-pack 0.32_pskoS.rar"), CatalogArchiveFixture("DUSTIN_VOICE_PACK", metadata: false));

            using var engine = new InstallerEngine();
            var paths = Directory.EnumerateFiles(root).ToArray();
            var results = engine.ScanPackagesAsync(paths, SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            foreach (var id in new[] { "FR_VEHICLES", "US_VEHICLES", "30WEST_HEMS", "H145_HEMS_OBJECTS", "DUSTIN_VOICE_PACK" })
                Equal(PackageState.Found, results.Single(result => result.Definition.Id == id).State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageScannerAcceptsDifferentFolders()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var fr = Path.Combine(first, "Pack vehicles FR v9_RANDOM.zip");
            var hems = Path.Combine(second, "30west HEMS objects release_CHANGED.zip");
            CreateZip(fr, CatalogArchiveFixture("FR_VEHICLES"));
            CreateZip(hems, CatalogArchiveFixture("30WEST_HEMS"));

            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync([fr, hems], SimulatorType.Msfs2020, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            Equal(PackageState.Found, results.Single(result => result.Definition.Id == "FR_VEHICLES").State);
            Equal(PackageState.Found, results.Single(result => result.Definition.Id == "30WEST_HEMS").State);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageCatalogMatchesOriginalFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var names = new[]
            {
                "Pack vehicles FR v2_CT23F.zip",
                "30west-hems-objects_Vers15_BYU6mb.zip",
                "30west-smoke_xqP4v.zip",
                "DE ActionPack Vehicles v1.1_bT4HQ.zip",
                "IT Action Pack Vehicles beta 1.1_4hkNC.zip",
                "US Action Pack Vehicles v1.2_7E1bc.zip",
                "NL Action Pack Vehicles v1.1_gtaeV.zip",
                "UK Action Pack Vehicles v1.2_oCF8r.zip",
                "hpg-airbus-h145-z-andrew-mission-pack_KJPiu.zip",
                "Bundle_Voice_Pack_0.4.2_95GZC.zip",
                "hpg-airbus-h145-z-Dustin-voice-pack-0.32_pskoS.zip",
                "hpg-airbus-h145-z-italian-voice-pack_a1B2c.zip",
                "H145 ActionPack HEMS Objects v1.1_wkBAT.zip"
            };

            for (var index = 0; index < names.Length; index++)
            {
                CreateZip(Path.Combine(root, names[index]), CatalogArchiveFixture(PackageCatalog.All[index].Id));
            }

            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync(Directory.EnumerateFiles(root, "*.zip").ToArray(), SimulatorType.Msfs2024, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            True(results.All(result => result.State == PackageState.Found), "Every supplied original filename must match exactly one package rule.");

            var required = results.Where(result => result.Definition.Required).Select(result => result.Definition.Id).ToArray();
            Equal("FR_VEHICLES,30WEST_HEMS,ANDREW_MISSION_PACK,H145_HEMS_OBJECTS", string.Join(',', required));
            True(results.Where(result => !result.Definition.Required).All(result => result.Definition.Id is not "FR_VEHICLES" and not "30WEST_HEMS" and not "ANDREW_MISSION_PACK" and not "H145_HEMS_OBJECTS"), "Optional packages must remain optional.");
            Equal(999, results.Single(result => result.Definition.Id == "H145_HEMS_OBJECTS").Definition.InstallOrder);
            Equal(21, results.Single(result => result.Definition.Id == "30WEST_SMOKE").Definition.InstallOrder);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void H145DetectionReportsActionPack()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var basePack = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145")).FullName;
            File.WriteAllText(Path.Combine(basePack, "Version_491.txt"), string.Empty);
            Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-ap"));
            using var engine = new InstallerEngine();
            var detected = engine.DetectH145(community);
            True(detected.Installed, "H145 Base Pack should be detected.");
            True(detected.ActionPackInstalled, "H145 Action Pack should be detected independently.");
            Equal(491, detected.Version);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void FullInstallationInitialScanDoesNotRequireArchives()
    {
        True(
            InstallationFlowPolicy.CanContinueFromArchiveStep(
                InstallerMode.FullInstallation,
                inputCount: 0,
                exitAvailable: false),
            "The initial Community scan must not block access to the archive review step.");
        False(
            InstallationFlowPolicy.CanContinueFromArchiveStep(
                InstallerMode.AndrewUpdateOnly,
                inputCount: 0,
                exitAvailable: false),
            "The dedicated Andrew updater still requires an update source.");
        True(
            InstallationFlowPolicy.CanContinueFromArchiveStep(
                InstallerMode.AndrewUpdateOnly,
                inputCount: 1,
                exitAvailable: false),
            "The dedicated Andrew updater may continue after a source is added.");
    }

    private static void AndrewUpdaterDetectsInputKinds()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var cumulative = Path.Combine(root, "everywhere_all.json");
            File.WriteAllText(cumulative, CreateAndrewJson("0.99634", "1.2", "(BETA)"));
            var stable = Path.Combine(root, "random-everywhere-stable.zip");
            CreateZip(stable, new Dictionary<string, string>
            {
                ["wrapper/hpg-airbus-h145-z-andrew-mission-pack/manifest.json"] = "{}",
                ["wrapper/hpg-airbus-h145-z-andrew-mission-pack/layout.json"] = "{}",
                ["wrapper/hpg-airbus-h145-z-andrew-mission-pack/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"] = CreateAndrewJson("0.99634", "1.2", "(BETA)")
            });

            using var engine = new InstallerEngine();
            var cumulativeResult = engine.InspectAndrewUpdate(cumulative);
            Equal(AndrewUpdateKind.Cumulative, cumulativeResult.Kind);
            Equal("0.99634 1.2 (BETA)", cumulativeResult.Version?.Display);
            var stableResult = engine.InspectAndrewUpdate(stable);
            Equal(AndrewUpdateKind.Stable, stableResult.Kind);
            Equal("hpg-airbus-h145-z-andrew-mission-pack", stableResult.StablePackageRoot?.FolderName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewUpdaterSelectsNewestCumulativeJson()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var olderDirectory = Directory.CreateDirectory(Path.Combine(root, "older")).FullName;
            var newerDirectory = Directory.CreateDirectory(Path.Combine(root, "newer")).FullName;
            var older = Path.Combine(olderDirectory, "everywhere_all.json");
            var newer = Path.Combine(newerDirectory, "everywhere_all.json");
            File.WriteAllText(older, CreateAndrewJson("0.99634", "1.2", "(BETA)"));
            File.WriteAllText(newer, CreateAndrewJson("0.99634", "1.3", "(RELEASE CANDIDATE)"));

            using var engine = new InstallerEngine();
            var selected = engine.SelectNewestCumulativeUpdate([older, newer]);

            Equal(Path.GetFullPath(newer), selected.SourcePath);
            Equal("0.99634", selected.Version?.MissionVersion);
            Equal("1.3", selected.Version?.DevVersion);
            Equal("(RELEASE CANDIDATE)", selected.Version?.DevType);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewUpdaterAcceptsRenamedCumulativeJson()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var cumulative = Path.Combine(root, "everywhere.json");
            File.WriteAllText(cumulative, CreateAndrewJson("0.99634", "1.3", "(BETA)"));

            using var engine = new InstallerEngine();
            var result = engine.InspectAndrewUpdate(cumulative);

            Equal(AndrewUpdateKind.Cumulative, result.Kind);
            Equal(Path.GetFullPath(cumulative), result.SourcePath);
            Equal("0.99634 1.3 (BETA)", result.Version?.Display);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewCumulativeUpdateRequiresPrimaryPackage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var source = Path.Combine(root, "everywhere_all.json");
            File.WriteAllText(source, CreateAndrewJson("0.99634", "1.3", "(BETA)"));
            using var engine = new InstallerEngine();
            var update = engine.InspectAndrewUpdate(source);
            var blocked = false;

            try
            {
                _ = engine.InstallAndrewUpdateAsync(
                    new AndrewUpdateRequest(community, update),
                    new Progress<InstallerProgress>(),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (InstallerException exception)
            {
                blocked = exception.Code == "ANDREW-003";
            }

            True(blocked, "The standalone JSON must not be installed without the primary Random & Everywhere package.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewCumulativeUpdatePreventsDowngrade()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = CreateAndrewTestCommunity(root);
            var target = Path.Combine(
                community,
                "hpg-airbus-h145-z-andrew-mission-pack",
                "hpgmission",
                "RANDOM AND EVERYWHERE",
                "everywhere_all.json");
            var installedJson = CreateAndrewJson("0.99634", "1.3", "(BETA)");
            File.WriteAllText(target, installedJson);
            var source = Path.Combine(root, "everywhere_all.json");
            File.WriteAllText(source, CreateAndrewJson("0.99634", "1.2", "(ALPHA)"));
            using var engine = new InstallerEngine();
            var update = engine.InspectAndrewUpdate(source);
            var blocked = false;

            try
            {
                _ = engine.InstallAndrewUpdateAsync(
                    new AndrewUpdateRequest(community, update),
                    new Progress<InstallerProgress>(),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (InstallerException exception)
            {
                blocked = exception.Code == "ANDREW-006";
            }

            True(blocked, "An older cumulative JSON must not replace a newer installed version.");
            Equal(installedJson, File.ReadAllText(target));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewCumulativeUpdateReplacesJson()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = CreateAndrewTestCommunity(root);
            var package = Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack");
            var target = Path.Combine(package, "hpgmission", "RANDOM AND EVERYWHERE", "everywhere_all.json");
            File.WriteAllText(target, CreateAndrewJson("0.99634", "1.2", "(BETA)"));
            File.WriteAllText(Path.Combine(package, "keep.txt"), "keep");
            var source = Path.Combine(root, "everywhere_all.json");
            var updatedJson = CreateAndrewJson("0.99634", "1.3", "(BETA)");
            File.WriteAllText(source, updatedJson);

            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var update = engine.InspectAndrewUpdate(source);
            var result = engine.InstallAndrewUpdateAsync(
                new AndrewUpdateRequest(community, update),
                new Progress<InstallerProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            True(result.Success, "Cumulative update should succeed.");
            Equal(updatedJson, File.ReadAllText(target));
            Equal("keep", File.ReadAllText(Path.Combine(package, "keep.txt")));
            AssertSessionsCleaned(root, engine);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void FullInstallationAppliesJsonAfterPrimaryPackage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var sourceDirectory = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var tools = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145", "Tools")).FullName;
            File.WriteAllText(
                Path.Combine(tools, "Update Mission Index.cmd"),
                "@echo {\"generated\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@exit /b 0");

            var archive = Path.Combine(sourceDirectory, "h145-andrew-mission-pack-primary.zip");
            var bundledJson = CreateAndrewJson("0.99634", "1.2", "(BETA)");
            CreateZip(archive, new Dictionary<string, string>
            {
                ["hpg-airbus-h145-z-andrew-mission-pack/manifest.json"] = "{}",
                ["hpg-airbus-h145-z-andrew-mission-pack/layout.json"] = "{}",
                ["hpg-airbus-h145-z-andrew-mission-pack/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"] = bundledJson
            });
            var standalone = Path.Combine(sourceDirectory, "everywhere_all.json");
            var newestJson = CreateAndrewJson("0.99634", "1.3", "(RELEASE CANDIDATE)");
            File.WriteAllText(standalone, newestJson);

            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var scan = ScanCatalogFixture(engine, archive, "ANDREW_MISSION_PACK");
            var cumulative = engine.InspectAndrewUpdate(standalone);
            var result = engine.InstallAsync(
                new InstallationRequest(
                    SimulatorType.Msfs2020,
                    community,
                    [scan],
                    false,
                    cumulative),
                new Progress<InstallerProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            True(result.Success, "The primary package and cumulative JSON should install in one transaction.");
            var installedJson = Path.Combine(
                community,
                "hpg-airbus-h145-z-andrew-mission-pack",
                "hpgmission",
                "RANDOM AND EVERYWHERE",
                "everywhere_all.json");
            Equal(newestJson, File.ReadAllText(installedJson));
            AssertSessionsCleaned(root, engine);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void AndrewStableUpdateReplacesPackage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = CreateAndrewTestCommunity(root);
            var package = Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack");
            File.WriteAllText(Path.Combine(package, "obsolete.txt"), "remove-me");
            var stable = Path.Combine(root, "andrew-stable.zip");
            CreateZip(stable, new Dictionary<string, string>
            {
                ["release/hpg-airbus-h145-z-andrew-mission-pack/manifest.json"] = "{\"package_version\":\"2.0\"}",
                ["release/hpg-airbus-h145-z-andrew-mission-pack/layout.json"] = "{}",
                ["release/hpg-airbus-h145-z-andrew-mission-pack/hpgmission/RANDOM AND EVERYWHERE/everywhere_all.json"] = CreateAndrewJson("0.99634", "1.3", "(STABLE)"),
                ["release/hpg-airbus-h145-z-andrew-mission-pack/new-file.txt"] = "stable"
            });

            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var update = engine.InspectAndrewUpdate(stable);
            var result = engine.InstallAndrewUpdateAsync(
                new AndrewUpdateRequest(community, update),
                new Progress<InstallerProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            True(result.Success, "Stable update should succeed.");
            False(File.Exists(Path.Combine(package, "obsolete.txt")), "Stable replacement must remove files from the old package.");
            Equal("stable", File.ReadAllText(Path.Combine(package, "new-file.txt")));
            AssertSessionsCleaned(root, engine);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void FullInstallationAppliesOnlyCumulativeJson()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var community = CreateAndrewTestCommunity(root);
            var target = Path.Combine(
                community,
                "hpg-airbus-h145-z-andrew-mission-pack",
                "hpgmission",
                "RANDOM AND EVERYWHERE",
                "everywhere_all.json");
            File.WriteAllText(target, CreateAndrewJson("0.99634", "1.2", "(BETA)"));
            var source = Path.Combine(root, "everywhere.json");
            var updatedJson = CreateAndrewJson("0.99634", "1.3", "(BETA)");
            File.WriteAllText(source, updatedJson);

            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var update = engine.InspectAndrewUpdate(source);
            var result = engine.InstallAsync(
                new InstallationRequest(
                    SimulatorType.Msfs2020,
                    community,
                    [],
                    false,
                    update),
                new Progress<InstallerProgress>(),
                CancellationToken.None).GetAwaiter().GetResult();

            True(result.Success, "A cumulative JSON must be installable without adding a package archive when the primary package is installed.");
            Equal(0, result.InstalledPackages);
            Equal(updatedJson, File.ReadAllText(target));
            AssertSessionsCleaned(root, engine);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void InstallationFlowExitsWhenRequiredPackagesAreInstalled()
    {
        var simulator = new HashSet<SimulatorType> { SimulatorType.Msfs2024 };
        var required = new PackageDefinition("REQ", "Required", true, 1, ".*", simulator, string.Empty);
        var optional = new PackageDefinition("OPT", "Optional", false, 2, ".*", simulator, string.Empty);
        PackageScanResult[] installedInventory =
        [
            new(required, PackageState.Installed, null, [new DetectedPackageRoot("required", "required")], null),
            new(optional, PackageState.OptionalMissing, null, [], null)
        ];

        True(
            InstallationFlowPolicy.ShouldExitBeforeAddingInputs(installedInventory, 0),
            "The archive step should offer Exit when every required package is already installed.");
        True(
            InstallationFlowPolicy.ShouldExitAfterScan(installedInventory, null, true),
            "The package-check step should offer Exit when a completed scan found no pending changes.");
        False(
            InstallationFlowPolicy.ShouldExitAfterScan(installedInventory, null, false),
            "A failed or incomplete scan must not be treated as a no-op success.");
    }

    private static string CreateAndrewTestCommunity(string root)
    {
        var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
        var h145 = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145")).FullName;
        File.WriteAllText(Path.Combine(h145, "Version_500.txt"), string.Empty);
        Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-ap"));
        var tools = Directory.CreateDirectory(Path.Combine(h145, "Tools")).FullName;
        File.WriteAllText(
            Path.Combine(tools, "Update Mission Index.cmd"),
            "@echo {\"generated\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@pause\r\n@exit /b 0");
        var package = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145-z-andrew-mission-pack")).FullName;
        File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(package, "layout.json"), "{}");
        Directory.CreateDirectory(Path.Combine(package, "hpgmission", "RANDOM AND EVERYWHERE"));
        return community;
    }

    private static void AssertSessionsCleaned(string root, InstallerEngine engine)
    {
        var sessions = engine.SessionDirectory;
        False(Directory.Exists(Path.Combine(root, ".RandomAndEverywhereInstaller")), "Installer left legacy storage beside Community.");
        True(!Directory.Exists(sessions) || !Directory.EnumerateDirectories(sessions).Any(), "Successful update must remove staging and backup data.");
    }

    private static void TransactionalInstallerInstallsPackage()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var tools = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145", "Tools")).FullName;
            File.WriteAllText(
                Path.Combine(tools, "Update Mission Index.cmd"),
                "@echo {\"generated\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@pause\r\n@exit /b 0");
            var archive = Path.Combine(source, "Pack vehicles FR test.zip");
            var packageRoot = ArchiveKnownRoot("FR_VEHICLES");
            var entries = CatalogArchiveFixture("FR_VEHICLES");
            entries[packageRoot + "/data/file.txt"] = "installed";
            CreateZip(archive, entries);
            var missingDefinition = new PackageDefinition("MISSING", "Missing Required Package", true, 2, ".*", new HashSet<SimulatorType> { SimulatorType.Msfs2020 }, string.Empty);
            var missing = new PackageScanResult(missingDefinition, PackageState.RequiredMissing, null, [], "missing");
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var scan = ScanCatalogFixture(engine, archive, "FR_VEHICLES");
            var result = engine.InstallAsync(new InstallationRequest(SimulatorType.Msfs2020, community, [scan, missing], true), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            True(result.Success, "Installation should succeed.");
            True(result.Warnings.Any(warning => warning.Contains("Missing Required Package", StringComparison.Ordinal)), "Explicit missing-package override must be recorded as a warning.");
            True(File.Exists(Path.Combine(community, packageRoot, "data", "file.txt")), "Installed file missing.");
            True(File.Exists(Path.Combine(community, "hpg-airbus-h145", "html_ui", "HPGH145-System", "GeneratedMissionIndex.json")), "Mission index destination must be created before running the updater.");
            var sessions = Path.Combine(root, ".RandomAndEverywhereInstaller", "Sessions");
            True(!Directory.Exists(sessions) || !Directory.EnumerateDirectories(sessions).Any(), "Successful installation must clean its temporary staging and backup session.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void PackageScannerResolvesNestedCommunityRoot()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var archive = Path.Combine(root, "Pack vehicules FR v2_RANDOM.zip");
            var entries = CatalogArchiveFixture("FR_VEHICLES", "download-wrapper/release/files/Community/", metadata: false);
            entries["download-wrapper/release/README.txt"] = "documentation";
            CreateZip(archive, entries);
            using var engine = new InstallerEngine();
            var results = engine.ScanPackagesAsync([archive], SimulatorType.Msfs2020, new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            var package = results.Single(result => result.Definition.Id == "FR_VEHICLES");
            Equal(PackageState.Found, package.State);
            Equal("br-mission-dynamicobjectsample", package.Roots.Single().FolderName);
            Equal("download-wrapper/release/files/Community/br-mission-dynamicobjectsample", package.Roots.Single().RelativePath);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void InstallerPreservesUnrelatedCommunityFolders()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var tools = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145", "Tools")).FullName;
            File.WriteAllText(
                Path.Combine(tools, "Update Mission Index.cmd"),
                "@echo {\"generated\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@exit /b 0");

            var unrelated = Directory.CreateDirectory(Path.Combine(community, "user-unrelated-addon")).FullName;
            var unrelatedNested = Directory.CreateDirectory(Path.Combine(unrelated, "UserData", "Profiles")).FullName;
            var unrelatedLayout = Path.Combine(unrelated, "layout.json");
            var unrelatedData = Path.Combine(unrelatedNested, "personal-settings.json");
            File.WriteAllText(unrelatedLayout, "{\"unrelated\":true}");
            File.WriteAllText(unrelatedData, "{\"keep\":\"exactly\"}");
            var dataTimestamp = File.GetLastWriteTimeUtc(unrelatedData);

            var archive = Path.Combine(source, "Pack vehicles FR safe.zip");
            var entries = CatalogArchiveFixture("FR_VEHICLES");
            entries[ArchiveKnownRoot("FR_VEHICLES") + "/data/file.txt"] = "installed";
            CreateZip(archive, entries);
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var scan = ScanCatalogFixture(engine, archive, "FR_VEHICLES");
            var result = engine.InstallAsync(
                    new InstallationRequest(SimulatorType.Msfs2020, community, [scan]),
                    new Progress<InstallerProgress>(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            True(result.Success, "Installation should succeed.");
            Equal(1, result.UpdatedLayouts);
            Equal("{\"unrelated\":true}", File.ReadAllText(unrelatedLayout));
            Equal("{\"keep\":\"exactly\"}", File.ReadAllText(unrelatedData));
            Equal(dataTimestamp, File.GetLastWriteTimeUtc(unrelatedData));
            True(Directory.Exists(unrelatedNested), "Unrelated directory hierarchy must remain present.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void RegularInstallCannotOverwriteH145Core()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var h145 = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145")).FullName;
            var protectedFile = Path.Combine(h145, "user-owned.cfg");
            File.WriteAllText(protectedFile, "must-remain");
            var archive = Path.Combine(source, "unexpected-core.zip");
            CreateZip(archive, new Dictionary<string, string>
            {
                ["hpg-airbus-h145/manifest.json"] = "{}",
                ["hpg-airbus-h145/layout.json"] = "{}",
                ["hpg-airbus-h145/user-owned.cfg"] = "overwritten"
            });
            var definition = new PackageDefinition(
                "UNEXPECTED_CORE",
                "Unexpected Core",
                true,
                1,
                ".*",
                new HashSet<SimulatorType> { SimulatorType.Msfs2020 },
                string.Empty);
            var scan = new PackageScanResult(
                definition,
                PackageState.Found,
                archive,
                [new DetectedPackageRoot("hpg-airbus-h145", "hpg-airbus-h145")],
                null);

            using var engine = new InstallerEngine();
            var blocked = false;
            try
            {
                _ = engine.InstallAsync(
                        new InstallationRequest(SimulatorType.Msfs2020, community, [scan]),
                        new Progress<InstallerProgress>(),
                        CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (InstallerException exception)
            {
                blocked = exception.Code == "PATH-003";
            }

            True(blocked, "A regular package archive must not be allowed to target H145 core folders.");
            Equal("must-remain", File.ReadAllText(protectedFile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void TransactionalInstallerRollsBack()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var tools = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145", "Tools")).FullName;
            var indexDirectory = Directory.CreateDirectory(
                Path.Combine(community, "hpg-airbus-h145", "html_ui", "HPGH145-System")).FullName;
            var missionIndex = Path.Combine(indexDirectory, "GeneratedMissionIndex.json");
            File.WriteAllText(missionIndex, "{\"original\":true}");
            var invalidMission = Directory.CreateDirectory(Path.Combine(community, "unrelated", "hpgmission")).FullName;
            File.WriteAllText(Path.Combine(invalidMission, "invalid.json"), "{broken");
            File.WriteAllText(
                Path.Combine(tools, "Update Mission Index.cmd"),
                "@echo {\"modified\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@exit /b 7");
            var packageRoot = ArchiveKnownRoot("FR_VEHICLES");
            var existing = Directory.CreateDirectory(Path.Combine(community, packageRoot)).FullName;
            File.WriteAllText(Path.Combine(existing, "manifest.json"), "old-manifest");
            File.WriteAllText(Path.Combine(existing, "layout.json"), "old-layout");
            File.WriteAllText(Path.Combine(existing, "file.txt"), "old-content");
            File.WriteAllText(Path.Combine(existing, "untouched.bin"), "must-remain");
            var archive = Path.Combine(source, "Pack vehicles FR rollback.zip");
            var entries = CatalogArchiveFixture("FR_VEHICLES");
            entries[packageRoot + "/file.txt"] = "new-content";
            entries[packageRoot + "/new-file.txt"] = "created";
            CreateZip(archive, entries);
            using var engine = new InstallerEngine { DataStorageRoot = Path.Combine(root, "app-data") };
            var scan = ScanCatalogFixture(engine, archive, "FR_VEHICLES");
            var failed = false;
            try
            {
                _ = engine.InstallAsync(new InstallationRequest(SimulatorType.Msfs2020, community, [scan]), new Progress<InstallerProgress>(), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (InstallerException exception)
            {
                failed = exception.Code is "INDEX-JSON" or "INST-010";
            }
            True(failed, "Invalid mission input must fail native indexing and trigger rollback.");
            True(Directory.Exists(existing), "Pre-existing package must remain after rollback.");
            Equal("old-content", File.ReadAllText(Path.Combine(existing, "file.txt")));
            Equal("must-remain", File.ReadAllText(Path.Combine(existing, "untouched.bin")));
            Equal("{\"original\":true}", File.ReadAllText(missionIndex));
            False(File.Exists(Path.Combine(existing, "new-file.txt")), "Files created by the failed transaction must be removed.");
            var sessions = Path.Combine(root, ".RandomAndEverywhereInstaller", "Sessions");
            True(!Directory.Exists(sessions) || !Directory.EnumerateDirectories(sessions).Any(), "Successful rollback must clean its temporary session.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void BuiltInLayoutGeneratorCreatesVerifiedLayout()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(package, "SimObjects", "Airplanes", "Test Aircraft")).FullName;
            File.WriteAllText(
                Path.Combine(package, "manifest.json"),
                "{\"total_package_size\":\"00000000000000000000\",\"package_version\":\"1.0.0\"}");
            var layout = Path.Combine(package, "layout.json");
            File.WriteAllText(layout, "{}");
            var cfg = Path.Combine(nested, "aircraft.cfg");
            var texture = Path.Combine(nested, "texture ü.png");
            File.WriteAllText(cfg, "configuration");
            File.WriteAllBytes(texture, [1, 2, 3, 4, 5]);

            InstallerEngine.GenerateLayoutFile(layout);

            True(InstallerEngine.TryValidateGeneratedLayout(layout, out var reason), $"Generated layout must validate: {reason}");
            using var document = JsonDocument.Parse(File.ReadAllText(layout));
            var content = document.RootElement.GetProperty("content").EnumerateArray().ToArray();
            Equal(2, content.Length);
            True(content.Any(item => item.GetProperty("path").GetString() == "SimObjects/Airplanes/Test Aircraft/aircraft.cfg"), "Nested CFG path missing from layout.");
            True(content.Any(item => item.GetProperty("path").GetString() == "SimObjects/Airplanes/Test Aircraft/texture ü.png"), "Unicode texture path missing from layout.");
            var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "manifest.json")));
            True(
                manifest.RootElement.GetProperty("total_package_size").GetString() != "00000000000000000000",
                "Manifest total_package_size must be refreshed when the property exists.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void LayoutValidationRejectsStaleContent()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var package = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
            File.WriteAllText(Path.Combine(package, "manifest.json"), "{}");
            var layout = Path.Combine(package, "layout.json");
            File.WriteAllText(layout, "{\"content\":[]}");
            File.WriteAllText(Path.Combine(package, "new-file.txt"), "not represented by the stale layout");

            False(
                InstallerEngine.TryValidateGeneratedLayout(layout, out var reason),
                "A layout that omits an existing package file must be rejected.");
            True(reason.Contains("count", StringComparison.OrdinalIgnoreCase) || reason.Contains("missing", StringComparison.OrdinalIgnoreCase), "Validation should explain the stale layout.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void InstallationRegeneratesScopedLayoutsWithoutNetwork()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            var community = Directory.CreateDirectory(Path.Combine(root, "Community")).FullName;
            var existingPackage = Directory.CreateDirectory(Path.Combine(community, "unrelated-existing-package")).FullName;
            File.WriteAllText(Path.Combine(existingPackage, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(existingPackage, "layout.json"), "{\"content\":[]}");
            File.WriteAllText(Path.Combine(existingPackage, "existing-data.txt"), "must be refreshed too");
            var tools = Directory.CreateDirectory(Path.Combine(community, "hpg-airbus-h145", "Tools")).FullName;
            File.WriteAllText(
                Path.Combine(tools, "Update Mission Index.cmd"),
                "@echo {\"generated\":true}> \"..\\html_ui\\HPGH145-System\\GeneratedMissionIndex.json\"\r\n@exit /b 0");
            var archive = Path.Combine(source, "Pack vehicles FR layout.zip");
            var packageRoot = ArchiveKnownRoot("FR_VEHICLES");
            var entries = CatalogArchiveFixture("FR_VEHICLES");
            entries[packageRoot + "/data/new-file.txt"] = "must appear in layout";
            CreateZip(archive, entries);
            var requests = 0;
            using var handler = new StubHttpMessageHandler(request =>
            {
                requests++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { RequestMessage = request };
            });
            using var engine = new InstallerEngine(handler) { DataStorageRoot = Path.Combine(root, "app-data") };
            var scan = ScanCatalogFixture(engine, archive, "FR_VEHICLES");

            var result = engine.InstallAsync(
                    new InstallationRequest(SimulatorType.Msfs2020, community, [scan]),
                    new Progress<InstallerProgress>(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            var layout = Path.Combine(community, packageRoot, "layout.json");

            True(result.Success, "Installation should succeed with the built-in layout generator.");
            Equal(1, result.UpdatedLayouts);
            Equal(0, requests);
            True(InstallerEngine.TryValidateGeneratedLayout(layout, out var reason), $"Installed package layout must validate: {reason}");
            True(File.ReadAllText(layout).Contains("data/new-file.txt", StringComparison.Ordinal), "Installed package layout must include the installed file.");
            var existingLayout = Path.Combine(existingPackage, "layout.json");
            Equal("{\"content\":[]}", File.ReadAllText(existingLayout));
            Equal("must be refreshed too", File.ReadAllText(Path.Combine(existingPackage, "existing-data.txt")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }


    private static void CompanionAudioModesStaySeparate()
    {
        False(CompanionAudioPolicy.AllowsSynthesizedSpeech(CompanionAudioMode.Recorded), "Recorded mode must never synthesize or fall back to TTS.");
        True(CompanionAudioPolicy.AllowsSynthesizedSpeech(CompanionAudioMode.Synthetic), "Synthetic mode must permit speech.");
        False(CompanionAudioPolicy.ShouldPlayCounter(null, 42), "Initial counter values must establish a baseline.");
        False(CompanionAudioPolicy.ShouldPlayCounter(42, 42), "Unchanged counters must not replay.");
        False(CompanionAudioPolicy.ShouldPlayCounter(42, 0), "Counter resets must not play.");
        True(CompanionAudioPolicy.ShouldPlayCounter(42, 43), "An increment must trigger playback.");
    }

    private static void CompanionStartupUsesInstalledInventory()
    {
        var installed = PackageCatalog.All.Select(definition => new PackageScanResult(
            definition, definition.Required ? PackageState.Installed : PackageState.OptionalMissing,
            null, [], null)).ToArray();
        Equal(CompanionStartupDestination.Audio, CompanionStartupPolicy.Resolve(true, installed));
        Equal(CompanionStartupDestination.SelectCommunity, CompanionStartupPolicy.Resolve(false, installed));
        Equal(CompanionStartupDestination.SelectCommunity, CompanionStartupPolicy.Resolve(true, []));
        var requiredIndex = Array.FindIndex(installed, package => package.Definition.Required);
        var missing = installed.ToArray();
        missing[requiredIndex] = missing[requiredIndex] with { State = PackageState.RequiredMissing };
        Equal(CompanionStartupDestination.InstallPackages, CompanionStartupPolicy.Resolve(true, missing));
        missing[requiredIndex] = missing[requiredIndex] with { State = PackageState.Found, ArchivePath = "downloaded.zip" };
        Equal(CompanionStartupDestination.InstallPackages, CompanionStartupPolicy.Resolve(true, missing));
    }

    private static void CompanionSettingsPersist()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var store = new CompanionSettingsStore(Path.Combine(root, "settings.json"));
            False(store.Load().WelcomeShown, "A new profile must show the startup notice.");
            store.Save(new CompanionSettings { Culture = "it-IT", CommunityPath = @"D:\Community", AudioStoragePath = @"E:\Audio", AudioMode = CompanionAudioMode.Synthetic, WelcomeShown = true });
            var restored = store.Load();
            Equal("it-IT", restored.Culture);
            Equal(@"D:\Community", restored.CommunityPath);
            Equal(@"E:\Audio", restored.AudioStoragePath);
            Equal(CompanionAudioMode.Synthetic, restored.AudioMode);
            True(restored.WelcomeShown, "The startup notice must remain dismissed across sessions.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "RandomEverywhereInstaller.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static void CompanionUiHasValidResources()
    {
        var root = FindRepositoryRoot();
        var app = Path.Combine(root, "src", "RandomEverywhereInstaller.App");
        var xaml = File.ReadAllText(Path.Combine(app, "CompanionWindow.xaml")) +
                   File.ReadAllText(Path.Combine(app, "CompanionOptionsView.xaml")) +
                   File.ReadAllText(Path.Combine(app, "WorldDataView.xaml"));
        using var english = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Localization", "en-US.json")));
        var keys = ReadValues(english);
        foreach (Match match in Regex.Matches(xaml, @"L\[([^\]]+)\]"))
            True(keys.ContainsKey(match.Groups[1].Value), $"Unknown UI localization key: {match.Groups[1].Value}");
        foreach (Match match in Regex.Matches(xaml, "Source=\"(Assets/[^\"]+)\""))
            True(File.Exists(Path.Combine(app, match.Groups[1].Value)), $"Missing image: {match.Groups[1].Value}");
        // Progress binding mode/update is tested on the compiled WPF control by
        // ShellStatusBindings, independent of attribute spelling/whitespace.
    }

    private static void CompanionConnectionControlsStayVisible()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "RandomEverywhereInstaller.App");
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(Path.Combine(app, "CompanionWindow.xaml"));
        var shell = document.Root!.Element(ui + "Border")!.Element(ui + "Grid")!;
        var bar = shell.Elements(ui + "Border").Single(element => (string?)element.Attribute(x + "Name") == "SimulatorConnectionBar");
        Equal("2", (string)bar.Attribute("Grid.Row")!);
        var rows = shell.Element(ui + "Grid.RowDefinitions")!.Elements(ui + "RowDefinition").ToArray();
        Equal("Auto", (string)rows[2].Attribute("Height")!);
        foreach (var (name, command, label) in new[]
        {
            ("ConnectSimulatorButton", "StartCommand", "C.Connection.Connect"),
            ("DisconnectSimulatorButton", "StopCommand", "C.Connection.Disconnect")
        })
        {
            var button = bar.Descendants(ui + "Button").Single(element => (string?)element.Attribute(x + "Name") == name);
            Equal("{Binding " + command + "}", (string)button.Attribute("Command")!);
            Equal("{Binding L[" + label + "]}", (string)button.Attribute("Content")!);
            False(button.Ancestors().Any(element => element.Attribute("IsEnabled") is not null),
                "Session controls must not inherit the audio editor's disabled state.");
        }
        var theme = XDocument.Load(Path.Combine(app, "Themes", "Theme.xaml"));
        var baseButton = theme.Root!.Elements(ui + "Style").Single(element => (string?)element.Attribute(x + "Key") == "BaseButton");
        var alignment = baseButton.Elements(ui + "Setter").Single(element => (string?)element.Attribute("Property") == "VerticalAlignment");
        Equal("Center", (string)alignment.Attribute("Value")!);
    }

    private static void RecordedLibraryControlsAreSeparate()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "RandomEverywhereInstaller.App");
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(Path.Combine(app, "CompanionOptionsView.xaml"));
        var recorded = document.Descendants(ui + "Grid").Single(element => (string?)element.Attribute(x + "Name") == "RecordedOptions");
        Equal("{Binding IsRecordedMode, Converter={StaticResource BoolVisibility}}", (string)recorded.Element(ui + "Border")!.Attribute("Visibility")!);
        var commands = recorded.Descendants(ui + "Button").Select(element => (string?)element.Attribute("Command")).ToArray();
        foreach (var name in new[] { "RegisterRecordedCommand", "ReloadRecordedCommand", "ForgetRecordedCommand", "PreviewRecordedSoundCommand" })
            True(commands.Contains("{Binding " + name + "}"), $"Missing recorded library control: {name}");
        False(commands.Contains("{Binding ImportPackCommand}"), "Recorded packs must not use synthetic text-pack import.");
        var main = XDocument.Load(Path.Combine(app, "CompanionWindow.xaml"));
        var mute = main.Descendants(ui + "Button").Single(element => (string?)element.Attribute("Command") == "{Binding ToggleRecordedMuteCommand}");
        False(mute.Ancestors().Any(element => (string?)element.Attribute("IsEnabled") == "{Binding CanEditAudio}"),
            "Master mute must remain available during playback.");
        Equal("{Binding IsRecordedMode, Converter={StaticResource BoolVisibility}}", (string)mute.Attribute("Visibility")!);
    }

    private static void CompanionAssemblyEmbedsRuntime()
    {
        // Inspect the configuration under test, never a stale Release artifact.
        var configuration = typeof(Program).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? throw new InvalidOperationException("The test assembly has no build configuration.");
        var assembly = Path.Combine(FindRepositoryRoot(), "src", "RandomEverywhereInstaller.App", "bin", configuration, "net10.0-windows", "RandomAndEverywhereCompanion.dll");
        using var input = File.OpenRead(assembly);
        using var pe = new PEReader(input);
        var metadata = pe.GetMetadataReader();
        var names = metadata.ManifestResources.Select(handle => metadata.GetString(metadata.GetManifestResource(handle).Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "CompanionRuntime.exe", "CompanionRuntime.exe.config", "NAudio.Core.dll", "NAudio.WinMM.dll", "NAudio.Wasapi.dll" })
            True(names.Contains("CompanionPayload." + name), $"The single-file build must embed {name}.");
        foreach (var culture in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "it-IT" })
            True(names.Contains("RandomEverywhereInstaller.App.Localization." + culture + ".json"), $"Missing embedded language: {culture}");
        True(names.Contains("CompanionPayload.SimConnect.dll"), "The approved native SimConnect DLL must be bundled.");
        True(names.Contains("CompanionPayload.SIMCONNECT-NOTICE.md"), "SimConnect provenance and notices must accompany the payload.");
        var simResource = metadata.ManifestResources.Select(metadata.GetManifestResource)
            .Single(resource => metadata.GetString(resource.Name) == "CompanionPayload.SimConnect.dll");
        var data = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress).GetContent().AsSpan();
        var offset = checked((int)simResource.Offset);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        Equal("BD15E8A094762BBDF32320F549B174340B8F1E58B63624DCC93BC50507E7B619", Convert.ToHexString(SHA256.HashData(data.Slice(offset + 4, length))));
    }

    private static void DebugCleanupPreservesUserFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(work);
            File.WriteAllText(Path.Combine(work, "table_R&E_debug_sample.json"), "debug snapshot");
            foreach (var name in new[] { "global.json", "savedgame.json", "personal-notes.txt" })
                File.WriteAllText(Path.Combine(work, name), "user content");
            var result = CompanionWorkFolderService.CleanupDebug(work, Path.Combine(root, "backups"));
            Equal(1, result.DeletedFiles);
            foreach (var name in new[] { "global.json", "savedgame.json", "personal-notes.txt" })
                Equal("user content", File.ReadAllText(Path.Combine(work, name)));
            using var backup = ZipFile.OpenRead(result.BackupPath!);
            using var reader = new StreamReader(backup.GetEntry("table_R&E_debug_sample.json")!.Open());
            Equal("debug snapshot", reader.ReadToEnd());
        }
        finally { Directory.Delete(root, true); }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "rae-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void GitHubUpdaterSelectsMatchingNewerExecutable()
    {
        using var service = new GitHubReleaseUpdateService(new StubHttpMessageHandler(request =>
        {
            Equal("api.github.com", request.RequestUri!.Host);
            Equal("/repos/KeKKERUUU/RandomEverywhereCompanion/releases/latest", request.RequestUri.AbsolutePath);
            return JsonResponse(CreateReleaseJson("v1.2.0", "RandomAndEverywhereCompanion.exe", 42, new string('A', 64)));
        }));

        var update = service.CheckForUpdateAsync(
                new Version(1, 0, 0),
                "RandomAndEverywhereCompanion.exe",
                CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        True(update is not null, "A newer matching asset should be selected.");
        Equal(new Version(1, 2, 0), update!.Version);
        Equal("RandomAndEverywhereCompanion.exe", update.AssetName);
    }

    private static void GitHubUpdaterIgnoresInstalledRelease()
    {
        using var service = new GitHubReleaseUpdateService(new StubHttpMessageHandler(_ =>
            JsonResponse(CreateReleaseJson("v1.0.0", "RandomAndEverywhereInstaller.exe", 42, new string('B', 64)))));

        var update = service.CheckForUpdateAsync(
                new Version(1, 0, 0),
                "RandomAndEverywhereInstaller.exe",
                CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        True(update is null, "The installed release must not be downloaded again.");
    }

    private static void GitHubUpdaterVerifiesDownloadedDigest()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var payload = Encoding.UTF8.GetBytes("verified executable fixture");
            var hash = Convert.ToHexString(SHA256.HashData(payload));
            using var service = new GitHubReleaseUpdateService(new StubHttpMessageHandler(request =>
            {
                if (request.RequestUri!.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonResponse(CreateReleaseJson("v1.1.0", "RandomAndEverywhereCompanion.exe", payload.Length, hash));
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(payload)
                };
            }));

            var update = service.CheckForUpdateAsync(new Version(1, 0, 0), "RandomAndEverywhereCompanion.exe", CancellationToken.None)
                .GetAwaiter().GetResult()!;
            var path = service.DownloadAsync(update, root, null, CancellationToken.None)
                .GetAwaiter().GetResult();

            True(File.Exists(path), "The verified executable should be committed to disk.");
            True(File.ReadAllBytes(path).SequenceEqual(payload), "The downloaded executable bytes must be preserved.");
            False(File.Exists(path + ".partial"), "The partial file must be removed after verification.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string CreateReleaseJson(string tag, string assetName, long size, string hash) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft = false,
            prerelease = false,
            assets = new[]
            {
                new
                {
                    name = assetName,
                    size,
                    browser_download_url = $"https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/download/{tag}/{assetName}",
                    digest = $"sha256:{hash}"
                }
            }
        });

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void CreateZip(string path, IReadOnlyDictionary<string, string> entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var pair in entries)
        {
            var entry = archive.CreateEntry(pair.Key, CompressionLevel.Fastest);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(pair.Value);
        }
    }

    private static string CreateAndrewJson(string missionVersion, string devVersion, string devType) =>
        $$"""
        {
          "macros": {
            "version check": [
              { "set": { "local": "MISSION_VERSION" }, "value": "{{missionVersion}}" },
              { "set": { "local": "DEV_VERSION" }, "value": "{{devVersion}}" },
              { "set": { "local": "DEV_TYPE" }, "value": "{{devType}}" },
              { "set": { "local": "MINIMUM_VERSION" }, "value": 479 }
            ]
          }
        }
        """;

    private static Dictionary<string, JsonDocument> LoadLocalizationDocuments()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Localization");
        var files = Directory.GetFiles(directory, "*.json");
        Equal(5, files.Length);
        return files.ToDictionary(
            path => Path.GetFileNameWithoutExtension(path),
            path => JsonDocument.Parse(File.ReadAllText(path)),
            StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ReadValues(JsonDocument document) =>
        document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetString() ?? string.Empty);

    private static void True(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void False(bool value, string message) => True(!value, message);

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
        }
    }

    [GeneratedRegex(@"\{\d+(?:[^}]*)?\}")]
    private static partial Regex PlaceholderRegex();

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }
}
