using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using HPGMissionCompanion;

internal static class PackSemanticContractTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var file = Path.Combine(root, "future-runtime.xml");
        var settings = Ctx.Settings; var packs = VoicePacks.Packs; var baseDir = Ctx.BaseDir; var log = Ctx.Log;
        try
        {
            File.WriteAllText(file, "<voicepack name=\"FUTURE\" version=\"99\" minapp=\"999.0\"><message key=\"F\"><o>future</o></message></voicepack>");
            var future = VoicePacks.Load(file);
            check(!future.Usable && future.Problems.Any(p => p.Contains("999.0")), "A copied pack requiring an unsupported engine is unusable and reports its requirement");
            Ctx.BaseDir = Path.Combine(root, "future-library"); Directory.CreateDirectory(VoicePacks.Dir);
            File.Copy(file, Path.Combine(VoicePacks.Dir, "FUTURE.xml")); Ctx.Settings = new Settings { BridgePack = "FUTURE" }; Ctx.Log = _ => { };
            VoicePacks.Refresh();
            check(VoicePacks.Find("FUTURE") == null && VoicePacks.Preferred(Ctx.Settings) == null,
                "Refresh/preferred selection cannot bypass runtime requirements through a manually copied XML");
            check(File.Exists(Path.Combine(VoicePacks.Dir, "FUTURE.xml")), "Unsupported user pack remains on disk for a compatible future version");
        }
        finally { Say.ResetSession(); Ctx.Settings = settings; VoicePacks.Packs = packs; Ctx.BaseDir = baseDir; Ctx.Log = log; }
    }

    // Optional read-only audit of actual pinned publisher assets; normal CI is offline and uses the regressions above.
    internal static void Published(string[] paths, Action<bool, string> check)
    {
        if (paths.Length != 3) throw new ArgumentException("Supply EN36, DE24 and FR25 XML paths.");
        var expectedHashes = new[] {
            "fa6313fe2611c52cd08b35e6199de20f14430b7c4246a4199b7b29da5a3ddafa",
            "397c8fa23eb2e6c04ac96852bec9646c09b49ab7a3b55eb1d92b8eb8f793f785",
            "ee396bfdbdc4fc5e83d513de05f40ecc7757d76263006d0d6b3faa093437b4c1" };
        var expectedNames = new[] { "EN", "DE", "FR" }; var expectedVersions = new[] { 36, 24, 25 };
        var packs = VoicePacks.Packs; var settings = Ctx.Settings; var logger = Ctx.Log;
        try
        {
            Ctx.Settings = new Settings(); Ctx.Settings.Normalize(); Ctx.Log = _ => { };
            var loaded = new List<VoicePack>();
            for (var i = 0; i < paths.Length; i++)
            {
                using (var sha = SHA256.Create())
                    check(BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(paths[i]))).Replace("-", "").Equals(expectedHashes[i], StringComparison.OrdinalIgnoreCase), "Published asset hash: " + expectedNames[i]);
                var pack = VoicePacks.Load(paths[i]); loaded.Add(pack);
                check(pack.Usable && pack.Name == expectedNames[i] && pack.Version == expectedVersions[i] && pack.Problems.Count == 0,
                    "Published pack metadata and parser compatibility: " + expectedNames[i] + " " + string.Join("; ", pack.Problems));
            }
            VoicePacks.Packs = loaded;
            foreach (var pack in loaded)
            {
                var compared = PackCheck.Compare(pack, loaded[0]);
                check(!compared.VersionBad && compared.Missing.Count == 0 && compared.Values.Count == 0, "Published key/argument/base parity: " + pack.Name);
                Say.ResetSession(); Say.SetBridgePack(pack.Name);
                var count = 0; var failures = new List<string>();
                foreach (var message in pack.Messages.Values)
                {
                    for (var option = 1; option <= message.Options.Count; option++)
                    {
                        var notes = new List<string>(); string wav;
                        var text = Say.Process("<say:" + message.Key + ":" + option + ">" + string.Join("//", Enumerable.Repeat("1", 24)), notes, out wav);
                        TagParser.Parse(text, notes);
                        if (notes.Count != 0 || System.Text.RegularExpressions.Regex.IsMatch(text, "\\{[a-zA-Z0-9@]")) failures.Add(message.Key + ":" + option + " " + string.Join("; ", notes));
                        var meta = SchedRules.Classify(message.Key, message);
                        if (meta.Prio < 0 || meta.Prio > 3 || meta.Age < 0) failures.Add(message.Key + " queue metadata");
                        count++;
                    }
                }
                check(failures.Count == 0, "Published option expansion/tag/queue audit: " + pack.Name + " (" + count + " options): " + string.Join("; ", failures.Take(12)));
                check(new[] { "WXB.FR", "GRT.TEC.M", "DEB.BYE.PLT", "FLT.ENG", "FTR.ENG", "IMP.ASK" }.All(pack.Messages.ContainsKey), "Current weather/greeting/farewell/failure/improvement keys exist: " + pack.Name);
            }
        }
        finally { Say.ResetSession(); VoicePacks.Packs = packs; Ctx.Settings = settings; Ctx.Log = logger; }
    }
}
