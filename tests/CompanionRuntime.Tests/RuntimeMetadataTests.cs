using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class RuntimeMetadataTests
{
    internal static void Run(string root, Action<bool, string> require)
    {
        var settings = Ctx.Settings; var packs = VoicePacks.Packs; var log = Ctx.Log;
        var failures = new List<string>();
        Action<bool, string> check = (ok, name) => { if (ok) require(true, name); else failures.Add(name); };
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Log = _ => { };
            StandIn(root, check);
            Overlap(root, check);
            Content(root, check);
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; VoicePacks.Packs = packs; Ctx.Log = log; }
        require(failures.Count == 0, "Runtime metadata failures: " + string.Join("; ", failures));
    }

    static void StandIn(string root, Action<bool, string> check)
    {
        var pack = new VoicePack { Name = "STANDIN", Version = 1 };
        VoicePacks.Packs = new List<VoicePack> { pack };
        var states = new HashSet<string>(StringComparer.Ordinal);
        foreach (var original in new[] { 2, 3, 4, 5 })
        foreach (var missing in new[] { 0, 4, 8, 16 })
        foreach (var muted in new[] { 0, 4, 8, 16, 30 })
        {
            var bit = 1 << (original - 1); var exists = (31 & ~missing) | bit; var mute = muted | bit;
            // Different raw masks can produce the same actual actor/existence/mute inputs.
            // Exercise every distinct state once; preserve both stand-in and ordinary speech assertions.
            if (!states.Add(original + "/" + exists + "/" + mute)) continue;
            Say.ResetSession(); Say.SetBridgePack(pack.Name);
            Say.OnWatch(SimLink.CtxExist, 0, exists, true); Say.OnWatch(SimLink.CtxMute, 0, mute, true);
            pack.Messages["SAFETY"] = new PackMessage { Key = "SAFETY", Actor = original, StandIn = true, Radio = "off", Options = new List<string> { "safety" } };
            var expected = new[] { 3, 4, 5, 2 }.FirstOrDefault(actor => actor != original && (exists & (1 << (actor - 1))) != 0 && (mute & (1 << (actor - 1))) == 0);
            string wav; var text = Say.Process("<say:SAFETY>", new List<string>(), out wav);
            var segments = TagParser.Parse(text, new List<string>());
            check(expected == 0 ? segments.Count == 0 : segments.Count == 1 && segments[0].Actor == expected && segments[0].Actor != 1,
                "Muted safety stand-in follows doctor/HEMS1/HEMS2/copilot, never original/absent/muted/pilot: " + original + "/" + exists + "/" + mute);
            pack.Messages["SAFETY"].StandIn = false;
            check(Say.Process("<say:SAFETY>", new List<string>(), out wav) == "", "Ordinary muted speech stays silent: " + original + "/" + exists + "/" + mute);
        }
        Say.ResetSession(); Say.SetBridgePack(pack.Name); Say.OnWatch(SimLink.CtxMute, 0, 31, true);
        pack.Messages["WAV"] = new PackMessage { Key = "WAV", Actor = 2, StandIn = true, Sfx = true, Wav = "original.wav" };
        string file; var result = Say.Process("<say:WAV>", new List<string>(), out file);
        check(result == "" && file == "original.wav", "Muted-speaker substitution never rewrites a WAV-only message");
        foreach (var language in new[] { "EN", "DE" })
        {
            var path = Path.Combine(root, "standin-" + language + ".xml");
            using (var stream = typeof(Say).Assembly.GetManifestResourceStream("VoicePacks." + language + ".xml"))
            using (var target = File.Create(path)) stream.CopyTo(target);
            var actual = VoicePacks.Load(path);
            check(new[] { "CPL.7", "CPL.9", "CPL.25" }.All(key => actual.Messages[key].StandIn), language + " embedded critical lines retain standin metadata");
        }
    }

    static void Overlap(string root, Action<bool, string> check)
    {
        var json = new JavaScriptSerializer();
        foreach (var legacy in new[] { "", "true", "false" })
        foreach (var mode in new[] { -99, -1, 0, 1, 2, 3 })
        {
            var fields = new List<string>();
            if (legacy.Length > 0) fields.Add("\"OverlapLanes\":" + legacy);
            if (mode != -99) fields.Add("\"OverlapMode\":" + mode);
            var expected = mode >= 0 && mode <= 2 ? mode : legacy == "false" ? 0 : 1;
            var settings = json.Deserialize<Settings>("{" + string.Join(",", fields) + "}");
            settings.Normalize(); settings.Normalize();
            check(settings.OverlapMode == expected && settings.OverlapLanes == (expected != 0), "Settings overlap migration/explicit precedence/idempotence: " + legacy + "/" + mode);
            var path = Path.Combine(root, "overlap-settings.json"); settings.Save(path); var loaded = Settings.Load(path);
            check(loaded.OverlapMode == expected && loaded.OverlapLanes == (expected != 0), "Overlap settings save/reload: " + legacy + "/" + mode);
            var profile = Profiles.Parse("{\"Schema\":1" + (fields.Count == 0 ? "" : "," + string.Join(",", fields)) + "}");
            var imported = new Settings(); Profiles.Apply(profile, imported);
            check(imported.OverlapMode == expected, "Legacy/current overlap profile preserves selected mode: " + legacy + "/" + mode);
            var roundTrip = Profiles.Parse(Profiles.ToJson(Profiles.FromSettings(settings, "fixture", "", false)));
            Profiles.Apply(roundTrip, imported);
            check(imported.OverlapMode == expected, "Overlap profile export/reimport retains all modes: " + legacy + "/" + mode);
        }
    }

    static void Content(string root, Action<bool, string> check)
    {
        var actualPacks = new List<VoicePack>();
        foreach (var language in new[] { "EN", "DE" })
        {
            var path = Path.Combine(root, "content-" + language + ".xml");
            using (var stream = typeof(Say).Assembly.GetManifestResourceStream("VoicePacks." + language + ".xml"))
            using (var target = File.Create(path)) stream.CopyTo(target);
            var actual = VoicePacks.Load(path); actualPacks.Add(actual); VoicePacks.Packs = new List<VoicePack> { actual };
            foreach (var call in new[] { "<say:WXB.FR>180//12//18//10", "<say:GRT.TEC.M>", "<say:DEB.BYE.PLT>" })
            {
                Say.ResetSession(); Say.SetBridgePack(actual.Name); string wav;
                var notes = new List<string>(); var output = Say.Process(call, notes, out wav);
                check(TagParser.Parse(output, notes).Count > 0 && !System.Text.RegularExpressions.Regex.IsMatch(output, "\\{[0-9]+\\}"),
                    language + " embedded weather/greeting/farewell call expands with arguments: " + call);
            }
        }
        var translation = new VoicePack { Name = "TRANSLATED", Language = "DE", Version = 1, BaseVer = 27 };
        VoicePacks.Packs = new List<VoicePack> { translation, actualPacks[0] }; Say.ResetSession(); Say.SetBridgePack(translation.Name);
        var logs = new List<string>(); Ctx.Log = logs.Add; string file;
        var fallback = Say.Process("<say:WXB.FR>180//12//18//10", new List<string>(), out file);
        check(TagParser.Parse(fallback, null).Count > 0 && logs.Any(line => line.Contains("[UNTRANSLATED]")),
            "Missing translated key falls back to actual English content with an explicit diagnostic");
        translation.Messages["TECH"] = new PackMessage { Key = "TECH", Actor = 6,
            Options = new List<string> { "male first", "female first", "male extra", "female extra" },
            OptionSex = new List<string> { "m", "f", "m", "f" } };
        foreach (var sex in new[] { 0, 1 })
        {
            Say.ResetSession(); Say.SetBridgePack(translation.Name);
            Say.OnWatch(SimLink.CtxTechSex, 0, sex, true); Say.OnWatch(SimLink.CtxChat, 0, 1, true);
            var line = TagParser.Parse(Say.Process("<say:TECH>", new List<string>(), out file), null).Single();
            check(line.Actor == (sex == 0 ? 6 : 7) && line.Text == (sex == 0 ? "male first" : "female first"),
                "Technician sex filtering precedes chatter ceiling and selects matching actor: " + sex);
        }
        translation.Messages["CHAT"] = new PackMessage { Key = "CHAT", Actor = 2, Futile = true, Options = new List<string> { "", "", "brief", "extra" } };
        Say.OnWatch(SimLink.CtxChat, 1, 2, true);
        var silent = true;
        for (var i = 0; i < 20; i++) silent &= Say.Process("<say:CHAT>", new List<string>(), out file) == "";
        check(silent, "Chatter ceiling two retains the two intentional silent futile options");
        Say.OnWatch(SimLink.CtxChat, 2, 3, true); var limited = true;
        for (var i = 0; i < 20; i++) limited &= !Say.Process("<say:CHAT>", new List<string>(), out file).Contains("extra");
        check(limited, "Chatter ceiling excludes higher-numbered variants without changing stored options");
    }
}
