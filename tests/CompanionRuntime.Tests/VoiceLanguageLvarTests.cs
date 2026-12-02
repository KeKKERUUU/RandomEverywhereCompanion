using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HPGMissionCompanion;

// Issue 65: the program tells the mission the voice language it chose (L:APP_VOICE_LANGUAGE); the mission does not use it yet.
internal static class VoiceLanguageLvarTests
{
    internal static void Run(Action<bool, string> check)
    {
        var outputs = (Dictionary<string, double>)typeof(SimLink).GetField("outputs", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var saved = new Dictionary<string, double>(outputs);
        try
        {
            outputs.Clear();
            check(SimLink.VarVoiceLang == "L:APP_VOICE_LANGUAGE", "The voice language variable has another name");
            check(SimLink.VoiceLanguageNumber("") == 0 && SimLink.VoiceLanguageNumber("EN") == 1 && SimLink.VoiceLanguageNumber("de") == 2 && SimLink.VoiceLanguageNumber("FR") == 3 &&
                SimLink.VoiceLanguageNumber("IT") == 4 && SimLink.VoiceLanguageNumber("ES") == 5 && SimLink.VoiceLanguageNumber("NL") == 6 && SimLink.VoiceLanguageNumber("PL") == 7 &&
                SimLink.VoiceLanguageNumber("JA") == 100, "The voice language numbers differ from the numbers of L:HMC_UI_LANG");
            SimLink.PublishVoiceLanguage("IT");
            var written = new List<double>();
            var ids = SimLink.DefineOutputs((id, name) => true);
            Func<uint, double, string, bool> write = (id, value, name) => { if (name == SimLink.VarVoiceLang) written.Add(value); return true; };
            check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 4d }), "The connection does not write the chosen voice language");
            written.Clear();
            SimLink.PublishVoiceLanguage("DE");
            check(SimLink.FlushOutputs(ids, write) && written.SequenceEqual(new[] { 2d }), "A change of voice language is not written without reconnecting");
        }
        finally { outputs.Clear(); foreach (var pair in saved) outputs[pair.Key] = pair.Value; }
    }
}
