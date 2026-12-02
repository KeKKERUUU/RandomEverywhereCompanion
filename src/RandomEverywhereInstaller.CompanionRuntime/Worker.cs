// Headless voice runtime. The WPF companion owns navigation, consent and installation.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using RandomEverywhereInstaller.Storage;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CompanionRuntime.Tests")]

namespace HPGMissionCompanion
{
    internal sealed class RuntimePreferences
    {
        public string Mode = "recorded";
        public string CommunityPath = "";
        public string RecordedPack = "";
        public string RecordedDevice = "";
        public int RecordedVolume = 80;
        public int DispatchAlertLevel = 100;
        public bool RecordedMasterMuted;
        public List<string> RecordedMuted = new List<string>();
        public List<string> RecordedRadioEffects = new List<string>();
        public RecordedPackRegistry RecordedLibrary = new RecordedPackRegistry();
    }

    internal static class Worker
    {
        static readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        static readonly RandomEverywhereInstaller.Diagnostics.BoundedLogBuffer logs = new RandomEverywhereInstaller.Diagnostics.BoundedLogBuffer(150, 65536, 4096);
        // Messages are counted so the application can build the whole-session log from the short tail each snapshot carries (the tail alone lasts about four minutes).
        static readonly object logSync = new object();
        static long logCount;
        static RuntimePreferences preferences;
        static Server server;
        static bool running;
        static bool shutdown;
        static List<CatalogVoice> catalog;
        static StreamWriter reply;
        static DateTime lastProgress;
        static RandomEverywhereInstaller.Diagnostics.DiagnosticRecovery recovery;
        static WorkerDiagnosticTransport diagnosticTransport;
        static string PreferencePath { get { return Path.Combine(Ctx.BaseDir, "runtime-preferences.json"); } }

        [STAThread]
        static int Main(string[] args)
        {
            try { if (args.Length == 2 && args[0] == "--speech-recognition") return SpeechRecognitionProcess.RunChild(args[1]); return Run(args); }
            catch (Exception error) { Log("[ERROR] Worker startup: " + error); FinishRecovery(); return 1; }
        }
        static int Run(string[] args)
        {
            if ((args.Length != 3 && args.Length != 4 && args.Length != 5) || !args[0].StartsWith("RECompanion-", StringComparison.Ordinal)) return 2;
            int parentId;
            if (!int.TryParse(args[2], out parentId)) return 2;
            if (Environment.GetEnvironmentVariable("RE_DIAGNOSTIC_TRANSPORT") == "1")
            {
                // Establish local fallback before opening transport handles: an
                // initialization failure must still be captured in the worker.
                RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.EnableAutomaticErrors(Environment.GetEnvironmentVariable("RE_ERROR_REPORT_ROOT"), RandomEverywhereInstaller.Diagnostics.DiagnosticSource.Worker);
                diagnosticTransport = new WorkerDiagnosticTransport(Console.In,
                    new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false), 65536) { AutoFlush = false });
                Log("[INFO] Worker diagnostic session started.");
            }
            Ctx.BaseDir = Path.GetFullPath(args[1]);
            if (args.Length >= 4 && !string.IsNullOrWhiteSpace(args[3])) Ctx.BackupDir = Path.GetFullPath(args[3]);
            if (args.Length == 5)
            {
                recovery = new RandomEverywhereInstaller.Diagnostics.DiagnosticRecovery(args[4], RandomEverywhereInstaller.Diagnostics.DiagnosticSource.Worker,
                    () => "[Worker]\n" + logs.ToString());
                recovery.Start();
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    Log("[ERROR] Unhandled worker error: " + e.ExceptionObject);
                    FinishRecovery();
                };
            }
            CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
            Ctx.Log = Log;
            Ctx.Settings = Settings.Load(Ctx.SettingsPath);
            Ctx.CrewProfileChange = SwitchCrewFromSim;
            preferences = File.Exists(PreferencePath) ? json.Deserialize<RuntimePreferences>(File.ReadAllText(PreferencePath)) : new RuntimePreferences();
            preferences = preferences ?? new RuntimePreferences();
            NewDispatchAlerts.Level = Math.Max(0, Math.Min(100, preferences.DispatchAlertLevel));
            preferences.RecordedLibrary = preferences.RecordedLibrary ?? new RecordedPackRegistry();
            preferences.RecordedLibrary.Files = preferences.RecordedLibrary.Files ?? new List<string>();
            preferences.RecordedLibrary.Hidden = preferences.RecordedLibrary.Hidden ?? new List<string>();
            preferences.RecordedMuted = preferences.RecordedMuted ?? new List<string>();
            preferences.RecordedRadioEffects = preferences.RecordedRadioEffects ?? new List<string>();
            Ctx.AudioDir = string.IsNullOrEmpty(Ctx.Settings.AudioFolder) ? Path.Combine(Ctx.BaseDir, "audio") : Ctx.Settings.AudioFolder;
            Directory.CreateDirectory(Ctx.AudioDir);
            EnsureBasePack();
            VoicePacks.Refresh();
            VoiceLibrary.Refresh();
            Ctx.Player = new Player();
            // the feedback sounds of the push to talk follow the output and the volume of the voices in use
            PttFeedback.Master = () => preferences.Mode == "recorded" ? (preferences.RecordedMasterMuted ? 0 : preferences.RecordedVolume) : Ctx.Settings.MasterVolume;
            PttFeedback.Device = () => WaveOutDevices.Resolve(preferences.Mode == "recorded" ? preferences.RecordedDevice : Ctx.Settings.AudioOut.HeadsetDevice);
            PttFeedback.EnsureFiles();
            SpeechController.SpeakRefused = text => { if (running && preferences.Mode == "synthetic") Ctx.Player.EnqueueText("<actor2>" + text, false, 5); };
            var watchdog = new Thread(delegate ()
            {
                while (!shutdown)
                {
                    try { using (var parent = Process.GetProcessById(parentId)) if (parent.HasExited) break; }
                    catch (ArgumentException) { break; }
                    Thread.Sleep(2000);
                }
                if (!shutdown) { SpeechController.Stop(); Stop(); PiperEngine.StopAll(); FinishRecovery(); Environment.Exit(0); }
            });
            watchdog.IsBackground = true; watchdog.Start();
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            try
            {
                // Overlapped handle: a synchronous one serializes every call on it, so an answer written by the speech lane would wait for the next request that the reading thread is blocked on.
                using (var pipe = new NamedPipeServerStream(args[0], PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 8192, 8192, security))
                {
                    pipe.WaitForConnection();
                    using (var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, true))
                    using (reply = new StreamWriter(pipe, new UTF8Encoding(false), 8192, true) { AutoFlush = true })
                    {
                        // Two lanes (issue 149 C03): the speech requests run on their own thread, so a speech request that hangs or takes long never holds back
                        // the state poll that carries the log and the mission snapshot. Every request carries an Id that the answers repeat.
                        using (var speechQueue = new System.Collections.Concurrent.BlockingCollection<Dictionary<string, object>>())
                        {
                            var speechLane = new Thread(delegate ()
                            {
                                try { foreach (var request in speechQueue.GetConsumingEnumerable()) Serve(request); }
                                catch (ObjectDisposedException) { }
                                catch (InvalidOperationException) { }
                            });
                            speechLane.IsBackground = true; speechLane.Start();
                            while (!shutdown)
                            {
                                var line = reader.ReadLine();
                                if (line == null) break;
                                if (line.Length > 1024 * 1024) throw new InvalidDataException("Runtime command too large.");
                                Dictionary<string, object> request;
                                try { request = json.Deserialize<Dictionary<string, object>>(line); }
                                catch (Exception ex) { Log("[ERROR] " + ex); Send(new { Type = "result", Id = 0, Success = false, Error = ex.Message }); continue; }
                                if (IsSpeechLane(Convert.ToString(request["Command"]))) speechQueue.Add(request);
                                else Serve(request);
                            }
                            speechQueue.CompleteAdding();
                            speechLane.Join(3000); // the queue is not disposed under the thread that still reads it
                        }
                    }
                }
                return 0;
            }
            catch (Exception ex) { Log("[ERROR] IPC: " + ex); return 1; }
            finally { shutdown = true; SpeechCalibrationService.Cancel(); SpeechController.Stop(); Stop(); PiperEngine.StopAll(); FinishRecovery(); }
        }

        // Mirrors the host: the speech requests that only read state are served at once by the main lane (same list as CompanionRuntimeClient.SpeechReads).
        static readonly HashSet<string> speechReads = new HashSet<string> { "speech-state", "speech-capabilities", "speech-bridge-capabilities", "speech-models", "speech-phrases", "speech-calibration-status", "speech-training-status" };
        static bool IsSpeechLane(string command) { return command.StartsWith("speech-", StringComparison.Ordinal) && !speechReads.Contains(command); }
        [ThreadStatic] static int currentId;
        static int lastId;
        static readonly object replyLock = new object();
        static void Send(object message) { lock (replyLock) reply.WriteLine(json.Serialize(message)); }
        static void Serve(Dictionary<string, object> request)
        {
            int id = request.ContainsKey("Id") ? Convert.ToInt32(request["Id"]) : 0;
            currentId = id; lastId = id;
            try
            {
                var data = Dispatch(Convert.ToString(request["Command"]), request.ContainsKey("Payload") ? request["Payload"] as Dictionary<string, object> : null);
                Send(new { Type = "result", Id = id, Success = true, Data = data });
            }
            catch (Exception ex) { Log("[ERROR] " + ex); try { Send(new { Type = "result", Id = id, Success = false, Error = ex.Message }); } catch (IOException) { } }
        }

        static void FinishRecovery()
        {
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Transcript.FlushFinalAsync().GetAwaiter().GetResult();
            diagnosticTransport?.Finish(); diagnosticTransport = null;
            var current = Interlocked.Exchange(ref recovery, null);
            if (current == null) return;
            try { current.FlushFinalAsync().GetAwaiter().GetResult(); }
            finally { current.Dispose(); }
        }

        // The base pack and the German translation that ship with the program: installed when missing, replaced when the shipped one is newer.
        static void EnsureBasePack()
        {
            Directory.CreateDirectory(VoicePacks.Dir);
            EnsureShippedPack("EN");
            EnsureShippedPack("DE");
        }

        static void EnsureShippedPack(string name)
        {
            var path = Path.Combine(VoicePacks.Dir, name + ".xml");
            var old = File.Exists(path) ? VoicePacks.Load(path) : null;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("VoicePacks." + name + ".xml"))
            {
                if (resource == null) return;
                var temporary = path + ".new";
                using (var output = File.Create(temporary)) resource.CopyTo(output);
                var incoming = VoicePacks.Load(temporary);
                if (old == null || !old.Usable || incoming.Version > old.Version)
                {
                    if (File.Exists(path))
                    {
                        Directory.CreateDirectory(VoicePacks.ObsoleteDir);
                        RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(path, Path.Combine(VoicePacks.ObsoleteDir, name + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".xml"));
                        File.Delete(path);
                    }
                    File.Move(temporary, path);
                }
                else File.Delete(temporary);
            }
        }

        static string Text(Dictionary<string, object> payload, string key, string fallback)
        { return payload != null && payload.ContainsKey(key) ? Convert.ToString(payload[key]) : fallback; }
        static int Number(Dictionary<string, object> payload, string key, int fallback)
        { return payload != null && payload.ContainsKey(key) ? Convert.ToInt32(payload[key]) : fallback; }
        static bool Flag(Dictionary<string, object> payload, string key, bool fallback)
        { return payload != null && payload.ContainsKey(key) ? Convert.ToBoolean(payload[key]) : fallback; }

        internal static object Dispatch(string command, Dictionary<string, object> payload)
        {
            if (SpeechCalibrationService.Running && (command == "speech-model-install" || command == "speech-model-remove" || command == "speech-test" || command == "speech-dictate"))
                throw new InvalidOperationException("Finish or cancel personal calibration first.");
            switch (command)
            {
                case "speech-calibration-begin": return SpeechCalibrationService.Begin(payload);
                case "speech-calibration-record": return SpeechCalibrationService.Record();
                case "speech-calibration-save": return SpeechCalibrationService.Save();
                case "speech-calibration-cancel": return SpeechCalibrationService.Cancel();
                case "speech-calibration-delete": return SpeechCalibrationService.Delete();
                case "speech-calibration-status": return SpeechCalibrationService.Status();
                case "speech-mic-monitor": return SpeechController.Monitor(payload);
                case "speech-training-status": return SpeechTraining.Status(payload);
                case "speech-training-record": return SpeechTraining.Record(payload);
                case "speech-training-delete": return SpeechTraining.Delete(payload);
                case "speech-training-cancel": SpeechTraining.Cancel(); return new { Ok = true };
                case "speech-capabilities": return SpeechController.Capabilities();
                case "speech-models": return SpeechModels.Status();
                case "speech-model-install":
                {
                    CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
                    var modelEntry = SpeechModels.Find(Text(payload, "Id", ""));
                    if (modelEntry == null) throw new InvalidDataException("Unknown speech model.");
                    EnsureDownloadSpace(modelEntry.Size);
                    SpeechModels.Install(modelEntry, Progress);
                    return SpeechModels.Status();
                }
                case "speech-model-remove":
                {
                    var removeEntry = SpeechModels.Find(Text(payload, "Id", ""));
                    if (removeEntry == null) throw new InvalidDataException("Unknown speech model.");
                    SpeechModels.Remove(removeEntry);
                    return SpeechModels.Status();
                }
                case "speech-bridge-capabilities": return SpeechController.State();
                case "speech-state": return SpeechController.State();
                case "speech-start": SpeechController.Start(payload); return SpeechController.State();
                case "speech-stop": SpeechController.Stop(); return SpeechController.State();
                case "speech-ptt": SpeechController.HostPtt(Flag(payload, "Down", false)); return SpeechController.State();
                case "speech-binding": SpeechController.SetBinding(payload); return SpeechController.State();
                // Issue 151: the push to talk sounds do not depend on the voice commands
                case "ptt-sounds-start": PttSoundsWatcher.Start(payload); return new { Running = PttSoundsWatcher.Running };
                case "ptt-sounds-stop": PttSoundsWatcher.Stop(); return new { Running = PttSoundsWatcher.Running };
                case "speech-mic": SpeechController.SetMic(payload); return SpeechController.State();
                case "mission-latest":
                    // The newest published mission build, told to the mission (it shows its notice of a new version when this is higher than the one it runs).
                    SimLink.Publish(Updates.VarLatestMajor, Math.Max(0, Number(payload, "Major", 0)));
                    SimLink.Publish(Updates.VarLatestMinor, Math.Max(0, Number(payload, "Minor", 0)));
                    return new { Major = Number(payload, "Major", 0), Minor = Number(payload, "Minor", 0) };
                case "speech-phrases": return SpeechExtraPhrases.Describe(Text(payload, "Language", "EN"));
                case "speech-phrase-add": return SpeechExtraPhrases.Add(Text(payload, "Language", "EN"), Text(payload, "Action", ""), Text(payload, "Phrase", ""));
                case "speech-phrase-remove": return new { Removed = SpeechExtraPhrases.Remove(Text(payload, "Language", "EN"), Text(payload, "Action", ""), Text(payload, "Phrase", "")) };
                case "speech-dictate": return SpeechController.Dictate(payload);
                case "speech-test": return SpeechController.TestPhrase(payload);
                case "speech-learn": return SpeechController.Learn(Number(payload, "Seconds", 10));
                case "ptt-options":
                    // read (no payload) or change the feedback sounds of the push to talk; they belong to the settings profile
                    if (payload != null && payload.Count > 0)
                    {
                        var ptt = Ctx.Settings.Ptt;
                        ptt.Enabled = Flag(payload, "Enabled", ptt.Enabled);
                        ptt.Press = Text(payload, "Press", ptt.Press);
                        ptt.Release = Text(payload, "Release", ptt.Release);
                        ptt.Squelch = Flag(payload, "Squelch", ptt.Squelch);
                        ptt.Volume = Number(payload, "Volume", ptt.Volume);
                        ptt.Sidetone = Flag(payload, "Sidetone", ptt.Sidetone);
                        ptt.SidetoneVolume = Number(payload, "SidetoneVolume", ptt.SidetoneVolume);
                        ptt.AckTones = Flag(payload, "AckTones", ptt.AckTones);
                        ptt.NackTones = Flag(payload, "NackTones", ptt.NackTones);
                        ptt.Normalize(); Save();
                    }
                    return PttSnapshot();
                case "ptt-test": PttFeedback.Preview(Text(payload, "Kind", "")); return PttSnapshot();
                case "state": return Snapshot(false);
                case "crew-presets":
                    var crewLibrary = new NamedCrewLibrary(Ctx.BaseDir);
                    var crewOperation = Text(payload, "Operation", "list");
                    if (crewOperation != "list" && running) throw new InvalidOperationException("Stop the audio session before managing crew presets.");
                    var crewName = Text(payload, "Name", "");
                    switch (crewOperation)
                    {
                        case "list": break;
                        case "save": crewLibrary.Save(crewName, Ctx.Settings, Flag(payload, "Confirmed", false)); break;
                        case "rename": crewLibrary.Rename(crewName, Text(payload, "NewName", ""), false); break;
                        case "duplicate": crewLibrary.Rename(crewName, Text(payload, "NewName", ""), true); break;
                        case "delete":
                            if (!Flag(payload, "Confirmed", false)) throw new InvalidOperationException("Confirm crew preset deletion first.");
                            crewLibrary.Delete(crewName); break;
                        case "load":
                            Ctx.Settings = crewLibrary.Apply(crewName, Ctx.Settings, Ctx.Voices, Ctx.SettingsPath);
                            if (preferences.Mode == "synthetic") Say.ApplySettings();
                            break;
                        default: throw new InvalidOperationException("Unknown crew preset operation.");
                    }
                    return new { Presets = crewLibrary.Read().Presets.Select(p => new { p.Name, p.Language, MatchesCurrent = crewLibrary.Matches(p, Ctx.Settings) }).ToArray(), State = Snapshot() };
                case "crew-profile":
                    // Index 1..5 makes that crew the live one; Fill copies the live crew into the other four (the first setup starts with five equal crews).
                    var fillCrew = Flag(payload, "Fill", false);
                    var crewIndex = (int)Number(payload, "Index", Ctx.Settings.ActiveCrewProfile);
                    if ((fillCrew || crewIndex != Ctx.Settings.ActiveCrewProfile) && running)
                        throw new InvalidOperationException("Stop the audio session before choosing a crew.");
                    Ctx.Settings = CrewProfileSwitch.Apply(Ctx.Settings, crewIndex, Ctx.Voices, Ctx.SettingsPath, fillCrew);
                    if (preferences.Mode == "synthetic") Say.ApplySettings();
                    return Snapshot();
                case "scan":
                    if (running) throw new InvalidOperationException("Stop the audio session before scanning packs.");
                    preferences.CommunityPath = Text(payload, "CommunityPath", preferences.CommunityPath);
                    ReloadRecorded();
                    VoicePacks.Refresh(); Save(); return Snapshot();
                case "configure":
                    var nextMode = Text(payload, "Mode", preferences.Mode);
                    if (nextMode != "recorded" && nextMode != "synthetic") throw new InvalidDataException("Unknown audio mode.");
                    // Preview playback also belongs to the previous configuration.
                    Stop();
                    preferences.Mode = nextMode;
                    // Shared waypoint revision is independent of recorded/synthetic audio mode.
                    SimLink.Publish("L:HMC_DATA_REV", Math.Max(0, Number(payload, "WorldDataRevision", 0)));
                    preferences.RecordedVolume = Math.Max(0, Math.Min(100, Number(payload, "RecordedVolume", preferences.RecordedVolume)));
                    preferences.RecordedMasterMuted = Flag(payload, "RecordedMasterMuted", preferences.RecordedMasterMuted);
                    preferences.RecordedDevice = Text(payload, "RecordedDevice", preferences.RecordedDevice);
                    preferences.RecordedPack = Text(payload, "RecordedPack", preferences.RecordedPack);
                    if (payload.ContainsKey("RecordedMuted"))
                        preferences.RecordedMuted = RuntimePayload.Array(payload, "RecordedMuted").Select(Convert.ToString).ToList();
                    RecordedAudio.Muted.Clear();
                    foreach (var muted in preferences.RecordedMuted) RecordedAudio.Muted.Add(muted);
                    if (payload.ContainsKey("RecordedRadioEffects"))
                        preferences.RecordedRadioEffects = RuntimePayload.Array(payload, "RecordedRadioEffects").Select(Convert.ToString).ToList();
                    RecordedAudio.RadioEffectPacks.Clear();
                    foreach (var pack in preferences.RecordedRadioEffects) RecordedAudio.RadioEffectPacks.Add(pack);
                    RecordedAudio.Selected = RecordedAudio.Packs.FirstOrDefault(p => p.File == preferences.RecordedPack);
                    RecordedAudio.Device = WaveOutDevices.Resolve(preferences.RecordedDevice);
                    RecordedAudio.SetVolume(preferences.RecordedVolume);
                    RecordedAudio.SetMuted(preferences.RecordedMasterMuted);
                    Ctx.Settings.MasterVolume = Number(payload, "SyntheticVolume", Ctx.Settings.MasterVolume);
                    Ctx.Settings.DefaultLanguage = Text(payload, "Language", Ctx.Settings.DefaultLanguage);
                    SimLink.PublishVoiceLanguage(Ctx.Settings.DefaultLanguage);
                    Ctx.Settings.BridgePack = Text(payload, "TextPack", Ctx.Settings.BridgePack);
                    Ctx.Settings.AutoAudioInhibit = Flag(payload, "AudioInhibit", Ctx.Settings.AutoAudioInhibit);
                    Ctx.Settings.AudioOut.HeadsetDevice = Text(payload, "HeadsetDevice", Ctx.Settings.AudioOut.HeadsetDevice);
                    Ctx.Settings.AudioOut.ExternalDevice = Text(payload, "ExternalDevice", Ctx.Settings.AudioOut.ExternalDevice);
                    Ctx.Settings.AudioOut.HeadsetLevel = Number(payload, "HeadsetLevel", Ctx.Settings.AudioOut.HeadsetLevel);
                    Ctx.Settings.AudioOut.ExternalLevel = Number(payload, "ExternalLevel", Ctx.Settings.AudioOut.ExternalLevel);
                    Ctx.Settings.AudioOut.NotifyLevel = Number(payload, "NotifyLevel", Ctx.Settings.AudioOut.NotifyLevel);
                    preferences.DispatchAlertLevel = Math.Max(0, Math.Min(100, Number(payload, "DispatchAlertLevel", preferences.DispatchAlertLevel)));
                    NewDispatchAlerts.Level = preferences.DispatchAlertLevel;
                    Ctx.Settings.UseMissionVolumes = Flag(payload, "MissionVolumes", Ctx.Settings.UseMissionVolumes);
                    Ctx.Settings.Radio.Quality = Text(payload, "RadioQuality", Ctx.Settings.Radio.Quality);
                    Ctx.Settings.Radio.Beep = Text(payload, "RadioBeep", Ctx.Settings.Radio.Beep);
                    Ctx.Settings.Radio.NoiseLevel = Number(payload, "RadioNoise", Ctx.Settings.Radio.NoiseLevel);
                    Ctx.Settings.Radio.BeepLevel = Number(payload, "BeepLevel", Ctx.Settings.Radio.BeepLevel);
                    Ctx.Settings.Radio.Tail = Flag(payload, "RadioTail", Ctx.Settings.Radio.Tail);
                    Ctx.Settings.Radio.RadioNoiseLevel = Number(payload, "CrewRadioNoise", Ctx.Settings.Radio.RadioNoiseLevel);
                    Ctx.Settings.Radio.ExtRadioNoiseLevel = Number(payload, "ExtRadioNoise", Ctx.Settings.Radio.ExtRadioNoiseLevel);
                    Ctx.Settings.Radio.AmbientOn = Flag(payload, "AmbientOn", Ctx.Settings.Radio.AmbientOn);
                    Ctx.Settings.Radio.AmbientLevel = Number(payload, "AmbientLevel", Ctx.Settings.Radio.AmbientLevel);
                    Ctx.Settings.Radio.ExtQuality = Text(payload, "ExtRadioQuality", Ctx.Settings.Radio.ExtQuality);
                    Ctx.Settings.Radio.ExtBeep = Text(payload, "ExtRadioBeep", Ctx.Settings.Radio.ExtBeep);
                    Ctx.Settings.Radio.ExtBeepLevel = Number(payload, "ExtBeepLevel", Ctx.Settings.Radio.ExtBeepLevel);
                    Ctx.Settings.Radio.ExtTail = Flag(payload, "ExtRadioTail", Ctx.Settings.Radio.ExtTail);
                    Ctx.Settings.Variety = Text(payload, "Variety", Ctx.Settings.Variety);
                    Ctx.Settings.Names = Text(payload, "Names", Ctx.Settings.Names);
                    Ctx.Settings.CallSignMode = Text(payload, "CallSignMode", Ctx.Settings.CallSignMode);
                    Ctx.Settings.CallSign = Text(payload, "CallSign", Ctx.Settings.CallSign);
                    Ctx.Settings.OverlapMode = Math.Max(0, Math.Min(2, Number(payload, "OverlapMode", Ctx.Settings.OverlapMode < 0 ? 1 : Ctx.Settings.OverlapMode)));
                    Ctx.Settings.OverlapLanes = Ctx.Settings.OverlapMode != 0;
                    Ctx.Settings.AttenCamInside = Math.Max(0, Math.Min(40, Number(payload, "AttenCamInside", Ctx.Settings.AttenCamInside)));
                    Ctx.Settings.AttenCamOutside = Math.Max(0, Math.Min(40, Number(payload, "AttenCamOutside", Ctx.Settings.AttenCamOutside)));
                    Ctx.Settings.ReadyAnnounce = Flag(payload, "ReadyAnnounce", Ctx.Settings.ReadyAnnounce);
                    Ctx.Settings.SharedAutoSync = Flag(payload, "SharedAutoSync", Ctx.Settings.SharedAutoSync);
                    Ctx.Settings.SharedDbPatch = Flag(payload, "SharedDbPatch", Ctx.Settings.SharedDbPatch);
                    if (payload.ContainsKey("CrewNames"))
                    {
                        var names = payload["CrewNames"] as Dictionary<string, object>;
                        Ctx.Settings.CrewNames = new Dictionary<string, string>();
                        if (names != null)
                            foreach (var pair in names)
                            {
                                var typed = Convert.ToString(pair.Value);
                                if (!string.IsNullOrWhiteSpace(typed)) Ctx.Settings.CrewNames[pair.Key] = typed.Trim();
                            }
                    }
                    Ctx.Settings.Normalize(); Save();
                    if (preferences.Mode == "synthetic") Say.ApplySettings();
                    return Snapshot();
                case "recorded-radio-effects":
                    preferences.RecordedRadioEffects = RuntimePayload.Array(payload, "Packs").Select(Convert.ToString).ToList();
                    RecordedAudio.RadioEffectPacks.Clear();
                    foreach (var pack in preferences.RecordedRadioEffects) RecordedAudio.RadioEffectPacks.Add(pack);
                    SavePreferences();
                    return new { Packs = preferences.RecordedRadioEffects };
                case "recorded-volume":
                    preferences.RecordedVolume = Math.Max(0, Math.Min(100, Number(payload, "Volume", preferences.RecordedVolume)));
                    preferences.RecordedMasterMuted = Flag(payload, "Muted", preferences.RecordedMasterMuted);
                    RecordedAudio.SetVolume(preferences.RecordedVolume);
                    RecordedAudio.SetMuted(preferences.RecordedMasterMuted);
                    SavePreferences();
                    return new { Volume = preferences.RecordedVolume, Muted = preferences.RecordedMasterMuted };
                case "recorded-register":
                    RequireRecordedLibraryIdle();
                    var paths = RuntimePayload.Array(payload, "Paths");
                    if (paths.Length == 0) throw new InvalidDataException("Select at least one recorded XML pack.");
                    preferences.RecordedLibrary.Register(paths.Select(Convert.ToString));
                    preferences.RecordedPack = Path.GetFullPath(Convert.ToString(paths[0]));
                    ReloadRecorded(); SavePreferences(); return Snapshot();
                case "recorded-forget":
                    RequireRecordedLibraryIdle();
                    var forgotten = Text(payload, "Path", "");
                    if (!RecordedAudio.Packs.Any(p => p.File.Equals(forgotten, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Select a registered recorded pack first.");
                    preferences.RecordedLibrary.Forget(forgotten);
                    if (preferences.RecordedPack.Equals(forgotten, StringComparison.OrdinalIgnoreCase)) preferences.RecordedPack = "";
                    ReloadRecorded(); SavePreferences(); return Snapshot();
                case "recorded-reload":
                    RequireRecordedLibraryIdle();
                    ReloadRecorded(); SavePreferences(); return Snapshot();
                case "recorded-preview":
                    var selectedSound = RecordedAudio.ResolvePreview(preferences.Mode, RecordedAudio.Selected, Number(payload, "Id", -1));
                    RecordedAudio.Play(selectedSound, preview: true);
                    return Snapshot();
                case "actors":
                    var language = Text(payload, "Language", Ctx.Settings.DefaultLanguage);
                    if (LangInfo.ByCode(language) == null) throw new InvalidDataException("Unsupported voice language.");
                    var actors = RuntimePayload.Array(payload, "Actors");
                    foreach (var raw in actors)
                    {
                        var row = raw as Dictionary<string, object>;
                        var actor = Number(row, "Actor", 1);
                        if (actor < 1 || actor > Actors.Count) throw new InvalidDataException("Invalid actor.");
                        var setting = Ctx.Settings.Get(language, actor);
                        setting.Voice = Text(row, "Voice", "");
                        setting.Speed = Math.Max(0.5, Math.Min(3, Convert.ToDouble(row["Speed"])));
                        setting.Random = Actors.CanDraw(actor) && Flag(row, "Random", setting.Random);
                        if (row.ContainsKey("Pool")) setting.Pool = RuntimePayload.Array(row, "Pool").Select(Convert.ToString).Distinct().ToList();
                    }
                    VoiceDraw.Reset(); Save(); return Snapshot();
                case "start": Start(); return Snapshot();
                case "stop": Stop(); return Snapshot();
                case "test-voice":
                    {
                        // The random voices window: the voice selected in the list says a sample sentence, so that the voices of a pool can be heard (the vote of the old program, 2026-10-16).
                        var testId = Text(payload, "VoiceId", "");
                        var testLang = LangInfo.ByCode(Text(payload, "Language", "EN"));
                        var testVoice = VoiceLibrary.ById(Ctx.Voices, testId);
                        if (testVoice == null || testLang == null) throw new InvalidOperationException("This voice is not available to test.");
                        Ctx.Player.EnqueueTest("<" + testLang.Code + ">" + string.Format(testLang.Sample, Text(payload, "Name", "")), testVoice);
                        return Snapshot();
                    }
                case "test-actor":
                    {
                        // The voice and the speed shown in the Voices tab are heard as they are now, saved or not: the test must come before the save, not after it.
                        var actorNumber = Number(payload, "Actor", 1);
                        var actorLang = LangInfo.ByCode(Text(payload, "Language", Ctx.Settings.DefaultLanguage)) ?? LangInfo.ByCode("EN");
                        if (actorNumber < 1 || actorNumber > Actors.Count) throw new InvalidOperationException("Unknown preview actor.");
                        var id = Text(payload, "VoiceId", "");
                        var actorVoice = id.Length == 0 ? Resolver.FallbackVoice(VoiceLibrary.AutoOfFamily(Ctx.Voices, actorLang.Family), actorNumber) : VoiceLibrary.ById(Ctx.Voices, id);
                        if (actorVoice == null) throw new InvalidOperationException("This voice is not available to test.");
                        var actorSpeed = Math.Max(0.5, Math.Min(3, Convert.ToDouble(payload.ContainsKey("Speed") ? payload["Speed"] : 1.0, System.Globalization.CultureInfo.InvariantCulture)));
                        Ctx.Player.EnqueueTest("<actor" + actorNumber + "><" + actorLang.Code + "><speed:" + actorSpeed.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + "><radio:off>Ready for the mission.", actorVoice);
                        return new { State = Snapshot(false), PreviewVoice = actorVoice.Display };
                    }
                case "test":
                    if (preferences.Mode == "recorded")
                    {
                        var pack = RecordedAudio.Selected;
                        if (pack == null || pack.Mappings.Count == 0) throw new InvalidOperationException("Select a valid recorded pack first.");
                        var mapping = RecordedAudio.FindTestMapping(pack);
                        RecordedAudio.Play(mapping, preview: true);
                    }
                    else Ctx.Player.EnqueueTest(Text(payload, "Text", "<actor1>Ready for the mission."));
                    return Snapshot();
                case "import-pack":
                    if (running) throw new InvalidOperationException("Stop the session before importing a pack.");
                    var message = VoicePacks.Install(Text(payload, "Path", ""), delegate (string question) { return Flag(payload, "Replace", false); });
                    Say.Reload(); Log("[PACK] " + message); return Snapshot();
                case "catalog":
                    CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
                    var body = Net.GetString(PiperInstaller.CatalogUrl);
                    Directory.CreateDirectory(Path.GetDirectoryName(Ctx.CatalogPath));
                    File.WriteAllText(Ctx.CatalogPath, body, new UTF8Encoding(false));
                    catalog = PiperInstaller.LoadCatalog(body); catalog.AddRange(PiperInstaller.AllCommunityVoices());
                    return catalog.Select(v => new { v.Key, v.Name, v.LangCode, v.Quality, v.OnnxSize, v.Source, v.License, v.Note, v.Gender, PreviewKey = v.BaseUrl == null ? v.Key : null, Installed = PiperInstaller.IsInstalled(v) }).ToArray();
                case "variant-list":
                case "variant-save":
                    if (running || preferences.Mode == "recorded") throw new InvalidOperationException("Stop the synthetic session before editing variants.");
                    var variantPack = VoicePacks.Packs.FirstOrDefault(p => p.Name == Text(payload, "Pack", "") && p.Usable);
                    if (variantPack == null) throw new InvalidDataException("Select an installed text pack.");
                    if (command == "variant-save")
                    {
                        CustomTextVariants.Save(variantPack, Text(payload, "Key", ""), Text(payload, "Options", "").Replace("\r", "").Split('\n'));
                        VoicePacks.Refresh(); Say.Reload();
                        variantPack = VoicePacks.Packs.First(p => p.Name == variantPack.Name);
                    }
                    return variantPack.Messages.Values.Where(CustomTextVariants.Editable).OrderBy(m => m.Key)
                        .Select(m => new { m.Key, Options = string.Join(Environment.NewLine, m.Options), m.Group }).ToArray();
                case "remove-voice":
                    if (running || preferences.Mode == "recorded") throw new InvalidOperationException("Stop the synthetic session before removing a voice.");
                    if (catalog == null || !catalog.Any(v => v.Key == Text(payload, "Key", ""))) throw new InvalidDataException("Load and select a known catalog voice first.");
                    Ctx.Player.CancelAll();
                    PiperVoiceRemoval.Remove(Text(payload, "Key", ""));
                    VoiceLibrary.Refresh(); return Snapshot();
                case "install-voice":
                    CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
                    var key = Text(payload, "Key", "");
                    if (catalog == null) throw new InvalidOperationException("Load the voice catalog first.");
                    var voice = catalog.FirstOrDefault(v => v.Key == key);
                    if (voice == null) throw new InvalidDataException("Unknown voice.");
                    EnsureDownloadSpace(voice.Files.Sum(file => file.Size) + (Ctx.PiperInstalled ? 0 : PiperInstaller.EngineSize));
                    if (!Ctx.PiperInstalled) PiperInstaller.InstallEngine(Progress);
                    PiperInstaller.InstallVoice(voice, Progress); VoiceLibrary.Refresh(); return Snapshot();
                case "profile-plan":
                    CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
                    var profile = Profiles.Recommended();
                    var needs = Profiles.Plan(profile, Log);
                    return new { profile.Name, needs.Bytes, Description = needs.Describe(), Unknown = needs.Unknown.ToArray() };
                case "profile-install":
                    CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
                    if (running) throw new InvalidOperationException("Stop the session before applying a profile.");
                    var recommended = Profiles.Recommended();
                    var plan = Profiles.Plan(recommended, Log);
                    EnsureDownloadSpace(plan.Bytes);
                    if (!Profiles.Download(plan, Log, delegate (string label, long done, long total) { Progress(done, total); })) throw new IOException("Profile downloads were incomplete. Existing settings were kept.");
                    Profiles.BackupSettings(); Profiles.Apply(recommended, Ctx.Settings); Save(); VoiceLibrary.Refresh(); Say.ApplySettings(); return Snapshot();
                case "profile-export": return Profiles.ToJson(Profiles.FromSettings(Ctx.Settings, "My profile", "", true));
                case "profile-import":
                    if (running) throw new InvalidOperationException("Stop the session before applying a profile.");
                    var imported = Profiles.Parse(Text(payload, "Json", ""));
                    var importSlots = payload.ContainsKey("Slots") ? RuntimePayload.Array(payload, "Slots").Select(Convert.ToInt32).ToList() : null;
                    Profiles.BackupSettings(); Profiles.Apply(imported, Ctx.Settings, importSlots, Flag(payload, "Common", true)); Save(); VoiceLibrary.Refresh(); Say.ApplySettings(); return Snapshot();
                case "profile-inspect": return Profiles.InspectImport(Profiles.Parse(Text(payload, "Json", "")), Ctx.Settings);
                case "cache-prune":
                    if (running) throw new InvalidOperationException("Stop the audio session before pruning the cache.");
                    var pruned = Synth.PruneOrphanedCache();
                    return new { Pruned = pruned };
                case "cache-purge":
                    if (running) throw new InvalidOperationException("Stop the audio session before purging the cache.");
                    long bytesFreed;
                    var files = Synth.PurgeCache(out bytesFreed);
                    return new { Files = files, BytesFreed = bytesFreed };
                case "shutdown": shutdown = true; SpeechController.Stop(); Stop(); return new { Stopped = true };
                default: throw new InvalidDataException("Unsupported companion command: " + command);
            }
        }

        static void RequireRecordedLibraryIdle()
        {
            if (running || preferences.Mode != "recorded")
                throw new InvalidOperationException("Select recorded mode and stop the session before changing recorded packs.");
        }

        static void ReloadRecorded()
        {
            RecordedAudio.Stop();
            RecordedAudio.Scan(preferences.CommunityPath, preferences.RecordedLibrary);
            RecordedAudio.Selected = RecordedAudio.Packs.FirstOrDefault(p => p.File.Equals(preferences.RecordedPack, StringComparison.OrdinalIgnoreCase));
            // A remembered pack that is gone (moved, removed) must not leave the mode without any pack.
            if (string.IsNullOrEmpty(preferences.RecordedPack) || RecordedAudio.Selected == null)
            {
                RecordedAudio.Selected = RecordedAudio.Packs.FirstOrDefault(p => p.Mappings.Count > 0);
                preferences.RecordedPack = RecordedAudio.Selected == null ? "" : RecordedAudio.Selected.File;
            }
            RecordedAudio.SetVolume(preferences.RecordedVolume);
            RecordedAudio.SetMuted(preferences.RecordedMasterMuted);
            RecordedAudio.Muted.Clear();
            foreach (var muted in preferences.RecordedMuted) RecordedAudio.Muted.Add(muted);
            foreach (var pack in preferences.RecordedRadioEffects) RecordedAudio.RadioEffectPacks.Add(pack);
        }

        static void Start()
        {
            Stop();
            Mixer.Reset();
            Say.ResetSession();
            if (SimLink.FindDll() == null) throw new FileNotFoundException("Bundled SimConnect.dll is missing. Repair the application or select an SDK override in Settings.");
            if (preferences.Mode == "recorded")
            {
                if (RecordedAudio.Selected == null || RecordedAudio.Selected.Mappings.Count == 0) throw new InvalidOperationException("No playable recorded pack is selected.");
                RecordedAudio.Device = WaveOutDevices.Resolve(preferences.RecordedDevice);
                RecordedAudio.SetVolume(preferences.RecordedVolume);
                RecordedAudio.SetMuted(preferences.RecordedMasterMuted);
                RecordedAudio.Start();
                SimLink.OnWatch = RecordedAudio.OnWatch;
                SimLink.Publish(SimLink.VarRecorded, 1);
                SimLink.Publish(SimLink.VarStatus, 0);
                SimLink.Publish(SimLink.VarPackVersion, 0);
                SimLink.SetWatch(RecordedAudio.Selected.Mappings.Select(m => m.Variable).Concat(new[] { Mixer.VarCrew, Mixer.VarChk, Mixer.VarCamera }).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            }
            else
            {
                SimLink.Publish(SimLink.VarRecorded, 0);
                VoiceLibrary.Refresh();
                if (Ctx.Voices.Count == 0) throw new InvalidOperationException("No speech voice is installed.");
                Say.ApplySettings();
                AppSounds.MissionSoundRoot = Path.Combine(preferences.CommunityPath, "hpg-airbus-h145-z-andrew-mission-pack", "SimObjects", "Airplanes", "hpg-airbus-h145-ems", "Sound");
                AppSounds.EnsureAll();
                server = new Server { AllowFileMessages = false };
                try { server.Start(5997, false); }
                catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
                {
                    server.Stop(); server = null;
                    var owner = PortInfo.Owner(5997);
                    throw new InvalidOperationException("Synthetic voice port 5997 is already in use" + (owner.Length > 0 ? " by " + owner : "") + ". Close the other voice server before connecting; no second audio session was started.", ex);
                }
                catch { server.Stop(); server = null; throw; }
            }
            SimLink.OnConnected = preferences.Mode == "recorded" ? null : new Action(AnnounceConnected);
            try { SimLink.Start(delegate { return Ctx.Settings.AutoAudioInhibit; }); }
            catch { Stop(); throw; }
            running = true; Log("[SESSION] Started " + preferences.Mode + " audio.");
        }

        /// <summary>"Companion connected" in the pilot voice and the chosen language; English when the language has no text here.</summary>
        // Said once per run of the Companion: the simulator link reconnects (flight loading, MSFS restarts the connection) and each reconnection used to repeat it.
        static bool connectedAnnounced;
        static void AnnounceConnected()
        {
            if (connectedAnnounced) return;
            connectedAnnounced = true;
            var language = (Ctx.Settings.DefaultLanguage ?? "").Trim().ToUpperInvariant();
            string text;
            switch (language)
            {
                case "IT": text = "Companion connesso"; break;
                case "DE": text = "Companion verbunden"; break;
                case "FR": text = "Companion connect\u00e9"; break;
                case "ES": text = "Companion conectado"; break;
                default: text = "Companion connected"; break;
            }
            if (Ctx.Player != null) Ctx.Player.EnqueueText("<actor1>" + text, false, 10);
        }

        static void Stop()
        {
            SimLink.OnConnected = null;
            SimLink.Stop();
            if (server != null) { server.Stop(); server = null; }
            if (Ctx.Player != null) Ctx.Player.CancelAll();
            RecordedAudio.Stop();
            running = false;
        }

        static object PttSnapshot()
        {
            var p = Ctx.Settings.Ptt;
            return new { p.Enabled, p.Press, p.Release, p.Squelch, p.Volume, p.Sidetone, p.SidetoneVolume, p.AckTones, p.NackTones, Folder = PttFeedback.Folder };
        }

        static object Snapshot(bool includeLibrary = true)
        {
            string[] history; long lastLog;
            lock (logSync) { history = logs.Snapshot(); lastLog = logCount; }
            // Periodic polling must not rebuild or transfer the full pack library.
            if (!includeLibrary) return new
            {
                Running = running,
                EngineVersion = AppInfo.Version,
                DiagnosticRecoveryError = recovery == null ? "" : recovery.LastError,
                MissionId = preferences != null && preferences.Mode == "synthetic" ? Say.MissionId : "",
                SimConnected = running && SimLink.Connected,
                SimStatus = running ? SimLink.Status : "Stopped",
                RecordedLastPlayed = RecordedAudio.LastPlayed,
                CrewProfile = Ctx.Settings == null ? 1 : Ctx.Settings.ActiveCrewProfile,
                Speech = SpeechController.State(),
                Logs = history,
                LogSeq = lastLog
            };
            return new
            {
                Running = running,
                EngineVersion = AppInfo.Version,
                DiagnosticRecoveryError = recovery == null ? "" : recovery.LastError,
                MissionId = preferences.Mode == "synthetic" ? Say.MissionId : "",
                SimConnected = running && SimLink.Connected,
                Mode = preferences.Mode,
                SimStatus = running ? SimLink.Status : "Stopped",
                SimConnectAvailable = SimLink.FindDll() != null,
                Preferences = preferences,
                Settings = Ctx.Settings,
                EffectiveTextPack = VoicePacks.Preferred(Ctx.Settings, Say.Declared)?.Name ?? "",
                PiperInstalled = Ctx.PiperInstalled,
                Devices = new[] { "" }.Concat(WaveOutDevices.Names()).ToArray(),
                Voices = Ctx.Voices.Select(v => new { v.Id, v.Display, v.Family, v.Engine, v.Sex, Quality = v.QualityText }).ToArray(),
                TextPacks = VoicePacks.Packs.Select(p => new { p.Name, p.Title, p.Language, p.Version, p.Usable, Messages = p.Messages.Count, Problems = p.Problems, Check = PackCheck.Compare(p, PackCheck.Reference()).Summary() }).ToArray(),
                RecordedPacks = RecordedAudio.Packs.Select(p => new { p.Name, p.File, Mappings = p.Mappings.Count, Warnings = p.Warnings, Sounds = p.AllMappings.Select(m => new { m.Id, m.Variable, m.DeclaredFiles, Channel = m.Channel.ToString(), Variants = m.Files.Count, Files = m.Files.Select(Path.GetFileName).ToArray(), Problems = m.Problems }).ToArray() }).ToArray(),
                RecordedDiscoveryWarnings = RecordedAudio.DiscoveryWarnings,
                RecordedLastPlayed = RecordedAudio.LastPlayed,
                Actors = Actors.Names,
                Speech = SpeechController.State(),
                Logs = history,
                LogSeq = lastLog
            };
        }

        // The mission asks for a crew with L:CREW_PROFILE; 0, not set or out of range leave the last choice.
        static void SwitchCrewFromSim(int index)
        {
            if (index < 1 || index > Settings.CrewProfileCount || index == Ctx.Settings.ActiveCrewProfile) return;
            try { Ctx.Settings = CrewProfileSwitch.Apply(Ctx.Settings, index, Ctx.Voices, Ctx.SettingsPath, false); }
            catch (Exception error) when (error is InvalidOperationException || error is IOException || error is UnauthorizedAccessException)
            { ReportedFailure.Report(error, () => Log("[WARN] Crew change was not applied: " + error.Message)); return; }
            Log("[CTX] crew " + index + " chosen by the mission");
            if (preferences.Mode == "synthetic") Say.ApplySettings();
        }

        static void Save()
        {
            Ctx.Settings.Save(Ctx.SettingsPath);
            SavePreferences();
        }
        static void SavePreferences()
        {
            File.WriteAllText(PreferencePath, json.Serialize(preferences), new UTF8Encoding(false));
        }
        static void EnsureDownloadSpace(long bytes)
        {
            var drive = new DriveInfo(Path.GetPathRoot(Ctx.BaseDir));
            var required = checked(bytes * 2 + 256L * 1024 * 1024);
            if (drive.AvailableFreeSpace < required)
                throw new IOException("Insufficient free space before the voice download. Required safety budget: " + ((required + 1048575) / 1048576) + " MB.");
        }
        static void Progress(long done, long total)
        {
            if ((DateTime.UtcNow - lastProgress).TotalMilliseconds < 250 && done != total) return;
            lastProgress = DateTime.UtcNow;
            if (reply != null) Send(new { Type = "progress", Id = currentId != 0 ? currentId : lastId, Percent = total > 0 ? 100.0 * done / total : 0, Message = (done / 1048576) + " / " + (total / 1048576) + " MB" });
        }
        internal static void Log(string text)
        {
            RandomEverywhereInstaller.Diagnostics.SessionDiagnostics.Record("Worker", text,
                text.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0 || text.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
            var entry = DateTime.Now.ToString("HH:mm:ss") + " " + text;
            lock (logSync) { logs.Append(entry); logCount++; }
        }
    }
}
