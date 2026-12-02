using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    // Extra phrases of the user for the voice commands, per language and per command of the contract.
    // They are the words the Windows recognizer really heard ("host app" for "hoist up"), saved beside the settings and merged into
    // the grammar at every start. The contract itself never changes: the mission knows commands, not words.
    internal static class SpeechExtraPhrases
    {
        static readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
        static readonly object sync = new object();
        internal const int MaxLength = 60, MaxGrammarPhrases = 256;
        // Test seam: where the file lives.
        internal static Func<string> PathProvider = () => System.IO.Path.Combine(Ctx.BaseDir, "speech-extra-phrases.json");

        internal sealed class AddResult
        {
            public bool Ok;
            public string Code = "";      // added, exists, empty, too_long, unknown_action, conflict, limit
            public string Phrase = "";    // the cleaned phrase that was stored or refused
            public string Other = "";     // the command that already owns the phrase (code conflict)
        }

        // Lower case, letters and digits only, one space between words: what the grammar and the comparisons use.
        internal static string Clean(string phrase)
        {
            if (string.IsNullOrWhiteSpace(phrase)) return "";
            var builder = new StringBuilder();
            foreach (var ch in phrase.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) builder.Append(ch);
                else if (builder.Length > 0 && builder[builder.Length - 1] != ' ') builder.Append(' ');
            }
            return builder.ToString().Trim();
        }

        static Dictionary<string, Dictionary<string, List<string>>> Load()
        {
            var result = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var path = PathProvider();
                if (!File.Exists(path)) return result;
                var root = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                object languages;
                if (!root.TryGetValue("languages", out languages) || languages == null) return result;
                foreach (var language in (Dictionary<string, object>)languages)
                {
                    var table = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    foreach (var action in (Dictionary<string, object>)language.Value)
                    {
                        var list = new List<string>();
                        foreach (var item in (System.Collections.IEnumerable)action.Value)
                        {
                            var clean = Clean(Convert.ToString(item));
                            if (clean.Length > 0 && !list.Contains(clean)) list.Add(clean);
                        }
                        if (list.Count > 0) table[action.Key] = list;
                    }
                    result[language.Key] = table;
                }
            }
            catch (Exception) { result.Clear(); } // an unreadable file means no extra phrases, never a failed start
            return result;
        }

        static void Save(Dictionary<string, Dictionary<string, List<string>>> data)
        {
            var path = PathProvider();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            var text = json.Serialize(new Dictionary<string, object> { { "schema", 1 }, { "languages", data } });
            var temp = path + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            if (File.Exists(path)) RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temp, path, null); else File.Move(temp, path);
        }

        static string Language(string code) { return string.IsNullOrWhiteSpace(code) ? "EN" : code.Trim().ToUpperInvariant(); }

        // The extra phrases of one language: command id to phrases.
        internal static Dictionary<string, string[]> For(string languageCode)
        {
            lock (sync)
            {
                Dictionary<string, List<string>> table;
                var all = Load();
                var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
                if (all.TryGetValue(Language(languageCode), out table)) foreach (var pair in table) result[pair.Key] = pair.Value.ToArray();
                return result;
            }
        }

        // The listing for the page: what the user added, by command.
        internal static object Describe(string languageCode)
        {
            return new { Language = Language(languageCode), Extras = For(languageCode) };
        }

        // The contract phrases plus the user's own, with no repeats; a phrase of a command the contract no longer has is ignored.
        internal static void Merge(MissionSpeechContract contract, string languageCode)
        {
            var extras = For(languageCode);
            if (extras.Count == 0) return;
            var total = contract.Actions.Sum(action => action.Phrases.Length);
            foreach (var action in contract.Actions)
            {
                string[] own;
                if (!extras.TryGetValue(action.Id, out own)) continue;
                var known = new HashSet<string>(action.Phrases.Select(Clean));
                var merged = action.Phrases.ToList();
                foreach (var phrase in own)
                {
                    if (!known.Add(phrase) || total >= MaxGrammarPhrases) continue;
                    merged.Add(phrase); total++;
                }
                action.Phrases = merged.ToArray();
            }
        }

        internal static AddResult Add(string languageCode, string actionId, string phrase)
        {
            var language = Language(languageCode);
            var clean = Clean(phrase);
            var result = new AddResult { Phrase = clean };
            if (clean.Length == 0) { result.Code = "empty"; return result; }
            if (clean.Length > MaxLength) { result.Code = "too_long"; return result; }
            lock (sync)
            {
                var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), language, "");
                if (!contract.Actions.Any(action => action.Id == actionId)) { result.Code = "unknown_action"; return result; }
                var data = Load();
                Dictionary<string, List<string>> table;
                if (!data.TryGetValue(language, out table)) { table = new Dictionary<string, List<string>>(StringComparer.Ordinal); data[language] = table; }
                // the phrase must be unique across the whole language: two commands with one phrase would be a coin toss
                foreach (var action in contract.Actions)
                {
                    List<string> mine;
                    var owned = action.Phrases.Select(Clean).Concat(table.TryGetValue(action.Id, out mine) ? mine : new List<string>());
                    if (!owned.Contains(clean)) continue;
                    if (action.Id == actionId) { result.Code = "exists"; result.Ok = true; return result; }
                    result.Code = "conflict"; result.Other = action.Id; return result;
                }
                var count = contract.Actions.Sum(action => action.Phrases.Length) + table.Values.Sum(list => list.Count);
                if (count >= MaxGrammarPhrases) { result.Code = "limit"; return result; }
                List<string> target;
                if (!table.TryGetValue(actionId, out target)) { target = new List<string>(); table[actionId] = target; }
                target.Add(clean);
                Save(data);
                result.Ok = true; result.Code = "added";
                return result;
            }
        }

        internal static bool Remove(string languageCode, string actionId, string phrase)
        {
            var language = Language(languageCode);
            var clean = Clean(phrase);
            lock (sync)
            {
                var data = Load();
                Dictionary<string, List<string>> table;
                List<string> list;
                if (!data.TryGetValue(language, out table) || !table.TryGetValue(actionId, out list) || !list.Remove(clean)) return false;
                if (list.Count == 0) table.Remove(actionId);
                Save(data);
                return true;
            }
        }
    }
}
