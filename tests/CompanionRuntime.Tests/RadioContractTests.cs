using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HPGMissionCompanion;

internal static class RadioContractTests
{
    const string CrewZone = "L:HMC_ZONE_CREW";
    static VoicePack pack;

    internal static void Run(string root, Action<bool, string> require)
    {
        var settings = Ctx.Settings; var packs = VoicePacks.Packs; var log = Ctx.Log;
        var failures = new List<string>();
        Action<bool, string> check = (ok, name) => { if (ok) require(true, name); else failures.Add(name); };
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Log = _ => { };
            pack = new VoicePack { Name = "RADIO-CONTRACT", Version = 1, Vcp = "TEST" };
            VoicePacks.Packs = new List<VoicePack> { pack };
            Context(3, 1, 0, 1, 0);
            check(Say.WatchNames().Contains(CrewZone), "Synthetic context subscribes to the mission crew-distance variable");

            foreach (var actor in new[] { 1, 4, 12 })
            foreach (var mode in new[] { "auto", "on", "off" })
            foreach (var zone in new[] { 0, 1, 2, 3, 4 })
            {
                Context(3, 1, 0, 0, zone);
                var line = Message(actor, mode);
                check(VoiceAt(line, zone), "Unlinked crew follows distance: actor " + actor + ", " + mode + ", zone " + zone);
            }
            foreach (var zone in new[] { 0, 1, 2, 3, 4 })
            {
                Context(0, 1, 0, 1, zone);
                check(VoiceAt(Message(4, "auto"), zone), "Outside-to-outside crew uses the published distance: " + zone);
                Context(31, 0, 0, 0, zone);
                check(VoiceAt(Message(4, "auto"), 0), "Entire crew inside without power is not attenuated by an outside zone: " + zone);
            }
            foreach (var power in new[] { 0, 1 })
            foreach (var gpcp in new[] { 0, 1 })
            foreach (var carls in new[] { 0, 1, 2 })
            {
                Context(3, power, gpcp, carls, 2);
                var line = Message(4, "auto");
                var connected = (power == 1 || gpcp == 1) && carls == 1;
                check(connected ? IsEffect(line, null) : VoiceAt(line, 2), "Polycon power/CARLS matrix " + power + "/" + gpcp + "/" + carls);
                check(connected ? IsEffect(Message(2, "ext"), "ext") : Message(2, "ext") == null,
                    "Station calls retain external class or silence " + power + "/" + gpcp + "/" + carls);
                check(connected ? IsEffect(Plain("<actor2><radio:ext>station"), "ext") : Plain("<actor2><radio:ext>station") == null,
                    "Explicit station tags obey the same link gate " + power + "/" + gpcp + "/" + carls);
            }
            // User rule 2026-11-19: in flight the crew aboard (hoist operator) is on the intercom even with the CARLS off or a crew member outside; on the ground the usual rules apply.
            foreach (var carls in new[] { 0, 1 })
            {
                Context(3, 1, 0, carls, 2); Observe(SimLink.CtxAir, 1);
                check(IsEffect(Message(2, "auto"), "ics"), "Airborne: aboard crew speaks on the intercom with a crew member outside, CARLS " + carls);
                Context(3, 1, 0, carls, 2); Observe(SimLink.CtxAir, 0);
                check(carls == 1 ? IsEffect(Message(2, "auto"), null) : VoiceAt(Message(2, "auto"), 2), "On the ground the usual rules apply, CARLS " + carls);
            }
            Context(3, 1, 0, 0, 3);
            check(VoiceAt(Plain("<actor4>plain crew"), 3) && VoiceAt(Plain("<actor4><radio>polycon"), 3),
                "Plain crew and explicit polycon tags fall back to the same distance voice");
            Context(31, 0, 0, 0, 0);
            check(VoiceAt(Plain("<actor2><ics>intercom"), 0), "Explicit intercom becomes voice without power");
            Context(31, 0, 1, 0, 4);
            check(IsEffect(Message(2, "auto"), "ics"), "GPCP alone powers inside-to-inside intercom independently of CARLS");
            Context(31, 1, 0, 1, 3);
            check(IsEffect(Message(1, "on"), null) && IsEffect(Plain("<actor1><radio>rescuer call"), null),
                "Explicit polycon class is retained for a rescuer outside the five-seat mask");
            Observe(SimLink.CtxCarls, 0);
            check(VoiceAt(Message(1, "on"), 3), "Unlinked explicit rescuer call uses crew distance even when all five seats are aboard");

            // Reset must not inherit connected or disconnected switches from the previous audio session.
            Context(3, 0, 1, 1, 4);
            Reset(); Observe(SimLink.CtxValid, 1); Observe(SimLink.CtxHeliOff, 1); Observe(SimLink.CtxExist, 31); Observe(SimLink.CtxCrew, 31);
            check(VoiceAt(Message(2, "auto"), 0), "Session reset clears old GPCP power before helicopter-off fallback");
            Context(3, 1, 0, 0, 4);
            Reset(); Observe(SimLink.CtxValid, 1); Observe(SimLink.CtxRadio, 1); Observe(SimLink.CtxExist, 31); Observe(SimLink.CtxCrew, 3);
            check(IsEffect(Message(4, "auto"), null), "Session reset clears old CARLS state and retains legacy unread-sample compatibility");
            Observe(SimLink.CtxCarls, 0);
            check(VoiceAt(Message(4, "auto"), 0), "Session reset clears the previous flight's out-of-range crew zone");
            foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1d, 99d, 1.5d })
            {
                Observe(CrewZone, 4); Observe(CrewZone, value);
                check(VoiceAt(Message(4, "auto"), 0), "Invalid crew-zone sample falls back to unknown, not the stale zone: " + value);
            }
            Context(3, 1, 0, 1, 2); Observe(SimLink.CtxCarls, double.NaN);
            check(VoiceAt(Message(4, "auto"), 2), "Non-finite CARLS does not become a connected legacy sentinel");
            Context(31, 0, 0, 0, 0); Observe(SimLink.CtxPower, double.PositiveInfinity);
            check(VoiceAt(Message(2, "auto"), 0), "Non-finite GPCP does not enable intercom");

            Context(3, 0, 0, 0, 4); Observe(SimLink.CtxZoneTech, 2);
            pack.Messages["CASE"] = new PackMessage { Key = "CASE", Actor = 2, Radio = "auto", ToTech = true, Options = new List<string> { "technician" } };
            check(VoiceAt(ResolvePack(), 0), "Technician recipient keeps its independent zone, not the crew zone");
            TaggedActors(check);
            LegacyPacks(root, check);
            EffectOptions(check);
            SquelchTailTests(check);
            check(Ctx.Player == null && !SimLink.Connected, "Transmission tests never launch playback or SimConnect");
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; VoicePacks.Packs = packs; Ctx.Log = log; pack = null; }
        require(failures.Count == 0, "Radio contract failures: " + string.Join("; ", failures));
    }

    static void SquelchTailTests(Action<bool, string> check)
    {
        var asm = typeof(AudioFx).Assembly;
        var squelchNames = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("squelch_tail_", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        check(squelchNames.Count == 10, "CompanionRuntime embeds exactly 10 recorded squelch tail snippets");

        var pcmTone = new byte[44 + 1600];
        using (var ms = new MemoryStream(pcmTone))
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + 1600);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); bw.Write(16); bw.Write((short)1); bw.Write((short)1);
            bw.Write(22050); bw.Write(44100); bw.Write((short)2); bw.Write((short)16);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("data")); bw.Write(1600);
            for (int i = 0; i < 800; i++) bw.Write((short)(3000 * Math.Sin(i * .35)));
        }
        var settingsWithTail = new RadioSettings { NoiseLevel = 0, Tail = true, Quality = "Clean" };
        var settingsWithoutTail = new RadioSettings { NoiseLevel = 0, Tail = false, Quality = "Clean" };
        var outWithTail = AudioFx.Apply(pcmTone, 1.0, 1.0, true, settingsWithTail);
        var outWithoutTail = AudioFx.Apply(pcmTone, 1.0, 1.0, true, settingsWithoutTail);
        check(outWithTail.Length > outWithoutTail.Length, "Radio transmission with tail enabled appends squelch tail audio");

        // Issue 97 C02: an existing but empty squelch-tail folder receives the ten defaults; a folder with the user's own recording is left alone.
        var savedAudioDir = Ctx.AudioDir;
        var tempAudio = Path.Combine(Path.GetTempPath(), "squelch97-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = Path.Combine(tempAudio, "squelch-tail");
            Directory.CreateDirectory(folder);
            Ctx.AudioDir = tempAudio; AudioFx.ReloadSquelch();
            AudioFx.Apply(pcmTone, 1.0, 1.0, true, settingsWithTail);
            check(Directory.GetFiles(folder, "*.wav").Length == 10, "Empty squelch-tail folder is filled with the 10 default recordings");

            foreach (var file in Directory.GetFiles(folder, "*.wav")) File.Delete(file);
            File.WriteAllBytes(Path.Combine(folder, "mine.wav"), pcmTone);
            AudioFx.ReloadSquelch();
            AudioFx.Apply(pcmTone, 1.0, 1.0, true, settingsWithTail);
            var kept = Directory.GetFiles(folder, "*.wav");
            check(kept.Length == 1 && Path.GetFileName(kept[0]) == "mine.wav", "A custom squelch-tail recording is preserved and the defaults are not added");
        }
        finally { Ctx.AudioDir = savedAudioDir; AudioFx.ReloadSquelch(); try { Directory.Delete(tempAudio, true); } catch (IOException) { } }
    }

    static void Reset() { Say.ResetSession(); Say.SetBridgePack(pack.Name); }
    static void Observe(string name, double value) { Say.OnWatch(name, 0, value, true); }
    static void Context(int aboard, int battery, int gpcp, int carls, int zone)
    {
        Reset(); Observe(SimLink.CtxValid, 1); Observe(SimLink.CtxExist, 31); Observe(SimLink.CtxCrew, aboard);
        Observe(SimLink.CtxHeliOff, battery == 0 && gpcp == 0 ? 1 : 0);
        Observe(SimLink.CtxRadio, battery); Observe(SimLink.CtxPower, gpcp); Observe(SimLink.CtxCarls, carls); Observe(CrewZone, zone);
    }
    static Segment Message(int actor, string mode)
    {
        pack.Messages["CASE"] = new PackMessage { Key = "CASE", Actor = actor, Radio = mode, Options = new List<string> { "contract" } };
        return ResolvePack();
    }
    static Segment ResolvePack()
    {
        string wav;
        return Plain(Say.Process("<say:CASE>", new List<string>(), out wav));
    }
    static Segment Plain(string text)
    {
        var segments = TagParser.Parse(text, new List<string>());
        Say.ApplyDelivery(segments);
        return segments.SingleOrDefault();
    }
    static bool VoiceAt(Segment line, int zone) { return zone == 4 ? line == null : line != null && line.Radio == 0 && line.Far == (zone == 3); }
    static bool IsEffect(Segment line, string fx) { return line != null && line.Radio == 1 && line.Fx == fx; }
    static void TaggedActors(Action<bool, string> check)
    {
        foreach (var actor in new[] { 1, 2, 6, 8, 9, 12 })
        foreach (var mode in new[] { "ext", "ext-near" })
        foreach (var linked in new[] { false, true })
        {
            Context(3, 0, 1, linked ? 1 : 0, 1);
            Observe(SimLink.CtxBase, 1); Observe(SimLink.CtxZoneTech, 1);
            check(linked ? IsEffect(Message(actor, mode), "ext") : Message(actor, mode) == null,
                "Pack station tags obey GPCP/CARLS without base/proximity bypass: " + actor + "/" + mode + "/" + linked);
            // ext-near is pack metadata; both station classes use <radio:ext> in the mission protocol.
            var plain = Plain("<actor" + actor + "><radio:ext>station");
            check(linked ? IsEffect(plain, "ext") : plain == null, "Direct station tags obey the same conditions: " + actor + "/" + mode + "/" + linked);
        }
        foreach (var powered in new[] { false, true })
        {
            Context(3, 0, powered ? 1 : 0, 0, 4); Observe(SimLink.CtxZoneTech, 1);
            check(powered ? IsEffect(Message(6, "auto"), "ics") : VoiceAt(Message(6, "auto"), 0),
                "Nearby technician uses powered ICS independently of disconnected CARLS: " + powered);
            check(powered ? IsEffect(Plain("<actor6><ics>technician"), "ics") : VoiceAt(Plain("<actor6><ics>technician"), 0),
                "Explicit nearby technician ICS uses the same power fallback: " + powered);
        }
        foreach (var off in new[] { false, true })
        {
            Reset(); Observe(SimLink.CtxValid, 1); Observe(SimLink.CtxHeliOff, off ? 1 : 0); Observe(SimLink.CtxExist, 31); Observe(SimLink.CtxCrew, 31);
            check(off ? VoiceAt(Message(2, "auto"), 0) : IsEffect(Message(2, "auto"), "ics"),
                "Unread battery/GPCP use the current helicopter-off fallback: " + off);
        }
        Context(3, 1, 0, 1, 1); Observe(SimLink.CtxValid, 0);
        check(IsEffect(Plain("<actor2><radio:ext>legacy"), "ext"), "Missing mission context preserves explicit legacy transmission class");
    }
    static void LegacyPacks(string root, Action<bool, string> check)
    {
        var fixture = pack;
        foreach (var language in new[] { "EN", "DE" })
        {
            var path = Path.Combine(root, "radio-contract-" + language + ".xml");
            using (var resource = typeof(Say).Assembly.GetManifestResourceStream("VoicePacks." + language + ".xml"))
            using (var file = File.Create(path)) resource.CopyTo(file);
            pack = VoicePacks.Load(path);
            VoicePacks.Packs = new List<VoicePack> { pack };
            var original = File.ReadAllBytes(path);
            var stationKeys = new[] { "HRD.BASE.Q", "HRQ.PLT.Q", "HRQ.BRF.ACC", "HRQ.BRF.SAR", "HRQ.BRF.TRF",
                "HRQ.BRF.ORG", "HRQ.BRF.INJ", "HRQ.COR.PLT", "HRQ.APR.PLT" };
            foreach (var key in stationKeys)
            {
                Context(3, 1, 0, 1, 1);
                string wav;
                check(IsEffect(Plain(Say.Process("<say:" + key + ">", new List<string>(), out wav)), "ext"),
                    language + " bundled station call uses independent external effects: " + key);
                Observe(SimLink.CtxCarls, 0);
                check(Plain(Say.Process("<say:" + key + ">", new List<string>(), out wav)) == null,
                    language + " bundled station cannot become nearby voice without a link: " + key);
            }
            Context(3, 1, 0, 1, 3);
            string sound;
            check(IsEffect(Plain(Say.Process("<say:HRS.START>", new List<string>(), out sound)), null),
                language + " actual rescuer line retains crew polycon effects");
            Observe(SimLink.CtxCarls, 0);
            check(VoiceAt(Plain(Say.Process("<say:HRS.START>", new List<string>(), out sound)), 3),
                language + " actual rescuer line falls back to distance voice without a link");
            check(original.SequenceEqual(File.ReadAllBytes(path)) && (pack.Messages["HRQ.PLT.Q"].Radio == "ext" || pack.Messages["HRQ.PLT.Q"].Radio == "on"),
                language + " compatibility routing does not mutate pack files or parsed metadata");
        }
        pack = fixture; VoicePacks.Packs = new List<VoicePack> { pack };
        Context(3, 1, 0, 0, 2);
        foreach (var key in new[] { "DSP.RQ", "PCK.CALL.TRF", "HRQ.PLT.Q" })
        {
            pack.Messages["CASE"] = new PackMessage { Key = key, Actor = 2, Radio = "on", Options = new List<string> { "station" } };
            check(ResolvePack() == null, "Known old station key does not infer nearby crew by actor: " + key);
        }
        pack.Messages["CASE"] = new PackMessage { Key = "HRQ.CUSTOM", Actor = 2, Radio = "on", Options = new List<string> { "local" } };
        check(VoiceAt(ResolvePack(), 2), "Unknown keys are not guessed to be station calls by prefix");
        pack.Messages["CASE"] = new PackMessage { Key = "HRQ.PLT.Q", Actor = 2, Radio = "off", Options = new List<string> { "local" } };
        check(VoiceAt(ResolvePack(), 2), "Explicit pack voice choice is not rewritten by legacy on-class compatibility");
    }
    static void EffectOptions(Action<bool, string> check)
    {
        var r = Ctx.Settings.Radio;
        r.NoiseLevel = 7; r.RadioNoiseLevel = 23; r.Beep = "Chirp"; r.BeepLevel = 31; r.Tail = true; r.Quality = "Clean";
        r.ExtBeep = "Beep"; r.ExtBeepLevel = 74; r.ExtTail = false; r.ExtQuality = "Rough"; r.ExtRadioNoiseLevel = 81;
        var method = typeof(Player).GetMethod("FxSettings", BindingFlags.Static | BindingFlags.NonPublic);
        Func<string, string, RadioSettings> fx = (kind, beep) => (RadioSettings)method.Invoke(null, new object[] { new Plan { Fx = kind, Beep = beep } });
        var crew = fx(null, null); var external = fx("ext", null); var ics = fx("ics", "Chirp");
        check(crew.Beep == "Chirp" && crew.BeepLevel == 31 && crew.Tail && crew.Quality == "Clean" && crew.NoiseLevel == 23, "Crew transmission uses all five independently configured effects");
        check(external.Beep == "Beep" && external.BeepLevel == 74 && !external.Tail && external.Quality == "Rough" && external.NoiseLevel == 81, "External transmission uses its own effects, not hard-coded Double beep");
        check(ics.Beep == "Click" && !ics.Tail && ics.NoiseLevel == 7, "Intercom retains click/no-tail and its independent hiss");
        check(fx(null, "None").Beep == "None" && fx("ext", "None").Beep == "Beep", "Crew per-message override and external class precedence are preserved");
    }
}
