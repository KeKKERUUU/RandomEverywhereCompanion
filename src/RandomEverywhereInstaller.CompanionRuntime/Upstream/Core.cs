// HPG Mission Companion - core: languages, actors, settings, tags, voice library, voice resolution.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    internal static class AppInfo
    {
        public const string Name = "HPG Mission Companion";
        public const string Version = VersionCompatibility.RuntimeVersion;            // 0.1, 0.2, ... one step per delivered build
        public const string Author = "Andrea Daviero";
        public const string DiscordInvite = "https://discord.gg/eUqz49jXzT";
        public const string DiscordChannel = "https://discord.com/channels/1285277168103981197/1295684278084173885";
        public const string GitHubMission = "https://github.com/davierosoft/HEMS-random-everywhere-mission";
        public static string Title { get { return Name + " " + Version; } }
    }

    internal sealed class RadioSettings
    {
        public int NoiseLevel = 20;        // 0-100, hiss under the speech (intercom)
        public int RadioNoiseLevel = 30;   // 0-100, hiss under radio calls
        public int ExtRadioNoiseLevel = 35; // 0-100, hiss under external radio calls
        public string Beep = "Beep";       // None, Click, Beep, Double beep, Chirp
        public int BeepLevel = 50;         // 0-100
        public bool Tail = true;           // squelch burst when the transmission ends
        public string Quality = "Aviation"; // Clean, Aviation, Rough
        public bool AmbientOn = true;      // wind and rotor noise under the intercom and the crew radio when a door is open or the speaker is outside (user, 2026-11-21)
        public int AmbientLevel = 25;      // 0-100: 50 = realistic, 25 = first-run default, 100 = double
        [ScriptIgnore] public double AmbientAmp; // 0-1, set per line by the engine from the flight situation; never saved

        // The external radio (dispatcher, hospital) has its own options since the split of the crew radio and the external radio (user request of 2026-10-25).
        // The fields above are the crew radio (the polycon between the helicopter and the crew outside); NoiseLevel is the intercom.
        public string ExtBeep = RadioRules.ExternalBeep;
        public int ExtBeepLevel = 50;
        public bool ExtTail = true;
        public string ExtQuality = "Aviation";
        public bool ExtSplit;              // false: a file written before the split; Normalize gives the external radio the values that were shared

        public void Normalize()
        {
            NoiseLevel = Math.Max(0, Math.Min(100, NoiseLevel));
            RadioNoiseLevel = Math.Max(0, Math.Min(100, RadioNoiseLevel));
            ExtRadioNoiseLevel = Math.Max(0, Math.Min(100, ExtRadioNoiseLevel));
            BeepLevel = Math.Max(0, Math.Min(100, BeepLevel));
            AmbientLevel = Math.Max(0, Math.Min(100, AmbientLevel));
            if (string.IsNullOrEmpty(Beep)) Beep = "Beep";
            if (string.IsNullOrEmpty(Quality)) Quality = "Aviation";
            if (!ExtSplit)
            {
                // the external radio always used a double beep; the level, the squelch tail and the quality were the shared ones
                ExtBeep = RadioRules.ExternalBeep; ExtBeepLevel = BeepLevel; ExtTail = Tail; ExtQuality = Quality;
                ExtSplit = true;
            }
            ExtBeepLevel = Math.Max(0, Math.Min(100, ExtBeepLevel));
            if (string.IsNullOrEmpty(ExtBeep) || AudioFx.NormalizeBeep(ExtBeep) == null) ExtBeep = RadioRules.ExternalBeep;
            if (string.IsNullOrEmpty(ExtQuality)) ExtQuality = "Aviation";
        }

        public RadioSettings Copy() { return (RadioSettings)MemberwiseClone(); }
    }

    // The output of the sounds (advanced options of the Volume tab, the user's request of 2026-10-11): the device and the level of each category.
    // Headset = intercom, radio calls, external radio calls and the notifications (also with the helicopter off); external = voices heard in the air
    // (technicians, ground unit, patient, crew outside); the notifications have their own level. Default: the Windows default device and every level at 100.
    internal sealed class AudioOutSettings
    {
        public string HeadsetDevice = "";      // "" = the Windows default device; otherwise the name of the device as the list of the Volume tab shows it
        public string ExternalDevice = "";
        public int HeadsetLevel = 100;         // 0-100, multiplies the other volumes (tag, master, mission, view)
        public int ExternalLevel = 100;
        public int NotifyLevel = 100;          // the sound files (ringtones, new message tone, tablet alarm)

        public void Normalize()
        {
            if (HeadsetDevice == null) HeadsetDevice = "";
            if (ExternalDevice == null) ExternalDevice = "";
            HeadsetLevel = Math.Max(0, Math.Min(100, HeadsetLevel));
            ExternalLevel = Math.Max(0, Math.Min(100, ExternalLevel));
            NotifyLevel = Math.Max(0, Math.Min(100, NotifyLevel));
        }
    }

    // Feedback sounds of the push to talk of the voice commands (request of 2026-10-24, docs/architecture/COMPANION_PTT_AUDIO_REQUEST.md of the mission):
    // the program plays them itself, locally, only when the radio can work (battery master or GPCP switch on, CARLS connected). The files are in Audio\ptt.
    internal sealed class PttSettings
    {
        public bool Enabled = true;            // master switch of the press and release sounds
        public string Press = "Click";         // None | Click | Beep1 | Beep2 | User (user.wav of the folder)
        public string Release = "Squelch";     // None | Squelch | Beep
        public bool Squelch = true;            // the noise burst at the end of the transmission
        public int Volume = 70;                // 0-100, of every sound of this group (times the master volume)
        public bool Sidetone = false;          // the user hears the own voice in the headset while the key is held
        public int SidetoneVolume = 30;        // 0-100
        public bool AckTones = true;           // a short rising tone when the mission clicked the button
        public bool NackTones = true;          // a short falling tone (and "Not available now" in the synthetic mode) when the command was refused

        public void Normalize()
        {
            if (Press != "None" && Press != "Beep1" && Press != "Beep2" && Press != "User") Press = "Click";
            if (Release != "None" && Release != "Beep") Release = "Squelch";
            Volume = Math.Max(0, Math.Min(100, Volume));
            SidetoneVolume = Math.Max(0, Math.Min(100, SidetoneVolume));
        }

        public PttSettings Copy() { return (PttSettings)MemberwiseClone(); }
    }

    // The sound rules of the mission communications (the user's rules of 2026-10-11); every number is here and nowhere else.
    // The intercom (ICS) has the hiss chosen by the user; a radio call has more, an external radio call (dispatcher, hospital) more again.
    internal static class RadioRules
    {
        public const int RadioHissExtra = 10;           // radio call: the hiss of the user + 10
        public const int ExternalHissExtra = 20;        // external radio call: the hiss of the user + 20
        public const string IcsBeep = "Click";          // the intercom has a click, no beep
        public const string ExternalBeep = "Double beep";
        public const double FarVolume = 0.1;            // -20 dB: a voice heard from inside that comes from 30 to 100 m from the helicopter
        public const int ZoneNear = 1;                  // L:HMC_ZONE_*: up to 5 m from the helicopter (next to it)
        public const int ZoneVoice = 2;                 // up to 30 m: heard by voice at the normal level
        public const int ZoneFar = 3;                   // up to 100 m: heard very low
        public const int ZoneOut = 4;                   // beyond 100 m: not heard from inside
    }

    internal sealed class LangInfo
    {
        public string Code;
        public string Name;
        public string Family;
        public string Sample;

        public LangInfo(string code, string name, string family, string sample)
        {
            Code = code; Name = name; Family = family; Sample = sample;
        }

        public override string ToString() { return Name; }

        public static readonly LangInfo[] All = new LangInfo[]
        {
            new LangInfo("EN", "English", "en", "Hello, this is {0}. Ready for the mission."),
            new LangInfo("FR", "Francais", "fr", "Bonjour, ici {0}. Pret pour la mission."),
            new LangInfo("IT", "Italiano", "it", "Ciao, sono {0}. Pronto per la missione."),
            new LangInfo("DE", "Deutsch", "de", "Hallo, hier ist {0}. Bereit f\u00fcr die Mission.")
        };

        public static LangInfo ByCode(string code)
        {
            if (code == null) return null;
            foreach (LangInfo l in All) if (string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)) return l;
            return null;
        }

        // "en-US", "en_GB", "EN" -> "en"
        public static string FamilyOf(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "";
            int i = 0;
            while (i < tag.Length && char.IsLetter(tag[i])) i++;
            return tag.Substring(0, i).ToLowerInvariant();
        }

        // language tag of a mission text ("EN", "us", "gb") -> language code, or the upper-case text when it is not supported
        public static string Normalize(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            string t = tag.Trim().ToUpperInvariant();
            if (t == "US" || t == "GB" || t == "UK" || t == "EN" || t == "AU") return "EN";
            if (t == "CH" || t == "GSW" || t == "DE-CH") return "DE";
            return t;
        }
    }

    internal static class Actors
    {
        public const int Count = 12;
        public const int Checklist = 11;        // the voice of the checklists follows L:VOLUME_CHK; actor 12 (the heli rescuers and their base) came later and follows the crew volume
        public const int HeliRescuer = 12;
        // the actors whose voice can be drawn at random (the user's request of 2026-10-16): dispatcher, ground unit and hospital staff, heli rescuer
        public static bool CanDraw(int actor) { return actor == 8 || actor == 9 || actor == 12; }
        public static readonly string[] Names = new string[]
        {
            "Pilot", "Copilot", "Doctor", "HEMS1", "HEMS2",
            "Technician male", "Technician female", "Dispatcher", "Ground unit", "Patient / extra", "Checklist", "Heli rescuer"
        };
    }

    internal sealed class ActorSetting
    {
        public string Voice;
        public double Speed = 1.0;
        public bool Random;                 // the voice is drawn (VoiceDraw): only for the actors in Actors.CanDraw
        public List<string> Pool;           // the voices the draw may use (ids as in Voice); null or empty = every voice of the language

        public ActorSetting Copy()
        {
            ActorSetting c = new ActorSetting();
            c.Voice = Voice; c.Speed = Speed; c.Random = Random;
            c.Pool = Pool == null ? null : new List<string>(Pool);
            return c;
        }
    }

    internal sealed class LangSetting
    {
        public List<ActorSetting> Actors = new List<ActorSetting>();
    }

    // One of the five crews of the synthetic voices (user request of 2026-10-25): names, call sign and the voices of the actors, independent of the others.
    // The live fields of Settings always hold the active crew; the other four wait here until a switch.
    internal sealed class CrewProfile
    {
        public Dictionary<string, string> CrewNames = new Dictionary<string, string>();
        public string CallSignMode = "airline";
        public string CallSign = "";
        public Dictionary<string, LangSetting> Languages = new Dictionary<string, LangSetting>();

        public CrewProfile Copy()
        {
            CrewProfile c = new CrewProfile();
            c.CrewNames = CrewNames == null ? new Dictionary<string, string>() : new Dictionary<string, string>(CrewNames);
            c.CallSignMode = CallSignMode; c.CallSign = CallSign;
            c.Languages = new Dictionary<string, LangSetting>();
            if (Languages != null)
                foreach (KeyValuePair<string, LangSetting> kv in Languages)
                {
                    LangSetting ls = new LangSetting();
                    if (kv.Value != null && kv.Value.Actors != null) foreach (ActorSetting a in kv.Value.Actors) ls.Actors.Add(a == null ? new ActorSetting() : a.Copy());
                    c.Languages[kv.Key] = ls;
                }
            return c;
        }
    }

    internal sealed class Settings
    {
        public const int CrewProfileCount = 5;
        public int ActiveCrewProfile = 1;       // 1..5: the crew in use; the mission can choose it with L:CREW_PROFILE (0 or not set: the last choice stays)
        public List<CrewProfile> CrewProfiles = new List<CrewProfile>();
        public string DefaultLanguage = "EN";
        public const int MissionPort = 5997;    // the HPG mission system connects to localhost:5997 and nowhere else: the port is fixed, there is no option (user request of 2026-10-19)
        public static int PortWas;              // a saved port other than 5997 (an old settings file): said once in the log
        public int Port = 5997;                 // kept in the file for the old versions; always 5997
        public bool ListenAll = false;          // false: the service listens on 127.0.0.1 only (the mission connects to localhost, and Windows Firewall never asks); true: on every network interface
        public string AudioFolder = "";
        public bool StartWithSim = false;
        public bool ExitWithSim = true;
        public bool StartMinimized = true;      // with the simulator: hidden in the notification area
        public int MasterVolume = 100;          // 0-100, applies to every spoken text
        public RadioSettings Radio = new RadioSettings();
        public AudioOutSettings AudioOut = new AudioOutSettings();     // device and level for the headset, the external voices and the notifications (advanced options of the Volume tab)
        public PttSettings Ptt = new PttSettings();                    // the feedback sounds of the push to talk (Speech options)
        public string WorkFolder = "";
        public string IndexTool = "";
        public bool AutoIndex = true;           // run the mission index update when the app starts
        public string UpdateWhat = "both";      // what the Updates tab installs: both | mission | app (the user's request of 2026-10-11)
        public bool UpdatePack = true;          // the Updates tab also installs newer default voice packs (today the pack EN; the XML only, published apart from the program) when the program itself is not updated
        public bool ReadyAnnounce = true;       // started minimized with the simulator running: the pilot says that the program is ready
        public bool AutoUpdateCheck = true;     // check for updates when the program starts (the user's request of 2026-10-11): only reads the published versions and tells; nothing is downloaded without the question
        public string LastUpdateCheck = "";     // UTC time of the last check (ISO), for information: the automatic check runs at every start
        public string MissionFile = "";         // the installed R&E mission file to update ("" = the one found first)
        public bool AutoAudioInhibit = true;    // keep L:AUDIOINHIBIT at 1 in the simulator (SimConnect, checked every 5 s)
        public bool ShowAdvanced = false;       // the "Show advanced options" box of the window: false hides the advanced groups (the user's request of 2026-10-11)
        public string BridgePack = "";          // active pack used by the mission: the pack whose texts are spoken when the mission lines (the LVAR counters, voice code APP) rise; "" = the first pack
        public string Variety = "random";       // random | coherent: how the text option of a message is chosen
        public string Names = "functions";      // functions | random: names of the crew in the texts (functions: the job roles, or the names typed in the Actors tab)
        public string CallSignMode = "airline"; // airline: the atc_airline of the aircraft.cfg of the livery (Pelikan 3) | custom: the name typed in CallSign
        public string CallSign = "";            // the custom call sign of the helicopter in the texts ({@HEMS}); the mode custom with an empty name says HEMS
        public Dictionary<string, string> CrewNames = new Dictionary<string, string>();   // role (PLT, CPL, PAX3, PAX1, PAX2, TECHM, TECHF) -> name typed by the user; used when Names is "functions"
        public bool UseMissionVolumes = true;   // follow L:VOLUME_CREW and L:VOLUME_CHK of the mission
        public int AttenCamInside = 9;          // dB less for a voice from outside heard while the view is inside the helicopter (0 = off)
        public int AttenCamOutside = 12;        // dB less for a voice from inside heard while the view is outside (0 = off)
        public bool SharedAutoSync = true;      // the waypoint table of the mission (hangars, hospitals) is downloaded from GitHub at start and every 30 minutes (Tools tab, Shared data)
        public bool SharedDbPatch = false;      // the shared changes are also applied to the offline databases of HPG (airports, aprons, helipads) when the simulator is closed; off until the user turns it on
        public bool OverlapLanes = true;        // old file: the lanes of the player speak together; false: one line at a time (kept in step with OverlapMode)
        public int OverlapMode = -1;            // voices at the same time (user request of 2026-10-19): 0 one line at a time in the whole program, 1 radio, crew and checklist take turns (the sounds and the time critical lines overlap them), 2 everything together; -1 an old file: taken from OverlapLanes (true gives 1)
        public Dictionary<string, LangSetting> Languages = new Dictionary<string, LangSetting>();

        public static Settings Load(string path)
        {
            Settings s = null;
            try
            {
                if (File.Exists(path))
                {
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    js.MaxJsonLength = int.MaxValue;
                    s = js.Deserialize<Settings>(File.ReadAllText(path, Encoding.UTF8));
                }
            }
            catch (Exception) { s = null; }
            if (s == null) s = new Settings();
            s.Normalize();
            return s;
        }

        public void Save(string path)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            RuntimeAtomicFile.WriteText(path, js.Serialize(this));
        }

        public void Normalize()
        {
            if (Languages == null) Languages = new Dictionary<string, LangSetting>();
            if (LangInfo.ByCode(DefaultLanguage) == null) DefaultLanguage = "EN";
            if (Port != MissionPort) { if (Port >= 1 && Port <= 65535) PortWas = Port; Port = MissionPort; }
            if (AudioFolder == null) AudioFolder = "";
            if (WorkFolder == null) WorkFolder = "";
            if (IndexTool == null) IndexTool = "";
            if (MissionFile == null) MissionFile = "";
            if (UpdateWhat != "mission" && UpdateWhat != "app") UpdateWhat = "both";
            MasterVolume = Math.Max(0, Math.Min(100, MasterVolume));
            if (AudioOut == null) AudioOut = new AudioOutSettings();
            AudioOut.Normalize();
            if (Ptt == null) Ptt = new PttSettings();
            Ptt.Normalize();
            if (Radio == null) Radio = new RadioSettings();
            Radio.Normalize();
            if (BridgePack == null) BridgePack = "";
            if (Variety != "coherent") Variety = "random";
            if (Names != "random") Names = "functions";
            if (CallSignMode != "custom") CallSignMode = "airline";
            if (OverlapMode < 0 || OverlapMode > 2) OverlapMode = OverlapLanes ? 1 : 0;
            OverlapLanes = OverlapMode != 0;
            if (CallSign == null) CallSign = "";
            if (CrewNames == null) CrewNames = new Dictionary<string, string>();
            AttenCamInside = Math.Max(0, Math.Min(30, AttenCamInside));
            AttenCamOutside = Math.Max(0, Math.Min(30, AttenCamOutside));
            NormalizeLanguages();
            if (ActiveCrewProfile < 1 || ActiveCrewProfile > CrewProfileCount) ActiveCrewProfile = 1;
            if (CrewProfiles == null) CrewProfiles = new List<CrewProfile>();
            // A first start (or an old file) gives the five crews the same content as the live one, so no crew has an empty field; the user changes them afterwards.
            while (CrewProfiles.Count < CrewProfileCount) CrewProfiles.Add(CaptureCrewProfile());
            if (CrewProfiles.Count > CrewProfileCount) CrewProfiles.RemoveRange(CrewProfileCount, CrewProfiles.Count - CrewProfileCount);
            for (int pi = 0; pi < CrewProfiles.Count; pi++)
                if (CrewProfiles[pi] == null) CrewProfiles[pi] = CaptureCrewProfile();
        }

        public CrewProfile CaptureCrewProfile()
        {
            CrewProfile p = new CrewProfile();
            p.CrewNames = CrewNames; p.CallSignMode = CallSignMode; p.CallSign = CallSign; p.Languages = Languages;
            return p.Copy();
        }

        // Makes crew n (1..5) the live one: the live values go back to the slot of the crew that was active. False when nothing changed.
        public bool SwitchCrewProfile(int n)
        {
            Normalize();
            if (n < 1 || n > CrewProfileCount || n == ActiveCrewProfile) return false;
            CrewProfiles[ActiveCrewProfile - 1] = CaptureCrewProfile();
            CrewProfile next = CrewProfiles[n - 1].Copy();
            CrewNames = next.CrewNames; CallSignMode = next.CallSignMode; CallSign = next.CallSign; Languages = next.Languages;
            ActiveCrewProfile = n;
            Normalize();
            return true;
        }

        void NormalizeLanguages()
        {
            foreach (LangInfo l in LangInfo.All)
            {
                LangSetting ls;
                if (!Languages.TryGetValue(l.Code, out ls) || ls == null) { ls = new LangSetting(); Languages[l.Code] = ls; }
                if (ls.Actors == null) ls.Actors = new List<ActorSetting>();
                while (ls.Actors.Count < Actors.Count) ls.Actors.Add(new ActorSetting());
                // Recover persisted null entries without shifting the actor/channel assignments.
                for (int ai = 0; ai < ls.Actors.Count; ai++)
                    if (ls.Actors[ai] == null) ls.Actors[ai] = new ActorSetting();
                foreach (ActorSetting a in ls.Actors)
                {
                    if (a.Speed < 0.5 || a.Speed > 3.0) a.Speed = 1.0;
                    if (a.Pool != null && a.Pool.Count == 0) a.Pool = null;
                }
                for (int ai = 0; ai < ls.Actors.Count; ai++) if (!Actors.CanDraw(ai + 1)) ls.Actors[ai].Random = false;
            }
        }

        // actor is 1..10
        public ActorSetting Get(string lang, int actor)
        {
            LangSetting ls;
            if (!Languages.TryGetValue(lang, out ls)) { Normalize(); ls = Languages[lang]; }
            return ls.Actors[Math.Max(1, Math.Min(Actors.Count, actor)) - 1];
        }
    }

    // ---- tags in the mission text -------------------------------------------------------------
    // <actor3>  actor 1..11         <Microsoft David> / <ryan>  voice by name        <speed:1.2>  speed
    // <vol:70>  volume 0-100 of this text (the mission volume_crew can be passed with the speak params)   <radio>  radio effect (<radio:off> ends it)
    // <pause:1>  silence of 1 s (0 to 5) between the part before it and the part after it, inside one text (a pack message with two sentences)
    // <EN> <FR> <IT> <DE>  language (also <language:us>). Square brackets work like the angle brackets: [actor3] [speed:1.2].
    // The tags apply to the text that follows them, until the next tag of the same kind.
    internal sealed class Segment
    {
        public string Text;
        public int Actor;          // 0 = none
        public string Voice;       // null = none
        public string Lang;        // null = none
        public double Speed;       // 0 = none
        public double Volume = -1;  // 0-100, -1 = none
        public int Radio = -1;      // 1 on, 0 off, -1 none
        public string Beep;        // beep type of the radio effect (None, Click, Beep, Double beep, Chirp), null = the type chosen in the program
        public string Fx;          // with Radio = 1: null = radio call, "ics" = intercom, "ext" = external radio call
        public bool Wind;          // <ics:wind>: the wind and rotor noise is forced under this intercom line (the test button), whatever the flight
        public bool Far;           // <zone:far>: a voice heard from inside that comes from 30 to 100 m away (RadioRules.FarVolume)
        public double PauseBefore; // <pause:1>: seconds of silence between the end of the previous segment and the start of this one (0 = none)
    }

    internal static class TagParser
    {
        static readonly Regex TagRx = new Regex("[<\\[]([^<>\\[\\]]{1,60})[>\\]]", RegexOptions.Compiled);
        static readonly Regex ActorRx = new Regex("^actor\\s*(\\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SpeedRx = new Regex("^(?:speed|rate)\\s*[:=]\\s*([0-9]+(?:[.,][0-9]+)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex LangRx = new Regex("^(?:lang|language)\\s*[:=]\\s*([A-Za-z]{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex VolRx = new Regex("^(?:vol|volume)\\s*[:=]\\s*([0-9]+(?:[.,][0-9]+)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RadioRx = new Regex("^radio(?:\\s*[:=]\\s*(on|off|0|1))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex IcsRx = new Regex("^ics(?:\\s*[:=]\\s*(on|off|0|1|wind))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RadioExtRx = new Regex("^radio\\s*[:=]\\s*ext$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ZoneRx = new Regex("^zone\\s*[:=]\\s*(far|near)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RadioBeepRx = new Regex("^radio\\s*[:=]\\s*([A-Za-z0-9 ]+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex BeepRx = new Regex("^beep\\s*[:=]\\s*([A-Za-z0-9 ]+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex VoiceRx = new Regex("^voice\\s*[:=]\\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex TwoLettersRx = new Regex("^[A-Za-z]{2}$", RegexOptions.Compiled);
        static readonly Regex PauseRx = new Regex("^pause\\s*[:=]\\s*([0-9]+(?:[.,][0-9]+)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex HtmlRx = new Regex("^/?(?:br|b|i|u|p|em|strong|span|font)\\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<Segment> Parse(string input, List<string> notes)
        {
            List<Segment> result = new List<Segment>();
            if (input == null) return result;
            int actor = 0; string voice = null; string lang = null; double speed = 0; double vol = -1; int radio = -1; string beep = null; string fx = null; bool wind = false; bool far = false; double pause = 0;
            int pos = 0;
            foreach (Match m in TagRx.Matches(input))
            {
                Add(result, input.Substring(pos, m.Index - pos), actor, voice, lang, speed, vol, radio, beep, fx, wind, far, ref pause);
                pos = m.Index + m.Length;
                string tag = m.Groups[1].Value.Trim();
                Match g;
                if (HtmlRx.IsMatch(tag)) continue;
                if ((g = ActorRx.Match(tag)).Success)
                {
                    int n = int.Parse(g.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (n >= 1 && n <= Actors.Count) actor = n;
                    else if (notes != null) notes.Add("actor " + n + " does not exist (1-" + Actors.Count + ")");
                }
                else if ((g = PauseRx.Match(tag)).Success)
                {
                    double v;
                    if (double.TryParse(g.Groups[1].Value.Replace(',','.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        pause = Math.Max(0, Math.Min(5.0, v));
                }
                else if ((g = SpeedRx.Match(tag)).Success)
                {
                    double v;
                    if (double.TryParse(g.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        speed = Math.Max(0.5, Math.Min(3.0, v));
                }
                else if ((g = VolRx.Match(tag)).Success)
                {
                    double v;
                    if (double.TryParse(g.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        vol = Math.Max(0, Math.Min(100, v));
                }
                else if ((g = RadioRx.Match(tag)).Success)
                {
                    string r = g.Groups[1].Success ? g.Groups[1].Value.ToLowerInvariant() : "on";
                    radio = (r == "off" || r == "0") ? 0 : 1;
                    fx = null;
                }
                else if ((g = IcsRx.Match(tag)).Success)
                {
                    string r = g.Groups[1].Success ? g.Groups[1].Value.ToLowerInvariant() : "on";     // <ics> = the intercom of the helicopter: a click, the hiss of the user
                    radio = (r == "off" || r == "0") ? 0 : 1;
                    fx = radio == 1 ? "ics" : null;
                    wind = radio == 1 && r == "wind";          // <ics:wind> = the intercom with the wind and rotor noise forced on: the test button of the effects
                }
                else if (RadioExtRx.IsMatch(tag))
                {
                    radio = 1;                                   // <radio:ext> = a call on an external radio: double beep, more hiss
                    fx = "ext";
                }
                else if ((g = ZoneRx.Match(tag)).Success) far = g.Groups[1].Value.ToLowerInvariant() == "far";
                else if ((g = RadioBeepRx.Match(tag)).Success && AudioFx.NormalizeBeep(g.Groups[1].Value) != null)
                {
                    radio = 1;                                   // <radio:chirp> = radio effect with that beep
                    fx = null;
                    beep = AudioFx.NormalizeBeep(g.Groups[1].Value);
                }
                else if ((g = BeepRx.Match(tag)).Success)
                {
                    string b = AudioFx.NormalizeBeep(g.Groups[1].Value);
                    if (b != null) beep = b;
                    else if (notes != null) notes.Add("beep type " + g.Groups[1].Value.Trim() + " does not exist (none, click, beep, double, chirp)");
                }
                else if ((g = LangRx.Match(tag)).Success) lang = LangInfo.Normalize(g.Groups[1].Value);
                else if (TwoLettersRx.IsMatch(tag)) lang = LangInfo.Normalize(tag);
                else if ((g = VoiceRx.Match(tag)).Success) voice = g.Groups[1].Value.Trim();
                else voice = tag;
            }
            Add(result, input.Substring(pos), actor, voice, lang, speed, vol, radio, beep, fx, wind, far, ref pause);
            return result;
        }

        static void Add(List<Segment> list, string text, int actor, string voice, string lang, double speed, double vol, int radio, string beep, string fx, bool wind, bool far, ref double pause)
        {
            string t = Regex.Replace(text, "\\s+", " ").Trim();
            if (t.Length == 0) return;
            Segment s = new Segment();
            s.Text = t; s.Actor = actor; s.Voice = voice; s.Lang = lang; s.Speed = speed; s.Volume = vol; s.Radio = radio; s.Beep = beep; s.Fx = radio == 1 ? fx : null; s.Wind = radio == 1 && wind; s.Far = far;
            if (list.Count > 0) s.PauseBefore = pause;          // a pause before the first segment of a text is not a pause between two parts
            pause = 0;
            list.Add(s);
        }
    }

    // ---- voices ----------------------------------------------------------------------------------
    internal sealed class VoiceInfo
    {
        public string Id;           // "win:<id>" or "piper:<key>[:<speaker>]"
        public string Display;      // text shown in the lists
        public string Engine;       // "windows" or "piper"
        public string Family;       // "en", "fr", "it", "de", ...
        public string[] Keys;       // names a mission tag can use
        public int Rank;            // quality, higher is better
        public string Sex = "";     // "male", "female" or "" when it is not known (the random voices window shows it)
        public string QualityText = ""; // "x_low", "low", "medium", "high" (Piper) or "Windows"
        public string Short = "";   // the name in the lists of the random voices window: name (engine, language)
        public string WinId;
        public string ModelPath;
        public string ConfigPath;
        public int Speaker = -1;
        public double LengthScale = 1.0;
        public override string ToString() { return Display; }
    }

    internal static class Ctx
    {
        public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string BackupDir = "";            // the single Backups folder of the application (a fourth argument of the worker); empty: Backups under BaseDir
        public static string AudioDir;
        public static Settings Settings = new Settings();
        public static volatile List<VoiceInfo> Voices = new List<VoiceInfo>();
        public static Action<string> Log = delegate (string s) { };
        public static Action<int> CrewProfileChange;       // the mission chose a crew of the synthetic voices with L:CREW_PROFILE (1..5; other values are ignored)
        public static Action<int, string> ActorAlert;      // a main actor was spoken without an assigned voice (actor, language): the window tells it (user request of 2026-10-19)
        public static bool Silent;
        public static Player Player;

        public static string SettingsPath { get { return Path.Combine(BaseDir, "voice-settings.json"); } }
        public static string PiperDir { get { return Path.Combine(BaseDir, "piper"); } }
        public static string PiperExe { get { return Path.Combine(PiperDir, "piper.exe"); } }
        public static string PiperVoicesDir { get { return Path.Combine(Path.Combine(BaseDir, "voices"), "piper"); } }
        public static string CatalogPath { get { return Path.Combine(Path.Combine(BaseDir, "voices"), "piper-catalog.json"); } }
        public static bool PiperInstalled { get { return File.Exists(PiperExe); } }
    }

    internal static class VoiceLibrary
    {
        // Rebuilds Ctx.Voices: the Windows voices and the installed Piper voices (if the Piper engine is there).
        public static void Refresh()
        {
            List<VoiceInfo> list = new List<VoiceInfo>();
            try
            {
                foreach (dynamic v in WinRt.AllVoices())
                {
                    VoiceInfo e = new VoiceInfo();
                    string name = (string)v.DisplayName;
                    string lang = (string)v.Language;
                    string id = (string)v.Id;
                    string gender = v.Gender.ToString();
                    e.WinId = id;
                    e.Id = "win:" + id;
                    e.Engine = "windows";
                    e.Family = LangInfo.FamilyOf(lang);
                    e.Display = name + " - " + gender.ToLowerInvariant() + " (Windows, " + lang + ")";
                    e.Keys = new string[] { name, id.Substring(id.LastIndexOf('\\') + 1) };
                    e.Rank = 5;
                    string sexWord = gender.ToLowerInvariant();
                    e.Sex = sexWord == "male" || sexWord == "female" ? sexWord : "";
                    e.QualityText = "Windows";
                    e.Short = name + " (Windows, " + lang + ")";
                    list.Add(e);
                }
            }
            catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] Windows voices: " + ex.Message)); }
            if (Ctx.PiperInstalled) ScanPiper(list);
            ScanStt4sg(list);
            list.Sort(delegate (VoiceInfo a, VoiceInfo b)
            {
                int c = string.Compare(a.Family, b.Family, StringComparison.Ordinal);
                if (c != 0) return c;
                c = string.Compare(a.Engine, b.Engine, StringComparison.Ordinal);
                if (c != 0) return c;
                return string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase);
            });
            Ctx.Voices = list;
        }

        static void ScanPiper(List<VoiceInfo> list)
        {
            string dir = Ctx.PiperVoicesDir;
            if (!Directory.Exists(dir)) return;
            foreach (string model in Directory.GetFiles(dir, "*.onnx"))
            {
                string config = model + ".json";
                if (!File.Exists(config)) continue;
                try
                {
                    string key = Path.GetFileNameWithoutExtension(model);   // en_US-ryan-medium
                    string[] parts = key.Split('-');
                    string langCode = parts[0];
                    string name = parts.Length > 1 ? parts[1] : key;
                    string quality = parts.Length > 2 ? parts[2] : "medium";
                    double length = 1.0;
                    Dictionary<string, object> speakers = null;
                    int numSpeakers = 1;
                    Dictionary<string, object> cfg = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(config, Encoding.UTF8)) as Dictionary<string, object>;
                    if (cfg != null)
                    {
                        object inf;
                        if (cfg.TryGetValue("inference", out inf))
                        {
                            Dictionary<string, object> im = inf as Dictionary<string, object>;
                            object ls;
                            if (im != null && im.TryGetValue("length_scale", out ls)) length = Convert.ToDouble(ls, CultureInfo.InvariantCulture);
                        }
                        object ns;
                        if (cfg.TryGetValue("num_speakers", out ns)) numSpeakers = Convert.ToInt32(ns, CultureInfo.InvariantCulture);
                        object sm;
                        if (cfg.TryGetValue("speaker_id_map", out sm)) speakers = sm as Dictionary<string, object>;
                    }
                    int rank = QualityRank(quality);
                    string family = LangInfo.FamilyOf(langCode);
                    string hint = "";
                    object gen;
                    if (cfg != null && cfg.TryGetValue("gender", out gen) && gen != null)
                    {
                        string g = Convert.ToString(gen, CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
                        if (g == "male" || g == "female") hint = g;
                    }
                    if (string.IsNullOrEmpty(hint)) hint = GenderHint(name);
                    if (numSpeakers > 1 && speakers != null && speakers.Count > 0 && speakers.Count <= 40)
                    {
                        foreach (KeyValuePair<string, object> kv in speakers)
                        {
                            VoiceInfo e = NewPiper(key, model, config, length, family, rank);
                            e.Id = "piper:" + key + ":" + kv.Key;
                            e.Speaker = Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture);
                            e.QualityText = quality;
                            e.Short = name + " " + kv.Key + " (Piper, " + langCode + ")";
                            e.Display = name + " " + kv.Key + " - " + quality + " (Piper, " + langCode + ")";
                            e.Keys = new string[] { key + ":" + kv.Key, name + ":" + kv.Key, name + " " + kv.Key };
                            list.Add(e);
                        }
                    }
                    else if (numSpeakers <= 1)
                    {
                        VoiceInfo e = NewPiper(key, model, config, length, family, rank);
                        e.Id = "piper:" + key;
                        e.Sex = hint;
                        e.QualityText = quality;
                        string dialect = SwissDialectFromKey(key);
                        string displayCanton = dialect != null ? " (" + dialect + ")" : "";
                        e.Short = name + displayCanton + (hint.Length > 0 ? " - " + hint : "") + " (Piper, " + langCode + ")";
                        e.Display = name + displayCanton + " - " + quality + (hint.Length > 0 ? " - " + hint : "") + " (Piper, " + langCode + ")";
                        List<string> voiceKeys = new List<string> { key, name + "-" + quality, name };
                        if (dialect != null)
                        {
                            string cantonCode = name.StartsWith("swissdial_", StringComparison.OrdinalIgnoreCase) ? name.Substring("swissdial_".Length) : "";
                            if (cantonCode.Length > 0)
                            {
                                voiceKeys.Add(cantonCode);
                                voiceKeys.Add("swissdial_" + cantonCode);
                            }
                            voiceKeys.Add(dialect);
                            voiceKeys.Add("swissdial_" + dialect);
                        }
                        e.Keys = voiceKeys.ToArray();
                        list.Add(e);
                    }
                }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] Piper voice " + Path.GetFileName(model) + ": " + ex.Message)); }
            }
        }

        static VoiceInfo NewPiper(string key, string model, string config, double length, string family, int rank)
        {
            VoiceInfo e = new VoiceInfo();
            e.Engine = "piper"; e.Family = family; e.ModelPath = model; e.ConfigPath = config;
            e.LengthScale = length <= 0 ? 1.0 : length; e.Rank = rank;
            return e;
        }

        public static string SwissDialectFromKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            string lower = key.ToLowerInvariant();
            if (lower.Contains("_zh") || lower.Contains("zuerich") || lower.Contains("zürich")) return "Zürich";
            if (lower.Contains("_be") || lower.Contains("bern") || lower.Contains("baern")) return "Bern";
            if (lower.Contains("_bs") || lower.Contains("basel")) return "Basel";
            if (lower.Contains("_ag") || lower.Contains("aargau")) return "Aargau";
            if (lower.Contains("_lu") || lower.Contains("luzern")) return "Luzern";
            if (lower.Contains("_sg") || lower.Contains("st. gallen") || lower.Contains("stgallen")) return "St. Gallen";
            if (lower.Contains("_vs") || lower.Contains("valais") || lower.Contains("wallis")) return "Valais";
            if (lower.Contains("_gr") || lower.Contains("graubuenden") || lower.Contains("graubünden")) return "Graubünden";
            return null;
        }

        public static int QualityRank(string q)
        {
            switch ((q ?? "").ToLowerInvariant())
            {
                case "high": return 4;
                case "medium": return 3;
                case "low": return 2;
                case "x_low": return 1;
            }
            return 3;
        }

        // Only names whose gender is certain; the Piper catalog does not say.
        static readonly string[] Male = { "ryan", "joe", "john", "danny", "bryce", "kusal", "norman", "mike", "reza_ibrahim", "hfc_male", "alan", "northern_english_male", "tom", "gilles", "riccardo", "leonardo", "miro", "thorsten", "karlsson", "pavoque" };
        static readonly string[] Female = { "amy", "kathleen", "kristin", "lessac", "ljspeech", "hfc_female", "alba", "cori", "jenny_dioco", "southern_english_female", "siwis", "paola", "serena", "eva_k", "kerstin", "ramona" };

        public static string GenderHint(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string lower = name.ToLowerInvariant();
            if (lower == "swissdial_ag" || lower == "swissdial_be" || lower == "swissdial_bs" || lower == "swissdial_vs" || lower == "swissdial_zh") return "female";
            if (lower == "swissdial_gr" || lower == "swissdial_lu" || lower == "swissdial_sg") return "male";
            foreach (string m in Male) if (m == lower) return "male";
            foreach (string f in Female) if (f == lower) return "female";
            return "";
        }

        public static VoiceInfo ById(List<VoiceInfo> voices, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (VoiceInfo v in voices) if (v.Id == id) return v;
            return null;
        }

        // A name from a mission tag: exact name first, then part of a name; the language of the text wins, then the best quality.
        public static VoiceInfo Find(List<VoiceInfo> voices, string key, string family)
        {
            if (string.IsNullOrEmpty(key)) return null;
            VoiceInfo best = null;
            for (int pass = 0; pass < 2 && best == null; pass++)
            {
                foreach (VoiceInfo v in voices)
                {
                    bool hit = false;
                    foreach (string k in v.Keys)
                    {
                        if (pass == 0 ? string.Equals(k, key, StringComparison.OrdinalIgnoreCase) : k.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
                    }
                    if (!hit) continue;
                    if (best == null || Better(v, best, family)) best = v;
                }
            }
            return best;
        }

        static bool Better(VoiceInfo a, VoiceInfo b, string family)
        {
            bool fa = a.Family == family, fb = b.Family == family;
            if (fa != fb) return fa;
            return a.Rank > b.Rank;
        }

        static void ScanStt4sg(List<VoiceInfo> list)
        {
            foreach (string dialect in Stt4sgEngine.Dialects)
            {
                VoiceInfo e = new VoiceInfo();
                e.Id = "stt4sg:" + dialect;
                e.Engine = "stt4sg";
                e.Family = "de";
                string label;
                if (!Stt4sgEngine.DialectLabels.TryGetValue(dialect, out label)) label = dialect;
                e.Display = label + " (STT4SG) (online)";
                e.Keys = new string[] { "stt4sg:" + dialect, dialect, "de_" + dialect, "ch_" + dialect, "stt4sg_" + dialect };
                e.Rank = 4;
                e.QualityText = "Online";
                e.Short = label + " (STT4SG) (online)";
                list.Add(e);
            }
        }

        public static List<VoiceInfo> OfFamily(List<VoiceInfo> voices, string family)
        {
            List<VoiceInfo> r = new List<VoiceInfo>();
            foreach (VoiceInfo v in voices) if (v.Family == family) r.Add(v);
            return r;
        }

        // An online voice (STT4SG) sends the text to a server on the internet: it is used only when the user chose it (a fixed voice, or a pool that holds it), never
        // by the rule of the number of the actor and never when a random pool is empty.
        public static bool IsOnline(VoiceInfo v) { return v != null && v.Engine == "stt4sg"; }

        // the voices of the family that the program may take by itself (every voice that runs on this PC)
        public static List<VoiceInfo> AutoOfFamily(List<VoiceInfo> voices, string family)
        {
            List<VoiceInfo> r = new List<VoiceInfo>();
            foreach (VoiceInfo v in voices) if (v.Family == family && !IsOnline(v)) r.Add(v);
            return r;
        }
    }

    // The actors that must always have a voice (user request of 2026-10-19): the five of the crew, the dispatcher, the ground unit and the heli rescuer. For them
    // there is no "none": a missing voice, or one that is no longer installed, is replaced at once by a default (a Microsoft voice of the language when one is
    // installed, else an installed Piper voice; the dispatcher, the ground unit and the heli rescuer also draw at random, like the recommended profile), the program
    // tells it, and without any voice for a language that the service needs the service does not start.
    internal static class ActorRules
    {
        public static readonly int[] Main = new int[] { 1, 2, 3, 4, 5, 8, 9, 12 };
        // told to the mission (the tablet shows the message on the dispatch, briefing, audio options and checklist pages): how many main actors have no voice and
        // cannot get one (the voices are stopped), and how many got a default voice since the settings were last saved
        public const string VarMissing = "L:HMC_ACTORS_MISSING";
        public const string VarDefaulted = "L:HMC_ACTORS_DEFAULTED";
        public static bool IsMain(int actor) { return Array.IndexOf(Main, actor) >= 0; }

        // the languages the service needs voices for: the default language and the language of the pack that the mission uses
        public static List<string> Required(Settings s)
        {
            List<string> r = new List<string>();
            if (LangInfo.ByCode(s.DefaultLanguage) != null) r.Add(s.DefaultLanguage);
            if (!string.IsNullOrEmpty(s.BridgePack))
            {
                VoicePack p = VoicePacks.Find(s.BridgePack);
                string code = p != null ? p.Language : s.BridgePack;
                if (LangInfo.ByCode(code) != null && !r.Contains(code)) r.Add(code);
            }
            return r;
        }

        // assigned = it draws its voice (and the language has voices) or its voice is installed
        public static bool Assigned(Settings s, LangInfo li, int actor, List<VoiceInfo> voices)
        {
            ActorSetting a = s.Get(li.Code, actor);
            if (a.Random && Actors.CanDraw(actor)) return VoiceLibrary.AutoOfFamily(voices, li.Family).Count > 0;
            return VoiceLibrary.ById(voices, a.Voice) != null;
        }

        public static List<int> Missing(Settings s, LangInfo li, List<VoiceInfo> voices)
        {
            List<int> m = new List<int>();
            foreach (int a in Main) if (!Assigned(s, li, a, voices)) m.Add(a);
            return m;
        }

        public static VoiceInfo DefaultVoice(List<VoiceInfo> auto, int actor)
        {
            if (auto.Count == 0) return null;
            List<VoiceInfo> ms = auto.FindAll(delegate (VoiceInfo v) { return v.Engine == "windows"; });
            List<VoiceInfo> pool = ms.Count > 0 ? ms : auto;
            return pool[(actor - 1) % pool.Count];
        }

        // gives the missing actors of the language a default; returns the actors changed (the caller saves the settings)
        public static List<int> Fill(Settings s, LangInfo li, List<VoiceInfo> voices)
        {
            List<int> done = new List<int>();
            List<VoiceInfo> auto = VoiceLibrary.AutoOfFamily(voices, li.Family);
            if (auto.Count == 0) return done;
            foreach (int actor in Missing(s, li, voices))
            {
                ActorSetting a = s.Get(li.Code, actor);
                a.Voice = DefaultVoice(auto, actor).Id;
                a.Random = Actors.CanDraw(actor);
                done.Add(actor);
            }
            return done;
        }

        public static string Names(List<int> actors)
        {
            List<string> n = new List<string>();
            foreach (int a in actors) n.Add(Actors.Names[a - 1]);
            return string.Join(", ", n.ToArray());
        }
    }

    // The voices drawn at random (the user's request of 2026-10-16). An actor with Random takes one voice of its pool (every voice of the language when the pool
    // is empty) and keeps it until the mission asks for a new draw (<voices:shift> the dispatcher, <voices:dispatch> the ground unit and the heli rescuer).
    // The voices of the actors that are drawn are never the same, and they avoid the voices that the other actors have chosen; only when there are not enough
    // voices the rule is relaxed (first the voices of the chosen actors, then the draws of the others).
    internal static class VoiceDraw
    {
        static readonly object sync = new object();
        static readonly Dictionary<string, string> current = new Dictionary<string, string>();       // "EN|8" -> the voice id
        static readonly Dictionary<string, string> previous = new Dictionary<string, string>();      // the voice before the last redraw: a new draw avoids it when it can
        static readonly Random rng = new Random();

        static string Key(string lang, int actor) { return lang + "|" + actor; }

        // a new draw for these actors at the next use (all the languages)
        public static void Redraw(params int[] actors)
        {
            lock (sync)
            {
                List<string> drop = new List<string>();
                foreach (string k in current.Keys)
                {
                    int bar = k.IndexOf('|');
                    int a;
                    if (bar > 0 && int.TryParse(k.Substring(bar + 1), out a) && Array.IndexOf(actors, a) >= 0) drop.Add(k);
                }
                foreach (string k in drop) { previous[k] = current[k]; current.Remove(k); }
            }
        }

        public static void Reset() { lock (sync) { current.Clear(); previous.Clear(); } }

        public static string Current(string lang, int actor)
        {
            lock (sync) { string v; return current.TryGetValue(Key(lang, actor), out v) ? v : null; }
        }

        public static string Pick(Settings s, LangInfo li, int actor, List<VoiceInfo> voices)
        {
            lock (sync)
            {
                ActorSetting me = s.Get(li.Code, actor);
                bool automatic = me.Pool == null || me.Pool.Count == 0;
                // An empty pool means "any voice that runs on this PC": online voices are only taken when the user put them in an explicit pool.
                List<VoiceInfo> fam = automatic ? VoiceLibrary.AutoOfFamily(voices, li.Family) : VoiceLibrary.OfFamily(voices, li.Family);
                string have;
                if (current.TryGetValue(Key(li.Code, actor), out have) && VoiceLibrary.ById(fam, have) != null && InPool(me, have)) return have;
                List<VoiceInfo> cand = new List<VoiceInfo>();
                foreach (VoiceInfo v in fam) if (InPool(me, v.Id)) cand.Add(v);
                if (cand.Count == 0) cand = VoiceLibrary.AutoOfFamily(voices, li.Family);   // the pool has no installed voice: every voice of the language that runs on this PC
                if (cand.Count == 0) return null;
                List<string> usedFixed = new List<string>(), usedDrawn = new List<string>();
                for (int a = 1; a <= Actors.Count; a++)
                {
                    if (a == actor) continue;
                    ActorSetting o = s.Get(li.Code, a);
                    if (o.Random)
                    {
                        string d;
                        if (current.TryGetValue(Key(li.Code, a), out d)) usedDrawn.Add(d);
                    }
                    else if (!string.IsNullOrEmpty(o.Voice)) usedFixed.Add(o.Voice);
                }
                List<VoiceInfo> best = Without(cand, usedFixed, usedDrawn);
                if (best.Count == 0) best = Without(cand, null, usedDrawn);
                if (best.Count == 0) best = cand;
                string before;
                if (previous.TryGetValue(Key(li.Code, actor), out before) && best.Count > 1)
                {
                    List<VoiceInfo> other = new List<VoiceInfo>();
                    foreach (VoiceInfo v in best) if (v.Id != before) other.Add(v);
                    if (other.Count > 0) best = other;
                }
                string pick = best[rng.Next(best.Count)].Id;
                current[Key(li.Code, actor)] = pick;
                Ctx.Log("[VOICE] drawn for " + Actors.Names[actor - 1] + " (" + li.Code + "): " + pick);
                return pick;
            }
        }

        static bool InPool(ActorSetting a, string id)
        {
            return a.Pool == null || a.Pool.Count == 0 || a.Pool.Contains(id);
        }

        static List<VoiceInfo> Without(List<VoiceInfo> cand, List<string> a, List<string> b)
        {
            List<VoiceInfo> r = new List<VoiceInfo>();
            foreach (VoiceInfo v in cand)
                if ((a == null || !a.Contains(v.Id)) && (b == null || !b.Contains(v.Id))) r.Add(v);
            return r;
        }
    }

    internal sealed class Plan
    {
        public VoiceInfo Voice;
        public double Speed;
        public string Lang;
        public int Actor;
        public double Volume = 100;
        public bool Radio;
        public string Beep;
        public string Fx;
        public bool Wind;
        public bool Far;
        public string Note;
    }

    internal static class Resolver
    {
        // No voice chosen for the actor: one of the family by the number of the actor. The technicians are the exception: Technician male (6) takes a male
        // voice and Technician female (7) a female one when the family has them (the gender is the one the voice list shows), so that the voice always
        // follows the technician of the scene; without such a voice the rule by number applies.
        internal static VoiceInfo FallbackVoice(List<VoiceInfo> fam, int actor)
        {
            if (fam.Count == 0) return null;
            if (actor == 6 || actor == 7)
            {
                string want = actor == 7 ? " - female" : " - male";
                List<VoiceInfo> match = fam.FindAll(delegate (VoiceInfo x) { return x.Display != null && x.Display.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0; });
                if (match.Count > 0) return match[0];
            }
            return fam[(actor - 1) % fam.Count];
        }

        public static Plan Resolve(Segment seg, Settings s, List<VoiceInfo> voices, VoiceInfo previewVoice = null)
        {
            Plan p = new Plan();
            LangInfo li = LangInfo.ByCode(seg.Lang);
            string note = "";
            if (li == null)
            {
                if (seg.Lang != null) note += "language " + seg.Lang + " not supported, using " + s.DefaultLanguage + "; ";
                li = LangInfo.ByCode(s.DefaultLanguage) ?? LangInfo.All[0];
            }
            p.Lang = li.Code;
            p.Actor = seg.Actor > 0 ? seg.Actor : 1;
            ActorSetting a = s.Get(li.Code, p.Actor);

            VoiceInfo v = previewVoice;
            if (v == null && !string.IsNullOrEmpty(seg.Voice))
            {
                v = VoiceLibrary.Find(voices, seg.Voice, li.Family);
                if (v == null) note += "voice '" + seg.Voice + "' not installed, using the actor voice; ";
            }
            bool forced = v != null;
            if (v == null)
            {
                v = VoiceLibrary.ById(voices, a.Random ? VoiceDraw.Pick(s, li, p.Actor, voices) : a.Voice);
                if (v == null && ActorRules.IsMain(p.Actor) && Ctx.ActorAlert != null) Ctx.ActorAlert(p.Actor, li.Code);
                // Issue 109: a segment with an explicit language tag is spoken by a voice of that language, never by the voice an actor has in another slot.
                if (v != null && seg.Lang != null && v.Family != li.Family) { note += "voice " + v.Display + " is not " + li.Name + ": using a " + li.Name + " voice; "; v = null; }
                else if (v != null && v.Family != li.Family && !string.IsNullOrEmpty(a.Voice)) { /* kept: the user chose it */ }
                if (v == null)
                {
                    List<VoiceInfo> fam = VoiceLibrary.AutoOfFamily(voices, li.Family);
                    if (fam.Count > 0) v = FallbackVoice(fam, p.Actor);
                    else
                    {
                        if (seg.Lang == null) foreach (VoiceInfo any in voices) if (!VoiceLibrary.IsOnline(any)) { v = any; break; }
                        if (v != null) note += "no " + li.Name + " voice installed; ";
                        else if (seg.Lang != null) note += "no " + li.Name + " voice installed, line skipped; ";
                    }
                }
            }
            p.Voice = v;
            p.Speed = seg.Speed > 0 ? seg.Speed : ((forced && seg.Actor == 0) ? 1.0 : a.Speed);
            p.Volume = seg.Volume >= 0 ? seg.Volume : 100;
            p.Radio = seg.Radio == 1;
            p.Beep = seg.Beep;
            p.Fx = seg.Fx;
            p.Wind = seg.Wind;
            p.Far = seg.Far;
            p.Note = note;
            return p;
        }
    }
}
