using RandomEverywhereInstaller.Core.Models;

namespace RandomEverywhereInstaller.Core.Companion;

public sealed record AppChangelogReceipt(string Installed = "", string Notes = "", string Pending = "", string PendingNotes = "");

public enum CompanionAudioMode { Recorded, Synthetic }

/// <summary>Shared paths and preferences; each audio mode retains its own choices.</summary>
public sealed class CompanionSettings
{
    public string Culture { get; set; } = "en-US";
    public SimulatorType Simulator { get; set; } = SimulatorType.Msfs2024;
    public string CommunityPath { get; set; } = string.Empty;
    public string AudioStoragePath { get; set; } = string.Empty;
    public string DataStoragePath { get; set; } = string.Empty;
    public List<string> PreviousDataStoragePaths { get; set; } = [];
    public List<string> PreviousAudioStoragePaths { get; set; } = [];
    public CompanionAudioMode AudioMode { get; set; } = CompanionAudioMode.Recorded;
    public string WorkFolderPath { get; set; } = string.Empty;
    /// <summary>Location of the last explicitly exported snapshot, never a live log destination.</summary>
    public string SavedDiagnosticLogPath { get; set; } = string.Empty;
    public string MainPage { get; set; } = "Audio";
    public AppChangelogReceipt? Changelog { get; set; }
    public string PinnedApplicationBuild { get; set; } = string.Empty;
    public string PendingApplicationPin { get; set; } = string.Empty;
    // Release level followed for program updates: stable, candidate or alpha.
    public string ReleaseRing { get; set; } = "stable";
    public bool WelcomeShown { get; set; }
    public Dictionary<string, string> StartupProfileFolders { get; set; } = [];

    // Voice commands for the mission buttons (push to talk). Off until the user turns them on and confirms the microphone consent.
    public bool SpeechEnabled { get; set; }
    public bool SpeechConsent { get; set; }
    public string SpeechLanguage { get; set; } = "EN";
    /// <summary>"key" (virtual-key code in <see cref="PttVk"/>), "joy" (<see cref="PttDevice"/> and <see cref="PttButton"/>) or "none".</summary>
    public string PttKind { get; set; } = "key";
    public int PttVk { get; set; } = 0xA3;
    public int PttDevice { get; set; }
    public int PttButton { get; set; }
    public string PttName { get; set; } = "Right Ctrl";
    /// <summary>False until the user picks a language with the flag: the Windows display language is used until then.</summary>
    public bool CultureChosen { get; set; }
    /// <summary>The guided first-run setup was finished or skipped.</summary>
    public bool SetupCompleted { get; set; }
    /// <summary>Connect to the simulator by itself when the program starts.</summary>
    public bool AutoConnect { get; set; } = true;
    public bool TrayIcon { get; set; } = true;
    /// <summary>The X of the window hides the program in the notification area instead of closing it (needs the tray icon).</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Only when the program was started by the simulator (--from-msfs): start in the notification area.</summary>
    public bool StartMinimized { get; set; } = true;
    /// <summary>Only when the program was started by the simulator (--from-msfs): close with it.</summary>
    public bool ExitWithSim { get; set; } = true;
    /// <summary>Looks every two minutes, with MSFS closed, for sound.xml entries the installed voice packs still need.</summary>
    public bool SoundAutoCheck { get; set; } = true;
    /// <summary>Looks for updates by itself when the program starts; the Updates page always checks on demand.</summary>
    public bool UpdateAutoCheck { get; set; } = true;
    /// <summary>Optional folder holding a backup copy of the next program build (latest.json and the files it lists); empty, missing or without a newer build is ignored silently.</summary>
    public string UpdateBackupFolder { get; set; } = string.Empty;
    /// <summary>Automatically prune orphaned synthetic audio cache entries on startup.</summary>
    public bool AutoPruneCache { get; set; } = true;
    /// <summary>Earlier versions kept one screen language; it is read once and moved into <see cref="MissionCopyLanguages"/>.</summary>
    public string MissionTextLanguage { get; set; } = "EN";
    /// <summary>Two-letter codes of the languages the user wants a clone of the mission in (IT, DE, FR...). The program builds and updates every one of them.</summary>
    public string[] MissionCopyLanguages { get; set; } = [];
    /// <summary>Git blob hash of the train.json the program last installed; a local file with another hash was edited by the user.</summary>
    public string TrainScriptSha { get; set; } = string.Empty;
    /// <summary>Capture device name; empty is the Windows default microphone.</summary>
    public string SpeechMicDevice { get; set; } = string.Empty;
    /// <summary>Microphone volume in percent (25 to 400).</summary>
    public int SpeechMicVolume { get; set; } = 100;
    public bool SpeechAutoVolume { get; set; } = true;
    /// <summary>Windows speech recognizer by culture name (en-GB, it-IT...); empty lets the program choose the main one of the language.</summary>
    public string SpeechCulture { get; set; } = string.Empty;
    /// <summary>How sure the recognizer must be before a phrase counts, in percent (30 to 95); a single word needs 8 points more.</summary>
    public int SpeechMinConfidence { get; set; } = 80;
    /// <summary>The voice command recognizer: empty or "windows" (built in), "whisper" or "vosk" (local models the user adds).</summary>
    public string SpeechEngine { get; set; } = string.Empty;
    /// <summary>How many commands the voice print engine has trained, and how many are new or changed since (the dot); kept so the buttons are right before the runtime answers.</summary>
    public int SpeechTrainedCommands { get; set; }
    public int SpeechTrainingNews { get; set; }
    /// <summary>The Whisper model: "tiny" (smaller, faster) or "base" (more accurate).</summary>
    public string SpeechWhisperModel { get; set; } = "base";
}

public static class CompanionAudioPolicy
{
    public static bool ShouldPlayCounter(double? previous, double current) =>
        previous is double baseline && double.IsFinite(baseline) &&
        double.IsFinite(current) && current > baseline;

    public static bool AllowsSynthesizedSpeech(CompanionAudioMode mode) => mode == CompanionAudioMode.Synthetic;
}
