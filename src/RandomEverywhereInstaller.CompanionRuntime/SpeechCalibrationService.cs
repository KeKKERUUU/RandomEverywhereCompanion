using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RandomEverywhereInstaller.Speech;

namespace HPGMissionCompanion
{
    internal static class SpeechCalibrationService
    {
        static SpeechCalibration.Session session;
        static SpeechCalibration.Context context;
        internal static Func<bool, byte[]> Capture = SpeechCalibrationCapture.Record;
        internal static Func<string> Microphone = WindowsSpeechInput.CurrentDeviceName;
        internal static bool Running { get { return session != null; } }
        static string Text(Dictionary<string, object> p, string name, string fallback = "") { return p != null && p.ContainsKey(name) ? Convert.ToString(p[name]) : fallback; }
        internal static SpeechCalibration.Context Context(Dictionary<string, object> payload, MissionSpeechContract contract)
        {
            const string engine = "dtw";
            var model = SpeechMfccDtw.Version;
            var stamp = SpeechMfccDtw.Version;
            // The voice print is bound to the language only, so a new microphone, another volume or a changed command list keeps the trained commands.
            return new SpeechCalibration.Context { Language = Text(payload, "Language", "EN").ToUpperInvariant(), Culture = "",
                Engine = engine, Model = model ?? "", ModelStamp = stamp, Microphone = "", RequestedMicrophone = "", MicrophoneIndex = 0,
                Volume = 0, AutoVolume = true, Minimum = 0, Grammar = "" };
        }
        static string Stamp(string path, string engine)
        {
            if (string.IsNullOrEmpty(path)) return "missing";
            var paths = engine == "whisper" ? new[] { path } : new[] { "am/final.mdl", "conf/model.conf", "graph/Gr.fst", "graph/HCLr.fst" }.Select(p => Path.Combine(path, p));
            return string.Join("|", paths.Select(p => { var info = new FileInfo(p); return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "missing"; }));
        }
        internal static object Begin(Dictionary<string, object> payload)
        {
            if (payload == null || !payload.ContainsKey("Consent") || !Convert.ToBoolean(payload["Consent"])) throw new InvalidOperationException("Explicit microphone consent is required.");
            SpeechController.Stop();
            if (session != null) SpeechCalibration.ClearDraft(session.Result);
            session = null;
            SpeechController.SetMic(payload);
            var language = Text(payload, "Language", "EN").ToUpperInvariant();
            var culture = SpeechController.ResolveCultureFor(false, Text(payload, "Culture"), language, new string[0]);
            var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), language, culture);
            SpeechExtraPhrases.Merge(contract, language);
            var targetPayload = new Dictionary<string, object>(payload); targetPayload["Engine"] = "dtw"; targetPayload["EngineModel"] = "";
            context = Context(targetPayload, contract);
            if (WindowsSpeechInput.Microphones().Length == 0) throw new InvalidOperationException("No microphone was found.");
            if (context.RequestedMicrophone.Length > 0 && !WindowsSpeechInput.Microphones().Any(n => n == context.RequestedMicrophone || context.RequestedMicrophone.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The selected microphone is not connected.");
            session = new SpeechCalibration.Session(context, contract, (c, phrases, pcm) => { throw new InvalidOperationException("ASR comparison is unavailable."); }, true, null, true);
            return session.State();
        }
        internal static object Record()
        {
            if (session == null) throw new InvalidOperationException("Start calibration first.");
            if (context.Microphone != Microphone() || context.MicrophoneIndex != WindowsSpeechInput.ResolveDevice(context.RequestedMicrophone)) return session.State("device_changed");
            if (Math.Abs(WindowsSpeechInput.Volume * 100 - context.Volume) > 0.001 || WindowsSpeechInput.AutoVolume != context.AutoVolume ||
                SpeechCommands.MinimumPercent != context.Minimum || (context.Engine != "dtw" && SpeechController.Engine != context.Engine) ||
                (context.Engine != "windows" && context.Engine != "dtw" && Stamp(context.Model, context.Engine) != context.ModelStamp)) return session.State("settings_changed");
            byte[] pcm = null;
            try
            {
                var step = session.State();
                pcm = Capture(step.Stage == "ambient" || (step.Stage == "negative" && step.Negative <= 2));
                if (context.Microphone != Microphone() || context.MicrophoneIndex != WindowsSpeechInput.ResolveDevice(context.RequestedMicrophone)) return session.State("device_changed");
                var result = session.Record(pcm);
                return result;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is InvalidOperationException || ex is TimeoutException) { return session.State("recognizer_error"); }
            finally { if (pcm != null) Array.Clear(pcm, 0, pcm.Length); }
        }
        internal static object TestDtw(MissionSpeechContract contract, SpeechCalibration.Profile profile)
        {
            if (profile == null || !profile.Acoustic || !profile.Improved) return new { Text = "", Error = "calibration_required", Action = "", Accepted = false, Confidence = 0f, Needed = 1f };
            SpeechController.Stop(); byte[] pcm = null;
            try
            {
                profile.AcousticModel = SpeechAcousticStore.Load(profile);
                pcm = Capture(false); var match = SpeechCalibration.MatchAcoustic(profile, pcm);
                var action = profile.ActionPhrases.FirstOrDefault(p => p.Value == match.Phrase).Key ?? "";
                return new { match.Text, Error = pcm.Length == 0 ? "nodata" : "", Action = action, Accepted = action.Length > 0,
                    Confidence = match.Similarity, Needed = 1f, match.DtwDistance, match.DtwMargin };
            }
            finally { if (pcm != null) Array.Clear(pcm, 0, pcm.Length); }
        }
        internal static object Save()
        {
            if (session == null || !session.State().Complete || !session.Result.Improved) throw new InvalidOperationException("Recognize every command on fresh audio and reject all negative controls before saving.");
            session.Result.SavedUtc = DateTime.UtcNow.ToString("O");
            SpeechCalibration.Save(session.Result);
            var state = session.State(); SpeechCalibration.ClearDraft(session.Result); state.Saved = true; state.Running = false; session = null; context = null;
            return state;
        }
        internal static object Cancel() { if (session != null) SpeechCalibration.ClearDraft(session.Result); session = null; context = null; return new SpeechCalibration.View(); }
        internal static object Delete() { SpeechCalibration.Delete(); return Cancel(); }
        internal static void SetSessionForTest(SpeechCalibration.Session value, SpeechCalibration.Context snapshot) { Cancel(); session = value; context = snapshot; }
        internal static object Status() { return new { Exists = File.Exists(SpeechCalibration.PathProvider()), Running, Path = SpeechCalibration.PathProvider() }; }
    }
}
