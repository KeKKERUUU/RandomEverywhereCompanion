using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using RandomEverywhereInstaller.Speech;

namespace HPGMissionCompanion
{
    // Incremental training of the MFCC+DTW voice print engine: one command at a time (three spoken examples), saved at once,
    // so the engine is usable after the very first trained command. Commands are listed from the most to the least important.
    internal static class SpeechTraining
    {
        internal const int Examples = 3;
        // Most important first: the commands used in every mission come before the rare ones.
        internal static readonly string[] Importance =
        {
            "accept_dispatch", "show_dispatch", "hide_dispatch", "begin_hoisting", "begin_gnd_loading", "skid_landing", "ambuloadlock",
            "hoist_power", "begin_hoist_up", "begin_hoist_dwn", "hoist_in", "hoist_out", "deciditi", "deciditi2", "skip",
            "destination_confirm", "destination_menu", "destination_cancel", "destination_cambu_yes", "destination_cambu_no",
            "patient_status", "show_briefing", "hide_briefing", "read_briefing", "repeat_dispatch", "next_dispatch",
            "request_ambulance", "request_police", "request_fire_engine", "ambulance_second", "ambulance_unload",
            "heli_rescue_here", "heli_rescue_back", "destination_unload", "destination_unload_ambulance", "destination_unload_far_ambulance",
            "destination_pickup_doctor", "destination_drop_organ", "patient_page_1", "patient_page_2", "patient_page_3",
            "distance_destination", "time_destination", "teleport_arm", "teleport_confirm", "skippa", "skippb", "skippc",
            "reposition_sarah", "repeat_briefing"
        };
        const float MinPeak = 0.008f;
        static readonly object sync = new object();
        static string pendingAction = "";
        static readonly List<byte[]> pending = new List<byte[]>();

        internal static int Rank(string id) { var n = Array.IndexOf(Importance, id); return n < 0 ? Importance.Length : n; }

        internal static string Text(Dictionary<string, object> p, string name, string fallback = "")
        {
            return p != null && p.ContainsKey(name) && p[name] != null ? Convert.ToString(p[name], CultureInfo.InvariantCulture) : fallback;
        }

        // One phrase per action that identifies it, preferring a phrase no other action shares.
        internal static Dictionary<string, string> Primary(MissionSpeechContract contract)
        {
            var map = new Dictionary<string, string>();
            foreach (var action in contract.Actions)
                map[action.Id] = action.Phrases.FirstOrDefault(p => contract.Actions.Count(a => a.Phrases.Any(q => SpeechExtraPhrases.Clean(q) == SpeechExtraPhrases.Clean(p))) == 1) ?? action.Phrases[0];
            return map;
        }
        static string Stamp(string phrase) { return SpeechCalibration.Hash(Encoding.UTF8.GetBytes(SpeechExtraPhrases.Clean(phrase ?? ""))).Substring(0, 12); }

        static MissionSpeechContract ContractFor(Dictionary<string, object> payload)
        {
            var language = Text(payload, "Language", "EN").ToUpperInvariant();
            var culture = SpeechController.ResolveCultureFor(false, Text(payload, "Culture"), language, new string[0]);
            var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), language, culture);
            SpeechExtraPhrases.Merge(contract, language);
            return contract;
        }

        // The saved profile is bound to the language only: another microphone, volume or a changed command list keeps it valid.
        internal static void Refresh(SpeechCalibration.Profile profile, MissionSpeechContract contract)
        {
            if (profile == null) return;
            profile.ActionPhrases = Primary(contract);
        }

        internal static object Status(Dictionary<string, object> payload)
        {
            var contract = ContractFor(payload);
            var context = SpeechCalibrationService.Context(payload, contract);
            var profile = SpeechCalibration.Load(context);
            var primary = Primary(contract);
            var trained = profile == null || profile.Examples == null ? new HashSet<string>() : new HashSet<string>(profile.Examples.Select(e => e.Action));
            var known = profile == null || profile.Known == null ? new HashSet<string>() : new HashSet<string>(profile.Known);
            var items = contract.Actions.OrderBy(a => Rank(a.Id)).ThenBy(a => a.Id, StringComparer.Ordinal).Select(a =>
            {
                bool isTrained = trained.Contains(a.Id);
                bool changed = isTrained && profile.PhraseStamp != null && profile.PhraseStamp.ContainsKey(a.Id) && profile.PhraseStamp[a.Id] != Stamp(primary[a.Id]);
                bool isNew = profile != null && !isTrained && !known.Contains(a.Id);
                return new { Id = a.Id, Phrase = primary[a.Id], Rank = Rank(a.Id), Trained = isTrained, Changed = changed, New = isNew };
            }).ToArray();
            lock (sync)
                return new { Items = items, Trained = items.Count(i => i.Trained), Total = items.Length, Changed = items.Count(i => i.Changed), New = items.Count(i => i.New),
                    Ready = items.Any(i => i.Trained), PendingAction = pendingAction, PendingCount = pending.Count, Examples };
        }

        internal static object Record(Dictionary<string, object> payload)
        {
            if (!payload.ContainsKey("Consent") || !Convert.ToBoolean(payload["Consent"], CultureInfo.InvariantCulture)) throw new InvalidOperationException("Explicit microphone consent is required.");
            var action = Text(payload, "Action");
            var contract = ContractFor(payload);
            if (contract.Actions.All(a => a.Id != action)) throw new InvalidOperationException("Unknown command.");
            SpeechController.Stop();
            SpeechController.SetMic(payload);
            var pcm = SpeechCalibrationService.Capture(false);
            try
            {
                string code = Check(pcm);
                lock (sync)
                {
                    if (pendingAction != action) { Discard(); pendingAction = action; }
                    if (code.Length == 0 && pending.Any(p => SpeechCalibration.Hash(p) == SpeechCalibration.Hash(pcm))) code = "duplicate";
                    if (code.Length == 0) pending.Add((byte[])pcm.Clone());
                    if (code.Length > 0 || pending.Count < Examples) return new { Action = action, Count = pending.Count, Done = false, Code = code };
                }
                try { Commit(payload, contract, action); }
                catch (Exception ex) when (ex is ArgumentException || ex is TimeoutException) { lock (sync) Discard(); return new { Action = action, Count = 0, Done = false, Code = "bad_sample" }; }
                lock (sync) Discard();
                return new { Action = action, Count = Examples, Done = true, Code = "" };
            }
            finally { if (pcm != null) Array.Clear(pcm, 0, pcm.Length); }
        }

        static string Check(byte[] pcm)
        {
            if (pcm == null || pcm.Length < 1280 || (pcm.Length & 1) != 0) return "no_audio";
            if (SpeechCalibration.SpeechPeak(pcm) < MinPeak || SpeechCalibration.Segment(pcm, MinPeak) == null) return "too_quiet";
            int clipped = 0;
            for (int n = 0; n + 1 < pcm.Length; n += 2) if (Math.Abs((int)(short)(pcm[n] | pcm[n + 1] << 8)) >= 32760) clipped++;
            return clipped > pcm.Length / 100 ? "clipped" : "";
        }

        static void Discard()
        {
            foreach (var p in pending) Array.Clear(p, 0, p.Length);
            pending.Clear(); pendingAction = "";
        }
        internal static void Cancel() { lock (sync) Discard(); }

        static List<SpeechAcousticStore.Draft> Existing(SpeechCalibration.Profile profile, string except)
        {
            var drafts = new List<SpeechAcousticStore.Draft>();
            if (profile == null) return drafts;
            profile.AcousticModel = SpeechAcousticStore.Load(profile); // validates every stored example before it is reused
            foreach (var d in SpeechAcousticStore.ReadDrafts(profile)) if (d.Action != except) drafts.Add(d);
            return drafts;
        }

        static void Commit(Dictionary<string, object> payload, MissionSpeechContract contract, string action)
        {
            var context = SpeechCalibrationService.Context(payload, contract);
            var old = SpeechCalibration.Load(context);
            var drafts = Existing(old, action);
            float level = old == null ? SegmentedSpeechInput.SpeechLevel : old.Level;
            lock (sync)
            {
                float quietest = pending.Min(p => SpeechCalibration.SpeechPeak(p));
                level = Math.Min(level, Math.Max(MinPeak, quietest * 0.75f));
                foreach (var p in pending) drafts.Add(new SpeechAcousticStore.Draft { Action = action, Pcm = (byte[])p.Clone() });
            }
            Build(context, contract, old, drafts, level, action);
        }

        static void Build(SpeechCalibration.Context context, MissionSpeechContract contract, SpeechCalibration.Profile old, List<SpeechAcousticStore.Draft> drafts, float level, string touched)
        {
            var templates = drafts.Select(d => new SpeechMfccDtw.Template { Action = d.Action, Frames = SpeechMfccDtw.Extract(SpeechCalibration.Segment(d.Pcm, level)) }).ToArray();
            var primary = Primary(contract);
            var stamps = old != null && old.PhraseStamp != null ? new Dictionary<string, string>(old.PhraseStamp) : new Dictionary<string, string>();
            var profile = new SpeechCalibration.Profile { Schema = 3, Acoustic = true, Standalone = true, Improved = true, ImprovementReason = "validated",
                Context = context, ContextKey = context.Key, Level = level, SavedUtc = DateTime.UtcNow.ToString("O"), DraftExamples = drafts,
                AcousticModel = SpeechMfccDtw.Train(templates), ActionPhrases = primary, Known = contract.Actions.Select(a => a.Id).ToList() };
            profile.ModelBytes = profile.AcousticModel.PayloadBytes;
            var present = new HashSet<string>(drafts.Select(d => d.Action));
            foreach (var key in stamps.Keys.ToArray()) if (!present.Contains(key)) stamps.Remove(key);
            if (touched != null && present.Contains(touched)) stamps[touched] = Stamp(primary[touched]);
            profile.PhraseStamp = stamps;
            try { SpeechCalibration.Save(profile); }
            finally { SpeechCalibration.ClearDraft(profile); }
        }

        internal static object Delete(Dictionary<string, object> payload)
        {
            var action = Text(payload, "Action");
            var contract = ContractFor(payload);
            var context = SpeechCalibrationService.Context(payload, contract);
            var old = SpeechCalibration.Load(context);
            if (old != null)
            {
                SpeechController.Stop();
                var drafts = Existing(old, action);
                if (drafts.Count == 0) SpeechCalibration.Delete();
                else Build(context, contract, old, drafts, old.Level, null);
            }
            return Status(payload);
        }
    }
}
