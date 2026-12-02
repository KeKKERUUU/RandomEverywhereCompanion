using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using RandomEverywhereInstaller.Speech;

namespace HPGMissionCompanion
{
    // Personal calibration with bounded local acoustic templates; no ASR model fine-tuning.
    internal static class SpeechCalibration
    {
        internal const int Repetitions = 3, MaxCommands = 64, MaxProfileBytes = 1024 * 1024;
        internal sealed class Context
        {
            public string Language, Culture, Engine, Model, ModelStamp, Microphone, RequestedMicrophone, Grammar;
            public int Volume, Minimum, MicrophoneIndex;
            public bool AutoVolume;
            internal string Key { get { return Hash(Encoding.UTF8.GetBytes(Json().Serialize(this))); } }
        }
        internal sealed class Sample
        {
            public string Action, Hash, Text;
            public float SpeechPeak, Confidence;
            public int RunMs;
        }
        internal sealed class Score
        {
            public int Correct, Wrong, Rejected, NoiseFalseAccepts, Samples, TotalMs;
            public double CpuMs;
            public int P95Ms;
            public List<int> LatencyMs = new List<int>();
            public long MemoryBytes;
        }
        internal sealed class Trial
        {
            public string Hash, Expected, Original, Personal;
            public double OriginalCpuMs, PersonalCpuMs;
            public long OriginalMemoryBytes, PersonalMemoryBytes;
            public int OriginalMs, PersonalMs;
        }
        internal sealed class Profile
        {
            public int Schema = 1;
            public bool Acoustic;
            public bool Standalone;
            public string ExampleSet, ImprovementReason = "none";
            public List<SpeechAcousticStore.Entry> Examples;
            public double[] FeatureMean, FeatureScale;
            public Dictionary<string, double> DistanceLimits;
            public Dictionary<string, string> ActionPhrases = new Dictionary<string, string>();
            public long ExampleBytes, ModelBytes;
            internal List<SpeechAcousticStore.Draft> DraftExamples = new List<SpeechAcousticStore.Draft>();
            internal SpeechMfccDtw.Model AcousticModel;
            public string ContextKey, SavedUtc;
            public Context Context;
            public float Level = SegmentedSpeechInput.SpeechLevel;
            public bool Improved;
            public bool Regression;
            public Dictionary<string, string> PhraseStamp = new Dictionary<string, string>(); // trained action -> stamp of the phrase it was trained with
            public List<string> Known = new List<string>(); // actions the command list held when the profile was saved
            public Dictionary<string, string> Aliases = new Dictionary<string, string>(); // action -> one consistent phrase
            public List<Sample> Training = new List<Sample>();
            public List<Trial> Validation = new List<Trial>();
            public Score Baseline = new Score(), Personal = new Score();
        }
        internal sealed class View
        {
            public bool Running, Complete, Saved, Applied;
            public string Stage = "idle", Action = "", Phrase = "", Code = "", Microphone = "", Engine = "", Language = "";
            public int Command, Commands, Repetition, Captured, Total, Negative;
            public float Level;
            public Score Baseline, Personal;
            public Dictionary<string, string> Aliases;
            public bool Acoustic;
            public long ExampleBytes, ModelBytes;
            public string ImprovementReason;
        }
        static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = MaxProfileBytes }; }
        internal static Func<string> PathProvider = () => Path.Combine(Ctx.BaseDir, "speech-calibration-profile.json");
        internal static string Hash(byte[] pcm) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(pcm)).Replace("-", "").ToLowerInvariant(); }
        internal static string GrammarKey(MissionSpeechContract contract)
        {
            return Hash(Encoding.UTF8.GetBytes(string.Join("\n", contract.Actions.OrderBy(a => a.Id, StringComparer.Ordinal)
                .Select(a => a.Id + ":" + string.Join("|", a.Phrases.Select(SpeechExtraPhrases.Clean).OrderBy(p => p, StringComparer.Ordinal))))));
        }
        internal static Profile Load(Context context)
        {
            try
            {
                var path = PathProvider();
                if (!File.Exists(path) || new FileInfo(path).Length > MaxProfileBytes) return null;
                var p = Json().Deserialize<Profile>(Encoding.UTF8.GetString(SpeechAcousticStore.ReadBounded(path, MaxProfileBytes)).TrimStart('\ufeff'));
                if (p != null && p.Schema == 3 && p.Context != null && p.ContextKey == context.Key && p.Context.Key == context.Key && p.Acoustic && p.Improved &&
                    p.ActionPhrases != null && p.Examples != null && p.Examples.Count > 0 && !float.IsNaN(p.Level) && p.Level >= 0.008f && p.Level <= SegmentedSpeechInput.SpeechLevel) return p;
                if (p == null || (p.Schema != 1 && p.Schema != 2) || p.Context == null || p.ContextKey != context.Key || p.Context.Key != context.Key ||
                    p.Acoustic && p.ActionPhrases == null || p.Training == null || p.Training.Count > MaxCommands * Repetitions || p.Aliases == null || p.Aliases.Count > MaxCommands ||
                    p.Validation == null || p.Baseline == null || p.Personal == null || p.Training.Count == 0 ||
                    p.Training.Any(s => s == null) || p.Validation.Any(t => t == null) ||
                    p.Training.GroupBy(s => s.Action).Any(g => g.Count() != Repetitions) ||
                    p.Validation.Count != p.Training.Count / Repetitions + 3 || p.Validation.Count(t => t.Expected == "") != 3 ||
                    (!p.Standalone && p.Baseline.Samples != p.Validation.Count) || (p.Standalone && p.Baseline.Samples != 0) || p.Personal.Samples != p.Validation.Count ||
                    float.IsNaN(p.Level) || p.Level < 0.008f || p.Level > SegmentedSpeechInput.SpeechLevel) return null;
                return p;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException) { return null; }
        }
        internal static void Save(Profile profile)
        {
            if (profile.Acoustic && !profile.Improved) throw new InvalidOperationException("Unverified acoustic profiles cannot replace the saved profile.");
            SpeechAcousticStore.Publish(profile, () => SaveManifest(profile));
        }
        static void SaveManifest(Profile profile)
        {
            var text = Json().Serialize(profile);
            if (Encoding.UTF8.GetByteCount(text) > MaxProfileBytes) throw new InvalidDataException("Calibration profile is too large.");
            var path = PathProvider(); Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(path)) RandomEverywhereInstaller.Storage.EncryptionSafeFile.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal static void Delete() { SpeechAcousticStore.DeleteSaved(); }
        internal static void DeleteManifest() { var path = PathProvider(); if (File.Exists(path)) File.Delete(path); }
        internal static void Merge(MissionSpeechContract contract, Profile profile)
        {
            if (profile == null || !profile.Improved) return;
            int count = contract.Actions.Sum(a => a.Phrases.Length);
            var owners = contract.Actions.SelectMany(a => a.Phrases.Select(p => new { a.Id, Phrase = SpeechExtraPhrases.Clean(p) })).ToArray();
            foreach (var pair in profile.Aliases)
            {
                var action = contract.Actions.FirstOrDefault(a => a.Id == pair.Key);
                var phrase = SpeechExtraPhrases.Clean(pair.Value);
                if (action == null || phrase.Length == 0 || phrase.Length > SpeechExtraPhrases.MaxLength ||
                    owners.Any(o => o.Phrase == phrase) || profile.Aliases.Count(p => SpeechExtraPhrases.Clean(p.Value) == phrase) != 1 || count >= 256) continue;
                action.Phrases = action.Phrases.Concat(new[] { phrase }).ToArray(); count++;
            }
        }
        internal static float SpeechPeak(byte[] pcm)
        {
            var levels = new List<float>();
            for (int start = 0; start < pcm.Length; start += 1280)
            {
                float peak = 0;
                for (int n = start; n + 1 < Math.Min(pcm.Length, start + 1280); n += 2)
                    peak = Math.Max(peak, Math.Abs((int)(short)(pcm[n] | pcm[n + 1] << 8)) / 32768f);
                levels.Add(peak);
            }
            return levels.OrderByDescending(v => v).Skip(3).FirstOrDefault(); // four voiced 40 ms pieces, not a click
        }
        internal static byte[] Segment(byte[] pcm, float level)
        {
            int first = -1, speech = 0, quiet = 0;
            for (int start = 0; start < pcm.Length; start += 1280)
            {
                float peak = 0;
                for (int n = start; n + 1 < Math.Min(pcm.Length, start + 1280); n += 2)
                    peak = Math.Max(peak, Math.Abs((int)(short)(pcm[n] | pcm[n + 1] << 8)) / 32768f);
                if (peak >= level) { if (first < 0) first = start; speech++; quiet = 0; } else if (first >= 0) quiet++;
                if (first >= 0 && quiet >= SegmentedSpeechInput.QuietEndPieces)
                {
                    if (speech >= SegmentedSpeechInput.MinSpeechPieces)
                    {
                        int from = Math.Max(0, first - SegmentedSpeechInput.PrerollPieces * 1280);
                        int length = start + Math.Min(1280, pcm.Length - start) - from;
                        return pcm.Skip(from).Take(length).ToArray();
                    }
                    first = -1; speech = quiet = 0;
                }
            }
            return null; // incomplete or overlong speech is not an actionable command
        }
        internal static WhisperRecognizer.Match MatchAcoustic(Profile profile, byte[] pcm)
        {
            var timer = Stopwatch.StartNew();
            using (var process = Process.GetCurrentProcess())
            {
                double cpu = process.TotalProcessorTime.TotalMilliseconds;
                var clip = Segment(pcm, profile.Level);
                var result = clip == null ? new SpeechMfccDtw.Result() : profile.AcousticModel.Match(SpeechMfccDtw.Extract(clip));
                process.Refresh();
                string phrase;
                bool accepted = result.Accepted && profile.ActionPhrases.TryGetValue(result.Action, out phrase);
                phrase = accepted ? profile.ActionPhrases[result.Action] : "";
                return new WhisperRecognizer.Match { Model = "MFCC + DTW", Text = phrase, Phrase = phrase, Similarity = accepted ? 1f : 0f,
                    RunMs = (int)timer.ElapsedMilliseconds, CpuMs = Math.Max(0, process.TotalProcessorTime.TotalMilliseconds - cpu),
                    MemoryBytes = profile.AcousticModel.PayloadBytes, DtwDistance = double.IsInfinity(result.Distance) ? -1 : result.Distance,
                    DtwMargin = double.IsInfinity(result.Margin) ? -1 : result.Margin };
            }
        }
        internal static void ClearDraft(Profile profile)
        {
            if (profile == null || profile.DraftExamples == null) return;
            foreach (var example in profile.DraftExamples) if (example.Pcm != null) Array.Clear(example.Pcm, 0, example.Pcm.Length);
            profile.DraftExamples.Clear();
        }
        internal sealed class Session
        {
            readonly Context context;
            readonly MissionSpeechContract baseline;
            readonly Context comparison;
            readonly bool acoustic;
            readonly bool standalone;
            readonly Func<Context, string[], byte[], WhisperRecognizer.Match> recognize;
            readonly HashSet<string> hashes = new HashSet<string>();
            internal readonly Profile Result;
            int command, repetition, validation, noise;
            float noisePeak;
            string stage = "ambient";
            internal Session(Context context, MissionSpeechContract contract, Func<Context, string[], byte[], WhisperRecognizer.Match> recognize, bool acoustic = false, Context comparison = null, bool standalone = false)
            {
                if (contract.Actions.Length == 0 || contract.Actions.Length > MaxCommands) throw new InvalidOperationException("Too many calibration commands.");
                this.context = context; baseline = contract; this.recognize = recognize; this.acoustic = acoustic; this.comparison = comparison ?? context; this.standalone = standalone;
                if (standalone && !acoustic) throw new ArgumentException("Standalone calibration requires acoustic templates.");
                if (acoustic)
                {
                    // Prefer a phrase unique to the action; shared generic confirmations cannot identify a command acoustically.
                    foreach (var action in baseline.Actions)
                    {
                        var chosen = action.Phrases.FirstOrDefault(p => baseline.Actions.Count(a => a.Phrases.Any(q => SpeechExtraPhrases.Clean(q) == SpeechExtraPhrases.Clean(p))) == 1) ?? action.Phrases[0];
                        action.Phrases = new[] { chosen }.Concat(action.Phrases.Where(p => p != chosen)).ToArray();
                    }
                }
                Result = new Profile { Context = context, ContextKey = context.Key, Acoustic = acoustic, Standalone = standalone, Schema = acoustic ? 2 : 1 };
                foreach (var action in baseline.Actions) Result.ActionPhrases[action.Id] = action.Phrases[0];
            }
            internal View State(string code = "")
            {
                var action = stage == "training" ? baseline.Actions[command] : stage == "validation" ? baseline.Actions[validation] : null;
                return new View { Running = stage != "complete", Complete = stage == "complete", Stage = stage, Code = code,
                    Action = action == null ? "" : action.Id, Phrase = action == null ? "" : action.Phrases[0],
                    Command = stage == "training" ? command + 1 : validation + 1, Commands = baseline.Actions.Length,
                    Repetition = repetition + 1, Captured = (stage == "ambient" ? 0 : 1) + Result.Training.Count + validation + noise,
                    Total = baseline.Actions.Length * 4 + 4, Negative = noise + 1, Microphone = context.Microphone, Engine = context.Engine, Language = context.Language,
                    Level = Result.Level, Applied = Result.Improved, Aliases = Result.Aliases, Baseline = Result.Baseline, Personal = Result.Personal, Acoustic = acoustic, ExampleBytes = Result.ExampleBytes, ModelBytes = Result.ModelBytes, ImprovementReason = Result.ImprovementReason };
            }
            internal View Record(byte[] pcm)
            {
                if (stage == "complete") throw new InvalidOperationException("Calibration is complete.");
                if (pcm == null || pcm.Length < 1280 || pcm.Length > SpeechRecognitionProcess.MaxPcmBytes || (pcm.Length & 1) != 0) return State("no_audio");
                if (stage == "ambient") { noisePeak = SpeechPeak(pcm); stage = "training"; return State(); }
                var peak = SpeechPeak(pcm);
                var hash = Hash(pcm);
                if (stage != "negative" || noise == 2)
                {
                    if (peak < Math.Max(acoustic ? 0.008f : 0.006f, noisePeak * (acoustic ? 4 : 2))) return State("too_quiet");
                    int clipped = 0;
                    for (int n = 0; n + 1 < pcm.Length; n += 2) if (Math.Abs((int)(short)(pcm[n] | pcm[n + 1] << 8)) >= 32760) clipped++;
                    if (clipped > pcm.Length / 100) return State("clipped");
                    if (hashes.Contains(hash)) return State("duplicate");
                }
                if (stage == "training")
                {
                    var match = acoustic ? new WhisperRecognizer.Match() : Recognize(pcm, false, true);
                    if (!string.IsNullOrEmpty(match.Error)) return State("recognizer_error");
                    if (acoustic) Result.DraftExamples.Add(new SpeechAcousticStore.Draft { Action = baseline.Actions[command].Id, Pcm = (byte[])pcm.Clone() });
                    Result.Training.Add(new Sample { Action = baseline.Actions[command].Id, Hash = hash, Text = match.Text != null && match.Text.Length <= 160 ? SpeechExtraPhrases.Clean(match.Text) : "",
                        SpeechPeak = peak, Confidence = match.Similarity, RunMs = match.RunMs }); hashes.Add(hash);
                    if (++repetition == Repetitions) { repetition = 0; command++; }
                    if (command == baseline.Actions.Length)
                    {
                        try { BuildCandidate(); stage = "validation"; }
                        catch (Exception error) when (error is ArgumentException || error is TimeoutException)
                        {
                            command--; repetition = Repetitions - 1; Result.Training.RemoveAt(Result.Training.Count - 1); hashes.Remove(hash);
                            if (acoustic) { var last = Result.DraftExamples[Result.DraftExamples.Count - 1]; Array.Clear(last.Pcm, 0, last.Pcm.Length); Result.DraftExamples.RemoveAt(Result.DraftExamples.Count - 1); }
                            return State("recognizer_error");
                        }
                    }
                    return State();
                }
                var before = standalone ? new WhisperRecognizer.Match() : Recognize(pcm, false);
                var after = Recognize(pcm, true); // same newly captured PCM, sequential local processes
                if (!string.IsNullOrEmpty(before.Error) || !string.IsNullOrEmpty(after.Error)) return State("recognizer_error");
                string expected = stage == "negative" ? "" : baseline.Actions[validation].Id;
                var a = Classify(before, false); var b = Classify(after, true);
                Result.Validation.Add(new Trial { Hash = hash, Expected = expected, Original = a, Personal = b, OriginalMs = before.RunMs, PersonalMs = after.RunMs, OriginalCpuMs = before.CpuMs, PersonalCpuMs = after.CpuMs, OriginalMemoryBytes = before.MemoryBytes, PersonalMemoryBytes = after.MemoryBytes });
                if (!standalone) AddScore(Result.Baseline, a, expected, before); AddScore(Result.Personal, b, expected, after);
                if (expected.Length > 0 && a == expected && b != expected) Result.Regression = true;
                if (stage == "validation") { hashes.Add(hash); if (++validation == baseline.Actions.Length) stage = "negative"; }
                else if (++noise == 3)
                {
                    bool moreCorrect = Result.Personal.Correct > Result.Baseline.Correct;
                    bool fewerResources = acoustic && Result.Personal.Correct == Result.Baseline.Correct && Result.Personal.CpuMs <= Result.Baseline.CpuMs &&
                        Result.Baseline.MemoryBytes > 0 && Result.ModelBytes < Result.Baseline.MemoryBytes / 4;
                    Result.Improved = (moreCorrect || fewerResources) && !Result.Regression &&
                        Result.Personal.Wrong <= Result.Baseline.Wrong && Result.Personal.NoiseFalseAccepts == 0;
                    if (standalone) Result.Improved = Result.Personal.Correct == baseline.Actions.Length && Result.Personal.Wrong == 0 && Result.Personal.NoiseFalseAccepts == 0;
                    Result.ImprovementReason = Result.Improved ? standalone ? "validated" : moreCorrect ? "accuracy" : "resources" : "none";
                    stage = "complete";
                }
                return State();
            }
            void BuildCandidate()
            {
                var peaks = Result.Training.Select(s => s.SpeechPeak).OrderBy(v => v).ToArray();
                Result.Level = Math.Min(SegmentedSpeechInput.SpeechLevel, Math.Max(0.008f, Math.Max(noisePeak * 3, peaks[peaks.Length / 4] * 0.25f)));
                if (acoustic)
                {
                    Result.Level = Math.Min(Result.Level, Math.Max(0.008f, Math.Max(noisePeak * 3, peaks[0] * 0.75f)));
                    var clock = Stopwatch.StartNew(); var prepared = new List<SpeechMfccDtw.Template>();
                    foreach (var draft in Result.DraftExamples)
                    {
                        prepared.Add(new SpeechMfccDtw.Template { Action = draft.Action, Frames = SpeechMfccDtw.Extract(Segment(draft.Pcm, Result.Level)) });
                        if (clock.ElapsedMilliseconds > 15000) throw new TimeoutException("Acoustic preparation budget exceeded.");
                    }
                    var templates = prepared.ToArray();
                    Result.AcousticModel = SpeechMfccDtw.Train(templates); Result.ModelBytes = Result.AcousticModel.PayloadBytes;
                    Result.ExampleBytes = Result.DraftExamples.Sum(d => (long)d.Pcm.Length + 44);
                    return;
                }
                var proposed = new List<KeyValuePair<string, string>>();
                var known = new HashSet<string>(baseline.Actions.SelectMany(a => a.Phrases).Select(SpeechExtraPhrases.Clean));
                foreach (var group in Result.Training.GroupBy(s => s.Action))
                {
                    var consistent = group.GroupBy(s => s.Text).Where(g => g.Count() >= 2 && g.Key.Length >= 3 && g.Key.Length <= 60 && g.Key != "unk" && !g.Key.Contains(" unk") && !g.Key.StartsWith("unk ") && !known.Contains(g.Key)).FirstOrDefault();
                    if (consistent != null) proposed.Add(new KeyValuePair<string, string>(group.Key, consistent.Key));
                }
                int left = Math.Max(0, 256 - baseline.Actions.Sum(a => a.Phrases.Length));
                foreach (var pair in proposed.Where(p => proposed.Count(q => q.Value == p.Value) == 1).Take(left)) Result.Aliases.Add(pair.Key, pair.Value);
            }
            MissionSpeechContract PersonalContract()
            {
                var copy = new MissionSpeechContract { Culture = context.Culture };
                // Clone the actual baseline, including user extras, without reading any changing file during validation.
                copy.Actions = baseline.Actions.Select(a => new MissionSpeechAction { Id = a.Id, Phrases = a.Phrases.ToArray() }).ToArray();
                bool old = Result.Improved; Result.Improved = true;
                try { Merge(copy, Result); } finally { Result.Improved = old; }
                return copy;
            }
            WhisperRecognizer.Match Recognize(byte[] pcm, bool personal, bool training = false)
            {
                var contract = personal ? PersonalContract() : baseline;
                if (acoustic && personal) return MatchAcoustic(Result, pcm);
                var clip = context.Engine == "windows" ? pcm : Segment(pcm, training ? Math.Min(SegmentedSpeechInput.SpeechLevel, Math.Max(0.008f, noisePeak * 3)) : personal ? Result.Level : SegmentedSpeechInput.SpeechLevel);
                // Learn actual repeated transcripts without telling the decoder the expected command.
                return clip == null ? new WhisperRecognizer.Match() : recognize(acoustic ? comparison : context, training ? new string[0] : contract.Actions.SelectMany(a => a.Phrases).Distinct().ToArray(), clip);
            }
            string Classify(WhisperRecognizer.Match match, bool personal)
            {
                if (match == null || float.IsNaN(match.Similarity) || match.Similarity > 1 || match.Similarity < 0 || string.IsNullOrEmpty(match.Phrase)) return "";
                var phrase = SpeechExtraPhrases.Clean(match.Phrase);
                var owners = (personal ? PersonalContract() : baseline).Actions.Where(a => a.Phrases.Any(p => SpeechExtraPhrases.Clean(p) == phrase)).Select(a => a.Id).Distinct().ToArray();
                var needed = Math.Min(99, context.Minimum + (phrase.Contains(" ") ? 0 : SpeechCommands.SingleWordExtraPercent)) / 100f;
                return owners.Length == 1 && match.Similarity >= needed ? owners[0] : "";
            }
            static void AddScore(Score score, string action, string expected, WhisperRecognizer.Match match)
            {
                score.Samples++; score.LatencyMs.Add(Math.Max(0, match.RunMs)); score.P95Ms = score.LatencyMs.OrderBy(v => v).ElementAt(Math.Max(0, (int)Math.Ceiling(score.LatencyMs.Count * 0.95) - 1));
                score.TotalMs += Math.Max(0, match.RunMs); score.CpuMs += Math.Max(0, match.CpuMs); score.MemoryBytes = Math.Max(score.MemoryBytes, match.MemoryBytes);
                if (expected == "") { if (action != "") score.NoiseFalseAccepts++; }
                else if (action == expected) score.Correct++;
                else if (action == "") score.Rejected++;
                else score.Wrong++;
            }
        }
    }
}
