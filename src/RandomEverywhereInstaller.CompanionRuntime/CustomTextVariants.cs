using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    internal static class CustomTextVariants
    {
        internal sealed class Entry
        {
            public string[] Original { get; set; }
            public string[] Options { get; set; }
        }
        static string StorePath(VoicePack pack)
        {
            return RuntimeFileSafety.ManagedPath(Path.Combine(VoicePacks.Dir, "custom"), Path.GetFileName(pack.File) + ".json");
        }
        static Dictionary<string, Entry> Read(VoicePack pack)
        {
            string path = StorePath(pack);
            if (!File.Exists(path)) return new Dictionary<string, Entry>();
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Custom variants file is too large.");
            return new JavaScriptSerializer().Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) ?? new Dictionary<string, Entry>();
        }
        internal static bool Editable(PackMessage message)
        {
            return !message.Sfx && !message.Text && !message.Futile && message.Options.Count > 0 &&
                !message.OptionSex.Any(sex => !string.IsNullOrEmpty(sex));
        }
        static string[] Tokens(string value)
        {
            return Regex.Matches(value, @"\{[^}]*\}|<[^>]*>|\[[^\]]*\]").Cast<Match>().Select(match => match.Value).OrderBy(token => token, StringComparer.Ordinal).ToArray();
        }
        internal static void Validate(PackMessage message, string[] options)
        {
            if (!Editable(message) || options == null || options.Length < 1 || options.Length > 50 ||
                options.Any(option => string.IsNullOrWhiteSpace(option) || option.Length > 2000))
                throw new InvalidDataException("Use 1–50 nonempty variants, at most 2000 characters each.");
            if (!string.IsNullOrEmpty(message.Group) && options.Length != message.Options.Count)
                throw new InvalidDataException("Conversation groups require the original number of variants to keep replies aligned.");
            foreach (string option in options)
                if (!message.Options.Any(original => Tokens(original).SequenceEqual(Tokens(option))))
                    throw new InvalidDataException("Keep the original placeholders and control tags in every variant.");
        }
        internal static void Apply(VoicePack pack)
        {
            foreach (var pair in Read(pack))
            {
                PackMessage message;
                if (!pack.Messages.TryGetValue(pair.Key, out message) || pair.Value == null || pair.Value.Original == null ||
                    !message.Options.SequenceEqual(pair.Value.Original))
                { Ctx.Log("[WARN] Custom variant needs review after pack update: " + pair.Key); continue; }
                try { Validate(message, pair.Value.Options); }
                catch (InvalidDataException ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] Custom variant needs review: " + pair.Key + ": " + ex.Message)); continue; }
                message.Options = pair.Value.Options.ToList();
                message.OptionSex = message.Options.Select(_ => "").ToList();
            }
        }
        internal static void Save(VoicePack pack, string key, string[] options)
        {
            var original = VoicePacks.Load(pack.File);
            PackMessage message;
            if (!original.Messages.TryGetValue(key, out message)) throw new InvalidDataException("Unknown mission text.");
            Validate(message, options);
            var entries = Read(original);
            if (options.SequenceEqual(message.Options)) entries.Remove(key);
            else entries[key] = new Entry { Original = message.Options.ToArray(), Options = options };
            string path = StorePath(original);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = RuntimeFileSafety.ManagedPath(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                string json = new JavaScriptSerializer().Serialize(entries);
                if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new InvalidDataException("Custom variants file is too large.");
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                if (File.Exists(path)) RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temporary, path, path + ".backup-" + Guid.NewGuid().ToString("N"));
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
