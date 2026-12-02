using System;
using System.Collections.Generic;
using System.Linq;
using HPGMissionCompanion;

internal static class LanguageKeyTests
{
    internal static void Run(Action<bool, string> check)
    {
        var settings = Ctx.Settings; var packs = VoicePacks.Packs; var log = Ctx.Log;
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize();
            var messages = new List<string>(); Ctx.Log = messages.Add;
            var en = Pack("EN", "English", "Hello");
            var it = Pack("IT", "Italiano", "Ciao");
            var de = Pack("DE", "Deutsch", "Hallo");
            VoicePacks.Packs = new List<VoicePack> { en, it, de };
            Say.ResetSession(); Say.SetBridgePack("IT");
            string wav;
            var notes = new List<string>();
            var output = Say.Process("<actor8><language:DE><say:KEY>", notes, out wav);
            var segment = TagParser.Parse(output, notes).Single();
            check(segment.Text == "Deutsch" && segment.Lang == "DE" && segment.Actor == 8 && wav == null, "Language tag selects German key and keeps actor/voice language");
            Ctx.Settings.Get("DE", 8).Voice = "test:de";
            var voices = new List<VoiceInfo> { new VoiceInfo { Id = "test:de", Family = "de", Display = "German", Keys = new string[0] }, new VoiceInfo { Id = "test:it", Family = "it", Display = "Italian", Keys = new string[0] } };
            check(Resolver.Resolve(segment, Ctx.Settings, voices).Voice.Id == "test:de", "Actor resolver receives the requested language");
            check(TagParser.Parse(Say.Process("<say:KEY>", notes, out wav), notes).Single().Text == "Italiano", "Language override leaks into next untagged crew line");
            check(TagParser.Parse(Say.Process("<language:DE><language:IT><say:KEY>", notes, out wav), notes).Single().Text == "Italiano", "Last language tag does not win");
            check(TagParser.Parse(Say.Process("[lang=de]<text:TXT>Hello", notes, out wav), notes).Single().Text == "Hallo", "Text key does not use requested language or bracket alias");
            check(TagParser.Parse(Say.Process("<text:TXT>Hello", notes, out wav), notes).Single().Text == "Ciao", "Untagged text no longer uses active pack");
            var mixed = TagParser.Parse(Say.Process("Leading text<language:DE><say:KEY>", notes, out wav), notes);
            check(mixed.Count == 2 && mixed[0].Lang == null && mixed[1].Lang == "DE" && mixed[1].Text == "Deutsch", "Language override changed the preceding segment");
            check(TagParser.Parse(Say.Process("<say:KEY><language:DE>", notes, out wav), notes).Single().Text == "Italiano", "A language tag after the key changed lookup retroactively");
            en.Messages["ARG"] = new PackMessage { Key = "ARG", Actor = 8, Options = new List<string> { "English {0}" } };
            de.Messages["ARG"] = new PackMessage { Key = "ARG", Actor = 8, Options = new List<string> { "Deutsch {0}" } };
            check(TagParser.Parse(Say.Process("<language:DE><say:ARG>Pilot", notes, out wav), notes).Single().Text == "Deutsch Pilot", "Translated say arguments were lost");
            de.Version = 0;
            check(TagParser.Parse(Say.Process("<language:DE><say:KEY>", notes, out wav), notes).Single().Text == "English", "An unusable language pack was selected");
            de.Version = 1;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var fallback = TagParser.Parse(Say.Process("<language:FR><say:KEY>", notes, out wav), notes).Single();
                check(fallback.Text == "English" && fallback.Lang == "FR", "Missing language must use mission English, not another translation; explicit voice language is retained");
                check(TagParser.Parse(Say.Process("<language:FR><text:TXT>Hello", notes, out wav), notes).Single().Text == "Hello", "Text fallback must retain mission English");
            }
            check(messages.Count(line => line.Contains("[UNTRANSLATED] KEY is unavailable in language FR")) == 1 &&
                messages.Count(line => line.Contains("[UNTRANSLATED] TXT is unavailable in language FR")) == 1, "Missing keys must log once per requested language/key");
            de.Messages.Remove("KEY");
            check(TagParser.Parse(Say.Process("<language:DE><say:KEY>", notes, out wav), notes).Single().Text == "English", "Missing key in an existing language pack did not fall back to English");
            check(TagParser.Parse(Say.Process("<language:DE><text:TXT>Changed English", notes, out wav), notes).Single().Text == "Changed English", "Stale text key replaced changed mission English");
            en.Messages.Remove("KEY");
            check(Say.Process("<language:FR><say:KEY>", notes, out wav).Contains("Italiano") == false && notes.Any(line => line.Contains("not found")), "Missing English fallback must not pick an arbitrary translation");
            it.Messages["WAV"] = new PackMessage { Key = "WAV", Wav = "original.wav", Sfx = true, Vol = 70 };
            de.Messages["WAV"] = new PackMessage { Key = "WAV", Wav = "different.wav", Sfx = true };
            _ = Say.Process("<language:DE><say:WAV>", notes, out wav);
            check(wav == "original.wav|70", "Language selection changed recorded file or volume");
            check(TagParser.Parse(Say.Process("<plain><language:DE>literal", notes, out wav), notes).Single().Text == "literal", "Plain text started interpreting language tags");
            check(Say.BridgePackName == "IT", "Per-message language changed the selected pack");
            MissingKeyAndTipLanguageChecks(check);
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; VoicePacks.Packs = packs; Ctx.Log = log; }
    }

    // Issues 101 and 114: a key missing in the selected translated pack, and the language of the crew tips.
    private static void MissingKeyAndTipLanguageChecks(Action<bool, string> check)
    {
        var voices = Ctx.Voices; var log = new List<string>(); var previousLog = Ctx.Log; Ctx.Log = log.Add;
        try
        {
            var en = new VoicePack { Name = "EN", Language = "EN", Version = 1 };
            var de = new VoicePack { Name = "DE", Language = "DE", Version = 1 };
            en.Messages["MAJ"] = new PackMessage { Key = "MAJ", Actor = 8, Radio = "off", Options = new List<string> { "Land now" } };
            en.Messages["TIP.A"] = new PackMessage { Key = "TIP.A", Actor = 8, Radio = "off", Options = new List<string> { "Open Quick links" } };
            en.Messages["TIP.B"] = new PackMessage { Key = "TIP.B", Actor = 8, Radio = "off", Options = new List<string> { "Tip B" } };
            de.Messages["TIP.B"] = new PackMessage { Key = "TIP.B", Actor = 8, Radio = "off", Options = new List<string> { "Tipp B" } };
            VoicePacks.Packs = new List<VoicePack> { en, de };
            Ctx.Voices = new List<VoiceInfo> { new VoiceInfo { Id = "e", Family = "en", Display = "English", Keys = new string[0] }, new VoiceInfo { Id = "d", Family = "de", Display = "German", Keys = new string[0] } };
            Say.ResetSession(); Say.SetBridgePack("DE");
            string wav; var notes = new List<string>();
            // 101: major message missing in DE is spoken with an English voice; a missing tip is not spoken.
            var major = TagParser.Parse(Say.Process("<say:MAJ>", notes, out wav), notes).Single();
            check(major.Text == "Land now" && major.Lang == "EN", "A major message missing in the selected pack must be spoken with an English voice");
            SetTips(0); SetUi(2);
            check(Say.Process("<say:TIP.A>", notes, out wav).Length == 0, "A tip missing in the German pack must not be spoken with a German interface");
            // 109: an explicit language tag never uses a voice of another language, even when the actor has one bound in that slot.
            var both = new List<VoiceInfo> { new VoiceInfo { Id = "e", Family = "en", Display = "English", Keys = new string[0] }, new VoiceInfo { Id = "d", Family = "de", Display = "German", Keys = new string[0] } };
            Ctx.Settings.Get("EN", 8).Voice = "d";
            check(Resolver.Resolve(major, Ctx.Settings, both).Voice.Id == "e", "An English tag was spoken by the German voice bound in the English slot");
            check(Resolver.Resolve(major, Ctx.Settings, both.Where(v => v.Family == "de").ToList()).Voice == null, "An English tag was spoken although no English voice exists");
            check(Resolver.Resolve(major, Ctx.Settings, both.Where(v => v.Family == "de").ToList()).Note.Contains("line skipped"), "The skipped tagged line did not say why");
            Ctx.Settings.Get("EN", 8).Voice = "";
            // 114: AUTO, the German interface and a German tip: German; English interface: English only if an English tip exists.
            var german = TagParser.Parse(Say.Process("<say:TIP.B>", notes, out wav), notes).Single();
            check(german.Text == "Tipp B" && german.Lang == "DE", "AUTO with a German interface speaks the German tip with a German voice");
            SetTips(3);
            var english = TagParser.Parse(Say.Process("<say:TIP.B>", notes, out wav), notes).Single();
            check(english.Text == "Tip B" && english.Lang == "EN", "ENGLISH speaks the English tip with an English voice");
            Ctx.Voices = new List<VoiceInfo> { new VoiceInfo { Id = "d", Family = "de", Display = "German", Keys = new string[0] } };
            check(Say.Process("<say:TIP.B>", notes, out wav).Length == 0, "ENGLISH with no English voice speaks nothing");
            SetTips(2); SetUi(1);
            check(Say.Process("<say:TIP.B>", notes, out wav).Length == 0, "UI mode with an English interface and no English voice speaks nothing");
            check(log.Any(line => line.StartsWith("[TIP] key TIP.B;") && line.Contains("nothing spoken")), "Every tip writes a log line with the reason for silence");
        }
        finally { Ctx.Voices = voices; Ctx.Log = previousLog; }
    }

    private static void SetUi(int value)
    {
        Say.OnWatch(SimLink.CtxUiLang, 0, value, false);
    }

    // The crew tips language is an option of the mission, read from L:HMC_TIPS_LANG (0 AUTO, 1 SAME AS VOICE, 2 SAME AS UI, 3 ENGLISH).
    private static void SetTips(int value)
    {
        Say.OnWatch(SimLink.CtxTipsLang, 0, value, false);
    }

    private static VoicePack Pack(string language, string line, string text)
    {
        var pack = new VoicePack { Name = language, Language = language, Version = 1 };
        pack.Messages["KEY"] = new PackMessage { Key = "KEY", Actor = 8, Radio = "off", Options = new List<string> { line } };
        pack.Messages["TXT"] = new PackMessage { Key = "TXT", Actor = 8, Text = true, Options = new List<string> { text } };
        return pack;
    }
}
