// HPG Mission Companion - profiles of the settings (the user's request of 2026-10-12): a default profile for the setup in one click,
// save and load of the settings to a file, and the setup of what a profile needs (Piper engine, Piper voices) from the same code
// for the window (Service tab), the command line (--oneclick) and the installer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HPGMissionCompanion
{
    // What a profile holds: the choices that make the voices and the levels (the same names as the settings file, so a copy of
    // HPGMissionCompanion.json is a valid profile). It never holds what belongs to this PC: folders, the mission file, the audio devices,
    // the port, the update address and time. A field that is not in the file takes the value below.
    internal sealed class ProfileData
    {
        public int Schema = 1;
        public string Name = "";
        public string Description = "";
        public string DefaultLanguage = "EN";
        public int MasterVolume = 100;
        public RadioSettings Radio = new RadioSettings();
        public AudioOutSettings AudioOut = new AudioOutSettings();       // only the levels are taken; the devices stay the ones of this PC
        public PttSettings Ptt = new PttSettings();                      // the feedback sounds of the push to talk
        public bool UseMissionVolumes = true;
        public int AttenCamInside = 9;
        public int AttenCamOutside = 12;
        public string BridgePack = "";
        public string Variety = "random";
        public string Names = "functions";
        public string CallSignMode = "airline";          // airline | custom
        public string CallSign = "";                      // the custom name (kept only in a personal file)
        public Dictionary<string, string> CrewNames = new Dictionary<string, string>();     // empty: the names of this PC are kept
        public bool StartWithSim = false;
        public bool ExitWithSim = true;
        public bool StartMinimized = true;
        public bool ReadyAnnounce = true;
        public bool AutoAudioInhibit = true;
        public bool AutoIndex = true;
        public bool AutoUpdateCheck = true;
        public bool UpdatePack = true;
        public string UpdateWhat = "both";
        public bool OverlapLanes = true;                 // legacy profiles: false stays serial; true migrates to taking turns
        public int OverlapMode = -1;                     // 0 serial, 1 speech turns, 2 overlap; absent/invalid uses legacy OverlapLanes
        public bool SharedAutoSync = true;               // the waypoint table of the mission; the change of the offline databases (SharedDbPatch) is never in a profile: it edits files outside the program
        public bool ShowAdvanced = false;
        public Dictionary<string, LangSetting> Languages = new Dictionary<string, LangSetting>();   // only the languages that the profile sets
        // The five crews with their names, call signs and voices (user request of 2026-10-26). The fields above stay the live crew, so a file is still read by older versions.
        public int ActiveCrewProfile = 1;
        public List<CrewProfile> CrewProfiles = new List<CrewProfile>();   // empty: a file of one crew
    }

    // What a profile needs that this PC does not have yet.
    internal sealed class ProfileNeeds
    {
        public bool Engine;                                                  // the Piper engine is missing and a voice of the profile needs it
        public List<CatalogVoice> Voices = new List<CatalogVoice>();         // Piper voices to download
        public List<string> Unknown = new List<string>();                    // Piper voices that are not in any list: they cannot be downloaded
        public long Bytes;

        public bool Any { get { return Engine || Voices.Count > 0; } }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            if (Engine) sb.Append("the Piper engine (" + (PiperInstaller.EngineSize / 1048576) + " MB)");
            foreach (CatalogVoice c in Voices)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append("the voice " + c.Key + " (" + (c.OnnxSize / 1048576) + " MB)");
            }
            if (sb.Length == 0) return "nothing to download";
            return sb.ToString() + ": about " + ((Bytes + 1048575) / 1048576) + " MB in all";
        }
    }

    internal static class Profiles
    {
        public const string ResourceName = "profile.Recommended.json";

        public static string ProfilesDir { get { return Path.Combine(Ctx.BaseDir, "profiles"); } }
        public static string SettingsBackupDir { get { return Path.Combine(string.IsNullOrEmpty(Ctx.BackupDir) ? Path.Combine(Ctx.BaseDir, "Backups") : Ctx.BackupDir, "Settings"); } }

        // ---- the profile as a file ---------------------------------------------------------------
        public static ProfileData Recommended()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
            {
                if (s == null) throw new InvalidOperationException("the recommended profile is not part of this program");
                using (StreamReader r = new StreamReader(s, Encoding.UTF8)) return Parse(r.ReadToEnd());
            }
        }

        public static ProfileData Parse(string json)
        {
            if (json != null && json.Length > 0 && json[0] == '\uFEFF') json = json.Substring(1);
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> raw;
            try { raw = js.DeserializeObject(json) as Dictionary<string, object>; }
            catch (Exception ex) { throw new InvalidDataException("not a settings file (" + ex.Message + ")"); }
            if (raw == null || !(raw.ContainsKey("Schema") || raw.ContainsKey("Languages") || raw.ContainsKey("Radio")))
                throw new InvalidDataException("This file is not a valid settings profile.");
            ProfileData p = js.Deserialize<ProfileData>(json);
            if (p.Schema > 1) throw new InvalidDataException("this profile was made by a newer version of the program");
            Normalize(p);
            return p;
        }

        static void Normalize(ProfileData p)
        {
            if (p.Name == null) p.Name = "";
            if (p.Description == null) p.Description = "";
            if (LangInfo.ByCode(p.DefaultLanguage) == null) p.DefaultLanguage = "EN";
            p.MasterVolume = Math.Max(0, Math.Min(100, p.MasterVolume));
            if (p.Radio == null) p.Radio = new RadioSettings();
            p.Radio.Normalize();
            if (p.AudioOut == null) p.AudioOut = new AudioOutSettings();
            p.AudioOut.Normalize();
            if (p.Ptt == null) p.Ptt = new PttSettings();
            p.Ptt.Normalize();
            if (p.CrewNames == null) p.CrewNames = new Dictionary<string, string>();
            if (p.Languages == null) p.Languages = new Dictionary<string, LangSetting>();
            if (p.ActiveCrewProfile < 1 || p.ActiveCrewProfile > Settings.CrewProfileCount) p.ActiveCrewProfile = 1;
            if (p.CrewProfiles == null || p.CrewProfiles.Count != Settings.CrewProfileCount) p.CrewProfiles = new List<CrewProfile>();
            for (int ci = 0; ci < p.CrewProfiles.Count; ci++)
            {
                CrewProfile crew = p.CrewProfiles[ci];
                if (crew == null) throw new InvalidDataException("A settings profile cannot contain a null crew entry.");
                if (crew.CrewNames == null) crew.CrewNames = new Dictionary<string, string>();
                if (crew.CallSignMode != "custom") crew.CallSignMode = "airline";
                if (crew.CallSign == null) crew.CallSign = "";
                if (crew.Languages == null) crew.Languages = new Dictionary<string, LangSetting>();
                List<string> gone = new List<string>();
                foreach (KeyValuePair<string, LangSetting> kv in crew.Languages)
                    if (kv.Value == null || LangInfo.ByCode(kv.Key) == null) gone.Add(kv.Key);
                foreach (string k in gone) crew.Languages.Remove(k);
                foreach (LangSetting ls in crew.Languages.Values)
                {
                    if (ls.Actors == null) ls.Actors = new List<ActorSetting>();
                    while (ls.Actors.Count < Actors.Count) ls.Actors.Add(new ActorSetting());
                    if (ls.Actors.Count > Actors.Count) ls.Actors.RemoveRange(Actors.Count, ls.Actors.Count - Actors.Count);
                    foreach (ActorSetting a in ls.Actors)
                    {
                        if (a == null) throw new InvalidDataException("A settings profile cannot contain a null actor entry.");
                        if (a.Speed < 0.5 || a.Speed > 3.0) a.Speed = 1.0;
                    }
                }
            }
            if (p.Variety != "coherent") p.Variety = "random";
            if (p.Names != "random") p.Names = "functions";
            if (p.UpdateWhat != "mission" && p.UpdateWhat != "app") p.UpdateWhat = "both";
            if (p.BridgePack == null) p.BridgePack = "";
            if (p.OverlapMode < 0 || p.OverlapMode > 2) p.OverlapMode = p.OverlapLanes ? 1 : 0;
            p.OverlapLanes = p.OverlapMode != 0;
            p.AttenCamInside = Math.Max(0, Math.Min(30, p.AttenCamInside));
            p.AttenCamOutside = Math.Max(0, Math.Min(30, p.AttenCamOutside));
            List<string> drop = new List<string>();
            foreach (KeyValuePair<string, LangSetting> kv in p.Languages)
                if (kv.Value == null || LangInfo.ByCode(kv.Key) == null) drop.Add(kv.Key);
            foreach (string k in drop) p.Languages.Remove(k);
            foreach (LangSetting ls in p.Languages.Values)
            {
                if (ls.Actors == null) ls.Actors = new List<ActorSetting>();
                while (ls.Actors.Count < Actors.Count) ls.Actors.Add(new ActorSetting());
                if (ls.Actors.Count > Actors.Count) ls.Actors.RemoveRange(Actors.Count, ls.Actors.Count - Actors.Count);
                foreach (ActorSetting a in ls.Actors)
                {
                    if (a == null) throw new InvalidDataException("A settings profile cannot contain a null actor entry.");
                    if (a.Speed < 0.5 || a.Speed > 3.0) a.Speed = 1.0;
                }
            }
        }

        public static string ToJson(ProfileData p)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            return Indent(js.Serialize(p));
        }

        // the profile files are meant to be read and edited: one value on each line
        static string Indent(string json)
        {
            StringBuilder sb = new StringBuilder();
            int level = 0;
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < json.Length) { sb.Append(json[++i]); continue; }
                    if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inString = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        if (i + 1 < json.Length && (json[i + 1] == '}' || json[i + 1] == ']')) { sb.Append(c).Append(json[++i]); break; }
                        level++; sb.Append(c).Append("\r\n").Append(' ', level * 2); break;
                    case '}':
                    case ']': level--; sb.Append("\r\n").Append(' ', level * 2).Append(c); break;
                    case ',': sb.Append(c).Append("\r\n").Append(' ', level * 2); break;
                    case ':': sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // the current settings as a profile; personal = also the crew names typed by the user
        public static ProfileData FromSettings(Settings s, string name, string description, bool personal)
        {
            ProfileData p = new ProfileData();
            p.Name = name; p.Description = description;
            p.DefaultLanguage = s.DefaultLanguage; p.MasterVolume = s.MasterVolume;
            p.Radio = s.Radio.Copy();
            p.AudioOut = new AudioOutSettings();       // the devices are left empty: they belong to this PC
            p.AudioOut.HeadsetLevel = s.AudioOut.HeadsetLevel; p.AudioOut.ExternalLevel = s.AudioOut.ExternalLevel; p.AudioOut.NotifyLevel = s.AudioOut.NotifyLevel;
            p.Ptt = s.Ptt.Copy();
            p.UseMissionVolumes = s.UseMissionVolumes; p.AttenCamInside = s.AttenCamInside; p.AttenCamOutside = s.AttenCamOutside;
            p.BridgePack = s.BridgePack; p.Variety = s.Variety; p.Names = s.Names;
            p.CallSignMode = s.CallSignMode; p.CallSign = personal ? s.CallSign : "";
            p.CrewNames = new Dictionary<string, string>();
            if (personal) foreach (KeyValuePair<string, string> kv in s.CrewNames) p.CrewNames[kv.Key] = kv.Value;
            p.StartWithSim = s.StartWithSim; p.ExitWithSim = s.ExitWithSim; p.StartMinimized = s.StartMinimized; p.ReadyAnnounce = s.ReadyAnnounce;
            p.AutoAudioInhibit = s.AutoAudioInhibit; p.AutoIndex = s.AutoIndex; p.AutoUpdateCheck = s.AutoUpdateCheck; p.UpdatePack = s.UpdatePack; p.UpdateWhat = s.UpdateWhat;
            p.ShowAdvanced = s.ShowAdvanced;
            p.SharedAutoSync = s.SharedAutoSync;
            p.OverlapMode = s.OverlapMode;
            p.OverlapLanes = s.OverlapMode != 0;
            p.Languages = new Dictionary<string, LangSetting>();
            foreach (KeyValuePair<string, LangSetting> kv in s.Languages)
            {
                LangSetting ls = new LangSetting();
                foreach (ActorSetting a in kv.Value.Actors) ls.Actors.Add(a.Copy());
                p.Languages[kv.Key] = ls;
            }
            // all five crews: the live one is captured now, the others are the stored copies; the names and call signs go in only for a personal file
            p.ActiveCrewProfile = s.ActiveCrewProfile;
            p.CrewProfiles = new List<CrewProfile>();
            for (int ci = 0; ci < Settings.CrewProfileCount; ci++)
            {
                CrewProfile crew = ci + 1 == s.ActiveCrewProfile || ci >= s.CrewProfiles.Count || s.CrewProfiles[ci] == null ? s.CaptureCrewProfile() : s.CrewProfiles[ci].Copy();
                if (!personal) { crew.CallSign = ""; crew.CrewNames = new Dictionary<string, string>(); }
                p.CrewProfiles.Add(crew);
            }
            Normalize(p);
            return p;
        }

        // copies the profile into the settings (not the paths, the devices, the port and the update data of this PC); returns what it did.
        // slots: the crews (1 to 5) of a file with five crews to import, null = all; common = false leaves the volumes, radio, push to talk and options alone.
        public static List<string> Apply(ProfileData p, Settings s, IEnumerable<int> slots = null, bool common = true)
        {
            // Validate even programmatically supplied profiles before changing live settings.
            Normalize(p);
            List<string> notes = new List<string>();
            if (common)
            {
                s.DefaultLanguage = p.DefaultLanguage; s.MasterVolume = p.MasterVolume;
                s.Radio = p.Radio.Copy();
                s.AudioOut.HeadsetLevel = p.AudioOut.HeadsetLevel; s.AudioOut.ExternalLevel = p.AudioOut.ExternalLevel; s.AudioOut.NotifyLevel = p.AudioOut.NotifyLevel;
                s.Ptt = p.Ptt.Copy();
                s.UseMissionVolumes = p.UseMissionVolumes; s.AttenCamInside = p.AttenCamInside; s.AttenCamOutside = p.AttenCamOutside;
                s.BridgePack = p.BridgePack; s.Variety = p.Variety; s.Names = p.Names;
                s.StartWithSim = p.StartWithSim; s.ExitWithSim = p.ExitWithSim; s.StartMinimized = p.StartMinimized; s.ReadyAnnounce = p.ReadyAnnounce;
                s.AutoAudioInhibit = p.AutoAudioInhibit; s.AutoIndex = p.AutoIndex; s.AutoUpdateCheck = p.AutoUpdateCheck; s.UpdatePack = p.UpdatePack; s.UpdateWhat = p.UpdateWhat;
                s.ShowAdvanced = p.ShowAdvanced;
                s.SharedAutoSync = p.SharedAutoSync;
                s.OverlapMode = p.OverlapMode; s.OverlapLanes = p.OverlapMode != 0;
            }
            HashSet<int> chosen = slots == null ? null : new HashSet<int>(slots);
            s.Normalize();
            if (p.CrewProfiles.Count == Settings.CrewProfileCount)
            {
                // five crews: the stored slots take the file's crews that were chosen, then the live fields follow the active crew
                s.CrewProfiles[s.ActiveCrewProfile - 1] = s.CaptureCrewProfile();
                for (int slot = 1; slot <= Settings.CrewProfileCount; slot++)
                {
                    if (chosen != null && !chosen.Contains(slot)) continue;
                    s.CrewProfiles[slot - 1] = p.CrewProfiles[slot - 1].Copy();
                    notes.Add("crew " + slot + ": names, call sign and voices");
                }
                CrewProfile live = s.CrewProfiles[s.ActiveCrewProfile - 1].Copy();
                s.CrewNames = live.CrewNames; s.CallSignMode = live.CallSignMode; s.CallSign = live.CallSign; s.Languages = live.Languages;
            }
            else if (chosen == null || chosen.Contains(s.ActiveCrewProfile))
            {
                // a file of one crew goes to the crew in use
                s.CallSignMode = p.CallSignMode == "custom" ? "custom" : "airline";
                if (!string.IsNullOrEmpty(p.CallSign)) s.CallSign = p.CallSign;
                if (p.CrewNames.Count > 0)
                {
                    s.CrewNames = new Dictionary<string, string>();
                    foreach (KeyValuePair<string, string> kv in p.CrewNames) s.CrewNames[kv.Key] = kv.Value;
                    notes.Add("crew names: " + p.CrewNames.Count);
                }
                foreach (KeyValuePair<string, LangSetting> kv in p.Languages)
                {
                    LangSetting ls = new LangSetting();
                    foreach (ActorSetting a in kv.Value.Actors) ls.Actors.Add(a.Copy());
                    s.Languages[kv.Key] = ls;
                    notes.Add("voices and speeds of the language " + kv.Key);
                }
            }
            s.Normalize();
            return notes;
        }

        // ---- the choice of the crews to import ---------------------------------------------------
        // A crew counts as customized when it has typed names, a custom call sign, or a voice or speed that differs from the recommended profile.
        public static bool IsCustomized(CrewProfile crew, ProfileData recommended)
        {
            if (crew == null) return false;
            if (crew.CrewNames != null && crew.CrewNames.Count > 0) return true;
            if (crew.CallSignMode == "custom" || !string.IsNullOrEmpty(crew.CallSign)) return true;
            if (crew.Languages == null) return false;
            foreach (KeyValuePair<string, LangSetting> kv in crew.Languages)
            {
                LangSetting standard = null;
                if (recommended != null) recommended.Languages.TryGetValue(kv.Key, out standard);
                for (int i = 0; kv.Value != null && kv.Value.Actors != null && i < kv.Value.Actors.Count; i++)
                {
                    ActorSetting a = kv.Value.Actors[i];
                    ActorSetting r = standard != null && i < standard.Actors.Count ? standard.Actors[i] : null;
                    if (a == null) continue;
                    if (string.IsNullOrEmpty(a.Voice) && Math.Abs(a.Speed - 1.0) <= 0.001 && !a.Random) continue;   // never set on this PC
                    if (!string.IsNullOrEmpty(a.Voice) && (r == null || a.Voice != r.Voice)) return true;
                    if (Math.Abs(a.Speed - (r == null ? 1.0 : r.Speed)) > 0.001) return true;
                    if (a.Random != (r != null && r.Random)) return true;
                }
            }
            return false;
        }

        static string Describe(CrewProfile crew)
        {
            if (crew == null) return "";
            List<string> parts = new List<string>();
            if (crew.CallSignMode == "custom" && !string.IsNullOrEmpty(crew.CallSign)) parts.Add(crew.CallSign);
            if (crew.CrewNames != null)
                foreach (KeyValuePair<string, string> kv in crew.CrewNames)
                {
                    if (parts.Count >= 4) break;
                    if (!string.IsNullOrEmpty(kv.Value)) parts.Add(kv.Value);
                }
            return string.Join(", ", parts.ToArray());
        }

        // for every crew slot: is it in the file, what it holds, and whether this PC's crew in that slot is already customized
        public static List<Dictionary<string, object>> InspectImport(ProfileData p, Settings s)
        {
            Normalize(p);
            ProfileData recommended = null;
            try { recommended = Recommended(); } catch (Exception) { }
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            for (int slot = 1; slot <= Settings.CrewProfileCount; slot++)
            {
                CrewProfile current = slot == s.ActiveCrewProfile ? s.CaptureCrewProfile() : (slot - 1 < s.CrewProfiles.Count ? s.CrewProfiles[slot - 1] : null);
                CrewProfile incoming = null;
                if (p.CrewProfiles.Count == Settings.CrewProfileCount) incoming = p.CrewProfiles[slot - 1];
                else if (slot == s.ActiveCrewProfile)
                {
                    incoming = new CrewProfile();
                    incoming.CrewNames = p.CrewNames; incoming.CallSignMode = p.CallSignMode; incoming.CallSign = p.CallSign; incoming.Languages = p.Languages;
                }
                Dictionary<string, object> row = new Dictionary<string, object>();
                row["Slot"] = slot;
                row["InFile"] = incoming != null;
                row["Customized"] = IsCustomized(current, recommended);
                row["Incoming"] = Describe(incoming);
                row["Current"] = Describe(current);
                rows.Add(row);
            }
            return rows;
        }
        // ---- what the profile needs --------------------------------------------------------------
        // "piper:en_US-ryan-high" or "piper:en_GB-aru-medium:02" -> the key of the voice
        public static List<string> PiperKeys(ProfileData p)
        {
            List<string> keys = new List<string>();
            foreach (LangSetting ls in p.Languages.Values)
                foreach (ActorSetting a in ls.Actors)
                {
                    if (a == null) continue;
                    if (string.IsNullOrEmpty(a.Voice) && Math.Abs(a.Speed - 1.0) <= 0.001 && !a.Random) continue;   // never set on this PC
                    List<string> ids = new List<string>();
                    if (a.Voice != null) ids.Add(a.Voice);
                    if (a.Pool != null) ids.AddRange(a.Pool);
                    foreach (string id in ids)
                    {
                        if (id == null || !id.StartsWith("piper:", StringComparison.Ordinal)) continue;
                        string key = id.Substring(6);
                        int colon = key.IndexOf(':');
                        if (colon > 0) key = key.Substring(0, colon);
                        if (!keys.Contains(key)) keys.Add(key);
                    }
                }
            return keys;
        }

        static List<CatalogVoice> Catalog(Action<string> log)
        {
            string json = null;
            if (File.Exists(Ctx.CatalogPath)) json = File.ReadAllText(Ctx.CatalogPath, Encoding.UTF8);
            else
            {
                log("Getting the list of Piper voices");
                json = Net.GetString(PiperInstaller.CatalogUrl);
                Directory.CreateDirectory(Path.GetDirectoryName(Ctx.CatalogPath));
                File.WriteAllText(Ctx.CatalogPath, json, new UTF8Encoding(false));
            }
            return PiperInstaller.LoadCatalog(json);
        }

        public static ProfileNeeds Plan(ProfileData p, Action<string> log)
        {
            RandomEverywhereInstaller.Storage.CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
            ProfileNeeds n = new ProfileNeeds();
            List<string> keys = PiperKeys(p);
            if (keys.Count == 0) return n;
            List<CatalogVoice> cat = Catalog(log);
            foreach (string key in keys)
            {
                CatalogVoice found = null;
                foreach (CatalogVoice c in cat) if (c.Key == key) found = c;
                if (found == null) foreach (CatalogVoice c in PiperInstaller.AllCommunityVoices()) if (c.Key == key) found = c;
                if (found == null) { n.Unknown.Add(key); continue; }
                if (PiperInstaller.IsInstalled(found)) continue;
                n.Voices.Add(found);
                n.Bytes += found.OnnxSize;
            }
            if (!Ctx.PiperInstalled && (n.Voices.Count > 0 || keys.Count > 0)) { n.Engine = true; n.Bytes += PiperInstaller.EngineSize; }
            return n;
        }

        // ---- the setup ---------------------------------------------------------------------------
        // report(step, done, total): the download that is running (total 0 = no size)
        public static bool Download(ProfileNeeds needs, Action<string> log, Action<string, long, long> report)
        {
            // A single preflight failure precedes catalog access and all per-voice retries.
            RandomEverywhereInstaller.Storage.CompanionStoragePaths.PreflightDownloads(Ctx.BaseDir);
            bool ok = true;
            int step = 0;
            int steps = (needs.Engine ? 1 : 0) + needs.Voices.Count;
            if (needs.Engine)
            {
                step++;
                string label = "Piper engine (" + step + " of " + steps + ")";
                log("Downloading the " + label);
                try { PiperInstaller.InstallEngine(delegate (long d, long t) { report(label, d, t); }); log("Piper engine installed"); }
                catch (Exception ex) { log("ERROR the Piper engine: " + ex.Message); ok = false; }
            }
            foreach (CatalogVoice c in needs.Voices)
            {
                step++;
                string label = "voice " + c.Key + " (" + step + " of " + steps + ")";
                log("Downloading the " + label);
                try { PiperInstaller.InstallVoice(c, delegate (long d, long t) { report(label, d, t); }); log("Voice " + c.Key + " installed"); }
                catch (Exception ex) { log("ERROR the voice " + c.Key + ": " + ex.Message); ok = false; }
            }
            return ok;
        }

        public static string BackupSettings()
        {
            if (!File.Exists(Ctx.SettingsPath)) return null;
            Directory.CreateDirectory(SettingsBackupDir);
            string dest = Path.Combine(SettingsBackupDir, "HPGMissionCompanion-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
            RandomEverywhereInstaller.Storage.EncryptionSafeFile.Copy(Ctx.SettingsPath, dest, true);
            return dest;
        }

    }
}
