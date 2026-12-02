using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HPGMissionCompanion;

// The voice command controller with a fake recognizer, a fake simulator transport that plays the mission side, and a manual clock.
// No microphone, no simulator, no keyboard hook is touched.
internal static class SpeechControllerTests
{
    sealed class Input : ISpeechInput
    {
        public event Action<string, float> Recognized;
        public event Action<string> Failed;
        public bool Opened;
        public void Start(CultureInfo culture, string[] phrases) { Opened = true; }
        public void Say(string text, float confidence = 0.95f) { Recognized?.Invoke(text, confidence); }
        public void Break() { Failed?.Invoke("microphone unplugged"); }
        public void Dispose() { }
    }

    // The mission side of the mailbox, as the generated macros behave: a request with the right session and an available action is answered 1.
    sealed class Mission : IMissionSpeechTransport
    {
        readonly MissionSpeechContract contract;
        readonly Func<long> now;
        public readonly Dictionary<string, double> Values = new Dictionary<string, double>();
        public readonly List<string> Clicked = new List<string>();
        public bool Connected = true;
        public bool WithholdAck;
        public int ForceResult; // the mission answers this instead of the click (a condition that changed after the request)
        public Mission(MissionSpeechContract contract, Func<long> now)
        {
            this.contract = contract; this.now = now;
            Reload(10);
        }
        public void Reload(double session)
        {
            Values[contract.ContractVar] = contract.ContractCode; Values[contract.SessionVar] = session; Values[contract.ReadyVar] = 1;
            Values[contract.RequestSessionVar] = 0; Values[contract.RequestCommandVar] = 0; Values[contract.RequestSequenceVar] = 0;
            Values[contract.AckSequenceVar] = 0; Values[contract.AckResultVar] = 0;
            foreach (var action in contract.Actions) Values[action.AvailableVar] = 0;
        }
        public void Lose() { Values[contract.SessionVar] = 0; Values[contract.ReadyVar] = 0; }
        public void Show(string id, bool visible) { Values[contract.Actions.First(a => a.Id == id).AvailableVar] = visible ? 1 : 0; }
        public MissionSpeechSnapshot Read() { return new MissionSpeechSnapshot { Connected = Connected, ReceivedAt = now(), Values = new Dictionary<string, double>(Values) }; }
        public void Publish(IReadOnlyList<MissionSpeechWrite> request)
        {
            foreach (var write in request) Values[write.Variable] = write.Value;
            // the mission loop: wrong session or hidden button = 2, otherwise the click = 1; result first, then the acknowledgement sequence
            var action = contract.Actions.FirstOrDefault(a => a.Code == (int)Values[contract.RequestCommandVar]);
            bool ok = Values[contract.RequestSessionVar] == Values[contract.SessionVar] && action != null && Values[action.AvailableVar] == 1;
            if (ok && ForceResult == 0) Clicked.Add(action.Id);
            if (WithholdAck) return;
            Values[contract.AckResultVar] = ForceResult != 0 ? ForceResult : ok ? 1 : 2;
            Values[contract.AckSequenceVar] = Values[contract.RequestSequenceVar];
        }
    }

    // Feedback sounds of the push to talk: played only when the radio can work, in the right order, and every option honoured. No sound card is opened.
    static void PttSoundTests(Action<bool, string> check, string text)
    {
        long time = 1000;
        Func<long> clock = () => time;
        var originalGate = PlaybackSpeechGate.Current;
        var originalSettings = Ctx.Settings;
        var originalAudio = Ctx.AudioDir;
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RE-Ptt-" + Guid.NewGuid().ToString("N"));
        PlaybackSpeechGate.Current = new PlaybackSpeechGate(clock);
        Ctx.Settings = new Settings();
        Ctx.AudioDir = folder;
        var sounds = new List<string>();
        var spoken = new List<string>();
        PttFeedback.Sink = (file, level) => sounds.Add(file + "@" + level);
        PttFeedback.Master = () => 100;
        SpeechController.SpeakRefused = words => { lock (spoken) spoken.Add(words); };
        SpeechController.RefusedWordsDelayMs = 0;
        var contract = SpeechController.ParseContract(text, "EN", "en-US");
        var mission = new Mission(contract, clock);
        var input = new Input();
        mission.Reload(20);
        SpeechController.StartCore(contract, "EN", "en-US", () => input, mission, clock, false);
        Action<int> tick = ms => { time += ms; SpeechController.Tick(); };
        Action hold = () => { SpeechController.HostPtt(true); tick(50); };
        Action letGo = () => { SpeechController.HostPtt(false); tick(800); };
        try
        {
            tick(100); tick(600);
            hold(); letGo();
            check(sounds.SequenceEqual(new[] { "click.wav@70" }), "Without battery and GPCP switch only the click of the press sounds");
            sounds.Clear();
            mission.Values[SimLink.CtxRadio] = 1; mission.Values[SimLink.CtxCarls] = 0;
            hold(); letGo();
            mission.Values[SimLink.CtxCarls] = 2;
            hold(); letGo();
            // Issue 118: the sounds of the push to talk need power only; CARLS (the dispatcher group link) is for radio messages, not for the commands to the copilot.
            check(sounds.Where(s => !s.StartsWith("nack.wav")).SequenceEqual(new[] { "click.wav@70", "squelch.wav@70", "click.wav@70", "squelch.wav@70" }), "The sounds play with the battery on and the CARLS not connected (0 or connecting): ");
            sounds.Clear();
            mission.Values[SimLink.CtxRadio] = 0; mission.Values[SimLink.CtxPower] = 0; mission.Values[SimLink.CtxCarls] = 1;
            hold(); letGo();
            check(sounds.SequenceEqual(new[] { "click.wav@70" }), "Without power only the click sounds, even with the CARLS connected");
            mission.Connected = false;
            mission.Values[SimLink.CtxRadio] = 1;
            hold(); letGo();
            check(sounds.All(s => s.StartsWith("click.wav")), "With the simulator link down only the click of the press sounds");
            mission.Connected = true; tick(100); sounds.Clear();

            mission.Values[SimLink.CtxRadio] = 0; mission.Values[SimLink.CtxPower] = 1; // GPCP switch alone powers the radio
            hold(); letGo();
            check(sounds.Where(s => !s.StartsWith("nack.wav")).SequenceEqual(new[] { "click.wav@70", "squelch.wav@70" }), "Press click and squelch at the release (GPCP switch, CARLS connected)");

            // an accepted command: press, tone, release
            tick(100); System.Threading.Thread.Sleep(300); sounds.Clear(); time += 2000; mission.Show("begin_hoist_up", true); tick(100);
            hold(); input.Say("hoist up"); tick(50); tick(50); letGo();
            check(mission.Clicked.Contains("begin_hoist_up") && sounds.Where(s => !s.StartsWith("nack.wav")).SequenceEqual(new[] { "click.wav@70", "ack.wav@70", "squelch.wav@70" }), "A carried-out command plays the acknowledgement tone between press and release");
            check(spoken.Count == 0, "An accepted command says nothing (the readback comes from the mission)");

            // refused before it was sent (its button is hidden), then refused by the mission
            sounds.Clear(); time += 2000; mission.Show("begin_hoist_up", false); tick(100);
            hold(); input.Say("hoist up"); tick(50); tick(50); letGo();
            check(sounds.SequenceEqual(new[] { "click.wav@70", "nack.wav@70", "squelch.wav@70" }), "A command that is not available plays the refusal tone");
            check(System.Threading.SpinWait.SpinUntil(() => { lock (spoken) return spoken.Count == 1; }, 2000) && spoken[0] == "Not available now", "A refusal also says Not available now");
            sounds.Clear(); time += 2000; mission.Show("begin_hoist_up", true); mission.ForceResult = 2; tick(100);
            hold(); input.Say("hoist up"); tick(50); tick(50); letGo(); mission.ForceResult = 0;
            check(sounds.SequenceEqual(new[] { "click.wav@70", "nack.wav@70", "squelch.wav@70" }), "A command refused by the mission plays the refusal tone");

            // Issue 157: presses with nothing heard write their cause, and a run of them restarts the recognizer.
            var pressLog = new List<string>(); var previousLog = Ctx.Log; Ctx.Log = line => { lock (pressLog) pressLog.Add(line); };
            mission.Values[SimLink.CtxRadio] = 1; time += 2000; tick(100);
            time += 31000; for (var press = 0; press < 6; press++) { hold(); letGo(); }
            string[] lines; lock (pressLog) lines = pressLog.ToArray();
            check(lines.Count(line => line.Contains("PTT press ended without a recognition result")) >= 3, "Every press without a result writes its cause: " + string.Join(" | ", lines.Select(l => l.Length > 60 ? l.Substring(0, 60) : l)));
            check(lines.Any(line => line.Contains("Recognizer restarted after 3 empty presses")), "Three empty presses in a row restart the recognizer: " + string.Join(" | ", lines.Where(l => l.Contains("estart"))));
            input.Say("hoist up"); hold(); tick(50); tick(50); letGo();
            Ctx.Log = previousLog;

            // Issue 157 C04: the bridge becoming unavailable and available again is written once each, so a silent press is explained by the log.
            var bridgeLog = new List<string>(); var keepLog = Ctx.Log; Ctx.Log = line => { lock (bridgeLog) bridgeLog.Add(line); };
            time += 2000; mission.Reload(13); mission.Show("begin_hoist_up", true); tick(100); tick(100); tick(600); tick(100);
            Ctx.Log = keepLog;
            string[] bridgeLines; lock (bridgeLog) bridgeLines = bridgeLog.ToArray();
            check(bridgeLines.Count(l => l.Contains("Mission speech bridge not available")) == 1 && bridgeLines.Count(l => l.Contains("Mission speech bridge available.")) == 1,
                "The loss and the return of the mission speech bridge are each logged once: " + string.Join(" | ", bridgeLines.Where(l => l.Contains("bridge"))));

            // the options
            var ptt = Ctx.Settings.Ptt;
            sounds.Clear(); time += 2000; tick(100);
            ptt.AckTones = false; ptt.NackTones = false; ptt.Press = "Beep2"; ptt.Release = "Beep"; ptt.Volume = 40;
            hold(); input.Say("hoist up"); tick(50); tick(50); letGo();
            check(sounds.SequenceEqual(new[] { "beep2.wav@40", "beep2.wav@40" }), "Tones off, chosen press and release sounds and their volume");
            sounds.Clear(); ptt.Release = "Squelch"; ptt.Squelch = false; ptt.Press = "None";
            hold(); letGo();
            check(sounds.Count == 0, "Press none and squelch off play nothing");
            ptt.Squelch = true; ptt.Press = "Click"; ptt.Enabled = false;
            hold(); letGo();
            check(sounds.Count == 0, "The master switch silences the press and release sounds");
            ptt.Enabled = true; ptt.Volume = 70; ptt.Sidetone = true; ptt.SidetoneVolume = 25; PttFeedback.Master = () => 50;
            hold(); letGo();
            check(sounds.SequenceEqual(new[] { "click.wav@35", "sidetone@25", "squelch.wav@35" }) || sounds.SequenceEqual(new[] { "sidetone@25", "click.wav@35", "squelch.wav@35" }), "Sidetone starts with the press, and the sounds follow the master volume");
        }
        finally
        {
            SpeechController.Stop();
            PttFeedback.Sink = null; PttFeedback.Master = () => 100; SpeechController.SpeakRefused = null; SpeechController.RefusedWordsDelayMs = 800;
            PlaybackSpeechGate.Current = originalGate; Ctx.Settings = originalSettings;
        }

        // the default files: made when missing, never replaced, the squelch lasts 80 to 150 ms
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(folder, "ptt"));
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "ptt", "click.wav"), "mine");
            Ctx.Settings = new Settings();
            PttFeedback.EnsureFiles();
            var names = new[] { "click.wav", "beep1.wav", "beep2.wav", "squelch.wav", "ack.wav", "nack.wav" };
            check(names.All(name => System.IO.File.Exists(System.IO.Path.Combine(folder, "ptt", name))), "The six push to talk sounds exist in Audio\\ptt");
            check(System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "ptt", "click.wav")) == "mine", "A sound the user replaced is never overwritten");
            var squelch = System.IO.File.ReadAllBytes(System.IO.Path.Combine(folder, "ptt", "squelch.wav"));
            var seconds = (squelch.Length - 44) / 2.0 / 22050;
            check(seconds >= 0.08 && seconds <= 0.15, "The squelch tail lasts between 80 and 150 ms");
            check(Math.Abs(SyntheticNotificationAudio.Render(squelch, 50, 100).Length - squelch.Length) < 100, "The sounds are valid wav files the program can scale");
        }
        finally { Ctx.Settings = originalSettings; Ctx.AudioDir = originalAudio; try { System.IO.Directory.Delete(folder, true); } catch (System.IO.IOException) { } }

        // the options belong to the profiles
        var source = new Settings();
        source.Ptt.Press = "Beep1"; source.Ptt.Release = "None"; source.Ptt.Sidetone = true; source.Ptt.SidetoneVolume = 55; source.Ptt.Volume = 33; source.Ptt.AckTones = false;
        var json = Profiles.ToJson(Profiles.FromSettings(source, "x", "", true));
        var target = new Settings();
        Profiles.Apply(Profiles.Parse(json), target);
        check(target.Ptt.Press == "Beep1" && target.Ptt.Release == "None" && target.Ptt.Sidetone && target.Ptt.SidetoneVolume == 55 && target.Ptt.Volume == 33 && !target.Ptt.AckTones, "The push to talk options are saved and loaded with a settings profile");
        var recommended = Profiles.Recommended().Ptt;
        check(recommended.Enabled && recommended.Press == "Click" && recommended.Squelch && !recommended.Sidetone && recommended.SidetoneVolume == 30 && recommended.AckTones && recommended.NackTones, "The recommended profile carries the defaults: click, squelch on, sidetone off at 30, tones on");
        var bad = new PttSettings { Press = "Nonsense", Release = "x", Volume = 400, SidetoneVolume = -5 };
        bad.Normalize();
        check(bad.Press == "Click" && bad.Release == "Squelch" && bad.Volume == 100 && bad.SidetoneVolume == 0, "Out-of-range push to talk options are corrected");
    }

    static object Get(object state, string name) { return state.GetType().GetProperty(name).GetValue(state, null); }

    internal static void Run(Action<bool, string> check)
    {
        // the embedded contract: 33 actions, four languages, distinct codes and variables
        var text = SpeechController.EmbeddedContractText();
        foreach (var pair in new[] { "EN:en-US", "DE:de-DE", "IT:it-IT", "FR:fr-FR" })
        {
            var parts = pair.Split(':');
            var parsed = SpeechController.ParseContract(text, parts[0], parts[1]);
            using (var validation = new SpeechCommands(() => { throw new InvalidOperationException(); }))
                validation.Configure(parsed.Culture, parsed.Actions.SelectMany(a => a.Phrases.Select(p => new SpeechPhrase { Phrase = p, Command = a.Id })), parsed.Actions.Select(a => a.Id));
            check(parsed.Actions.Length == 50 && parsed.Actions.Select(a => a.Code).Distinct().Count() == 50 && parsed.Schema == 1 && parsed.ContractCode == 1,
                "The embedded speech contract has 50 distinct commands and a valid " + parts[0] + " grammar");
        }
        bool rejected = false;
        try { SpeechController.Start(new Dictionary<string, object> { { "Language", "EN" } }); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && !SpeechController.Active, "The microphone is not opened without an explicit consent");
        rejected = false;
        try { SpeechController.ResolveCulture("", "DE", new[] { "en-US", "en-GB" }); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && SpeechController.ResolveCulture("", "EN", new[] { "de-DE", "en-GB" }) == "en-GB" && SpeechController.ResolveCulture("", "EN", new[] { "en-GB", "en-US" }) == "en-US" && SpeechController.ResolveCulture("en-US", "EN", new[] { "en-GB", "en-US" }) == "en-US",
            "The recognizer follows the language, and a missing recognizer is reported");

        long time = 1000;
        Func<long> clock = () => time;
        var originalGate = PlaybackSpeechGate.Current;
        PlaybackSpeechGate.Current = new PlaybackSpeechGate(clock);
        var contract = SpeechController.ParseContract(text, "EN", "en-US");
        var mission = new Mission(contract, clock);
        var input = new Input();
        var lifecycle = new List<string>();
        var previousLog = Ctx.Log;
        Ctx.Log = line => { previousLog(line); if (line.StartsWith("[SPEECH] action=")) lifecycle.Add(line); };
        mission.Reload(10);
        SpeechController.StartCore(contract, "EN", "en-US", () => input, mission, clock, false);
        Action<int> tick = ms => { time += ms; SpeechController.Tick(); };
        Action<string> say = phrase => input.Say(phrase);
        try
        {
            check(SpeechController.Active && input.Opened, "Voice commands open the recognizer only after an explicit start");
            tick(100); tick(600);
            check((bool)Get(SpeechController.State(), "MissionReady"), "The handshake with the mission completes by itself");

            mission.Show("begin_hoist_up", true);
            SpeechController.HostPtt(true); tick(50);
            using (var recorded = PlaybackSpeechGate.Current.Begin())
            {
                say("hoist up"); // Playback started between two controller ticks.
                tick(50);
                check(mission.Clicked.Count == 0 && !(bool)Get(SpeechController.State(), "Armed"),
                    "Playback immediately rejects echo recognition and disarms PTT");
                using (PlaybackSpeechGate.Current.Begin()) { }
                tick(600);
                check(PlaybackSpeechGate.Current.IsBlocked, "Overlapping playback remains suppressed until all clips finish");
            }
            tick(300); say("hoist up"); tick(50);
            check(mission.Clicked.Count == 0 && PlaybackSpeechGate.Current.IsBlocked, "Buffered playback tail remains suppressed");
            tick(200);
            check(!PlaybackSpeechGate.Current.IsBlocked && !(bool)Get(SpeechController.State(), "Armed"), "Ending playback does not rearm a held PTT");
            SpeechController.HostPtt(false); tick(800);

            // push to talk from the host button: the phrase becomes one request, answered by the mission
            mission.Show("begin_hoist_up", true);
            tick(100);
            SpeechController.HostPtt(true); tick(50);
            check((bool)Get(SpeechController.State(), "Armed"), "Holding the push to talk opens the command window");
            say("hoist up"); tick(50); tick(50);
            check(mission.Clicked.SequenceEqual(new[] { "begin_hoist_up" }), "A spoken command clicks the visible button through the mission");
            SpeechController.HostPtt(false); tick(800);
            check(!(bool)Get(SpeechController.State(), "Armed") && ((string)Get(SpeechController.State(), "Outcome")).StartsWith("Done"), "The window closes after the release and the result is reported");

            // words with no push to talk are ignored
            say("hoist up"); tick(50);
            check(mission.Clicked.Count == 1, "Speech without the push to talk never reaches the mission");

            // a hidden button: nothing is sent, the reason is given
            time += 2000;
            mission.Show("begin_hoist_up", false); tick(100);
            SpeechController.HostPtt(true); tick(50); say("hoist up"); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Count == 1 && ((string)Get(SpeechController.State(), "Outcome")).Contains("not available"), "A command whose button is hidden is refused with its reason");

            // a word shared by several commands: only one visible button runs, two visible buttons are refused, never guessed
            time += 2000;
            mission.Show("ambuloadlock", true); tick(100);
            SpeechController.HostPtt(true); tick(50); say("load"); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Last() == "ambuloadlock", "The single word \"load\" runs the only visible command that carries it");
            time += 2000;
            mission.Show("ambulance_second", true); tick(100);
            int before = mission.Clicked.Count;
            SpeechController.HostPtt(true); tick(50); say("load"); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Count == before && ((string)Get(SpeechController.State(), "Outcome")).Contains("more than one"), "A shared word with two visible buttons is refused, not guessed");
            time += 2000;
            SpeechController.HostPtt(true); tick(50); say("unload to ambulance"); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Count == before, "A phrase for a hidden command does not click another one");

            // confidence: a single word needs more than a phrase
            time += 2000;
            mission.Show("begin_gnd_loading", true); tick(100);
            SpeechController.HostPtt(true); tick(50); input.Say("ground", 0.86f); tick(50);
            check(mission.Clicked.Count == before && (string)Get(SpeechController.State(), "HeardNote") == "low confidence", "A single word below 0.88 confidence is refused");
            input.Say("ground", 0.95f); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Last() == "begin_gnd_loading", "The single word \"ground\" starts the ground loading when its button is visible");

            // the late answer of the recognizer after the release (inside the grace) still counts
            time += 2000;
            mission.Show("skid_landing", true); tick(100);
            SpeechController.HostPtt(true); tick(50); SpeechController.HostPtt(false); tick(300); say("skid landing"); tick(50); tick(50);
            check(mission.Clicked.Last() == "skid_landing", "A phrase recognized just after the release still counts");
            time += 2000;
            SpeechController.HostPtt(true); tick(50); SpeechController.HostPtt(false); tick(50); tick(1000); int skid = mission.Clicked.Count; say("skid landing"); tick(50);
            check(mission.Clicked.Count == skid, "A phrase recognized long after the release is ignored");

            // mission reload: new session, the bridge shakes hands again and works
            time += 2000;
            mission.Reload(11); mission.Show("heli_rescue_here", true); tick(100); tick(600);
            check((bool)Get(SpeechController.State(), "MissionReady"), "A reloaded mission is picked up with its new session");
            SpeechController.HostPtt(true); tick(50); say("drop rescuer here"); tick(50); SpeechController.HostPtt(false); tick(800);
            check(mission.Clicked.Last() == "heli_rescue_here", "Commands work after a mission reload");


            // The mission loop consumes a request but withholds its reply. The controller must remain usable.
            lifecycle.Clear();
            mission.WithholdAck = true;
            time += 2000; SpeechController.HostPtt(true); tick(50); say("drop rescuer here"); tick(50);
            SpeechController.HostPtt(false); tick(50); tick(2700);
            var lost = mission.Values[contract.RequestSequenceVar];
            check((string)Get(SpeechController.State(), "OutcomeCode") == "timeout" && (bool)Get(SpeechController.State(), "MissionReady"),
                "An unanswered command keeps its localized result visible while the next press is available");
            SpeechController.HostPtt(true); tick(50); say("drop rescuer here"); tick(50);
            var replacement = mission.Values[contract.RequestSequenceVar];
            mission.Values[contract.AckSequenceVar] = lost; tick(50);
            check(replacement == lost + 1 && (string)Get(SpeechController.State(), "OutcomeCode") == "sent-replaced",
                "A late mission reply cannot replace the current controller result");
            mission.Values[contract.AckSequenceVar] = replacement; tick(50);
            check((string)Get(SpeechController.State(), "OutcomeCode") == "done", "Only the replacement acknowledgement clears the warning");
            check(lifecycle.Count == 4 && lifecycle[1].Contains("outcome=timeout elapsedMs=2750") &&
                lifecycle[3].Contains("outcome=done elapsedMs=100"), "The production speech log contains both sequences and their real wait times");
            foreach (var line in lifecycle) Console.WriteLine("Withheld-ack mission fixture " + line);
            mission.WithholdAck = false; SpeechController.HostPtt(false); tick(50); tick(800);

            // the microphone: testing it needs no mission
            time += 2000;
            mission.Connected = false; tick(600);
            SpeechController.HostPtt(true); tick(50); say("hoist up"); tick(50);
            check((string)Get(SpeechController.State(), "Heard") == "hoist up", "The microphone test shows what was heard even without the mission");
            SpeechController.HostPtt(false); tick(800);
            mission.Connected = true;
            input.Break(); tick(100);
            check((string)Get(SpeechController.State(), "Mic") == "Error", "A lost microphone is reported");
            tick(3100); tick(50);
            check((string)Get(SpeechController.State(), "Mic") == "Ready", "A lost microphone is reopened after a pause");
        }
        finally { SpeechController.Stop(); Ctx.Log = previousLog; PlaybackSpeechGate.Current = originalGate; }
        PttSoundTests(check, text);
        check(!SpeechController.Active && (string)Get(SpeechController.State(), "Mic") == "Off", "Stopping closes the recognizer and clears the state");
    }
}
