using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace HPGMissionCompanion
{
    internal sealed class SpeechPhrase
    {
        public string Phrase { get; set; }
        public string Command { get; set; }
    }
    internal sealed class SpeechIntent
    {
        // First candidate, kept for callers that bind one command per phrase.
        public string Command { get; internal set; }
        // Every command that declares the heard phrase. A single word may belong to several commands: the bridge resolves it
        // by availability at submit time, never by guessing.
        public string[] Candidates { get; internal set; }
        public string Phrase { get; internal set; }
        public float Confidence { get; internal set; }
        internal long Timestamp;
    }
    // Optional: what the recognizer heard but refused (outside the grammar or too unsure). Shown to the user so a command that is not understood can be debugged.
    internal interface ISpeechRejections
    {
        event Action<string, float> Rejected;
    }
    internal interface ISpeechInput : IDisposable
    {
        event Action<string, float> Recognized;
        event Action<string> Failed;
        void Start(CultureInfo culture, string[] phrases);
    }

    // A recognizer that costs real work per phrase (Whisper) asks whether a command window is open before it spends it.
    internal interface ISpeechGated { Func<bool> Gate { get; set; } }

    // A delayed local result belongs to the PTT window that captured it, even if another window is open by then.
    internal interface ISpeechWindowed
    {
        Func<long> Window { get; set; }
        event Action<long, string, float> RecognizedInWindow;
        event Action<long, string, float> RejectedInWindow;
    }

    // Recognition creates bounded, short-lived intents, never simulator writes or shell commands.
    internal sealed class SpeechCommands : IDisposable
    {
        readonly object sync = new object();
        readonly Func<ISpeechInput> factory;
        readonly Func<long> milliseconds;
        readonly Func<bool> playbackBlocked;
        readonly Dictionary<string, long> lastAccepted = new Dictionary<string, long>(StringComparer.Ordinal);
        Dictionary<string, string[]> phrases;
        CultureInfo culture;
        ISpeechInput input;
        SpeechIntent pending;
        bool armed, disposed, playbackActive;
        long windowOpened, windowId;
        string fault = "", heard = "", heardNote = "";
        float heardConfidence;
        // How sure the recognizer must be before a phrase counts, in percent (the option "minimum confidence"; the phrase page test uses the same bar).
        // A single word must be 8 points surer than a phrase of several words: it is easier to hear by chance.
        internal const int DefaultMinimumPercent = 80, LowestMinimumPercent = 30, HighestMinimumPercent = 95, SingleWordExtraPercent = 8;
        internal static volatile int MinimumPercent = DefaultMinimumPercent;
        internal static float NeededConfidence(string phrase)
        {
            int percent = MinimumPercent + (phrase.IndexOf(' ') < 0 ? SingleWordExtraPercent : 0);
            return Math.Min(99, percent) / 100f;
        }
        const long CooldownMs = 1500, IntentLifetimeMs = 1000, WindowLifetimeMs = 10000;

        internal SpeechCommands(Func<ISpeechInput> factory, Func<long> milliseconds = null, Func<bool> playbackBlocked = null)
        {
            this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
            var clock = Stopwatch.StartNew();
            this.milliseconds = milliseconds ?? (() => clock.ElapsedMilliseconds);
            this.playbackBlocked = playbackBlocked ?? (() => false);
        }
        internal string Fault { get { lock (sync) return fault; } }
        internal bool Listening { get { lock (sync) return input != null; } }
        internal bool Armed { get { lock (sync) return armed; } }
        internal bool HasIntent { get { lock (sync) return pending != null; } }
        // The last phrase heard while a command window was open, with the reason it was or was not accepted (for the user's feedback).
        internal string Heard { get { lock (sync) return heard; } }
        internal float HeardConfidence { get { lock (sync) return heardConfidence; } }
        internal string HeardNote { get { lock (sync) return heardNote; } }
        static string Normalize(string phrase, CultureInfo language)
        {
            return Regex.Replace((phrase ?? "").Trim(), @"\s+", " ").ToLower(language);
        }
        internal void Configure(string language, IEnumerable<SpeechPhrase> bindings, IEnumerable<string> allowedCommands)
        {
            var selectedCulture = CultureInfo.GetCultureInfo(language);
            if (selectedCulture.IsNeutralCulture || selectedCulture.Name.Length == 0) throw new ArgumentException("Use an exact recognition culture, such as en-US.");
            var allowed = new HashSet<string>(allowedCommands ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            int count = 0;
            foreach (var binding in bindings ?? Enumerable.Empty<SpeechPhrase>())
            {
                if (binding == null || string.IsNullOrWhiteSpace(binding.Phrase) || binding.Phrase.Length > 160 ||
                    binding.Command == null || !Regex.IsMatch(binding.Command, @"\A[a-z][a-z0-9_.-]{0,63}\z") || !allowed.Contains(binding.Command))
                    throw new ArgumentException("Speech bindings require a short phrase and an explicitly allowed command ID.");
                string key = Normalize(binding.Phrase, selectedCulture);
                List<string> commands;
                if (!grouped.TryGetValue(key, out commands)) grouped.Add(key, commands = new List<string>());
                if (commands.Contains(binding.Command)) throw new ArgumentException("Duplicate or ambiguous speech phrase.");
                commands.Add(binding.Command);
                if (++count > 256) throw new ArgumentException("At most 256 speech phrases are supported.");
            }
            var validated = grouped.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
            lock (sync)
            {
                if (disposed) throw new ObjectDisposedException(nameof(SpeechCommands));
                if (input != null) throw new InvalidOperationException("Stop recognition before changing its grammar.");
                culture = selectedCulture; phrases = validated; pending = null; armed = false; lastAccepted.Clear();
                heard = ""; heardNote = ""; heardConfidence = 0;
            }
        }
        // Only the explicit activation path may open a microphone. Construction/configuration never do.
        internal void Start(bool microphoneConsent)
        {
            ISpeechInput created;
            lock (sync)
            {
                if (disposed) throw new ObjectDisposedException(nameof(SpeechCommands));
                if (!microphoneConsent) throw new InvalidOperationException("Explicit microphone consent is required.");
                if (input != null) throw new InvalidOperationException("Recognition is already active.");
                if (phrases == null || phrases.Count == 0) throw new InvalidOperationException("No mission speech phrases are configured.");
                created = factory(); input = created; fault = ""; armed = false; pending = null;
                if (created is ISpeechWindowed windowed)
                {
                    windowed.Window = () => { lock (sync) return armed && !playbackActive && !playbackBlocked() && milliseconds() - windowOpened <= WindowLifetimeMs ? windowId : 0; };
                    windowed.RecognizedInWindow += (id, text, confidence) => { lock (sync) if (id == windowId) Accept(created, text, confidence); };
                    windowed.RejectedInWindow += (id, text, confidence) => { lock (sync) if (id == windowId) Reject(created, text, confidence); };
                }
                else
                {
                    created.Recognized += (text, confidence) => Accept(created, text, confidence);
                    if (created is ISpeechRejections rejections) rejections.Rejected += (text, confidence) => Reject(created, text, confidence);
                }
                if (created is ISpeechGated gated) gated.Gate = () => Armed;
                created.Failed += error => { lock (sync) if (ReferenceEquals(input, created)) { fault = error; armed = false; pending = null; } };
            }
            try { created.Start(culture, phrases.Keys.ToArray()); }
            catch { Stop(); throw; }
        }
        // Push to talk opens one bounded window; one accepted command closes it.
        internal void SetArmed(bool value)
        {
            lock (sync)
            {
                armed = value && input != null && fault.Length == 0 && !playbackActive && !playbackBlocked();
                windowOpened = milliseconds(); windowId++;
                pending = null;
                if (armed) { heard = ""; heardNote = ""; heardConfidence = 0; }
            }
        }
        // Closing the window keeps an intent that was already accepted (the recognizer answers after the key is released).
        internal void Disarm()
        {
            lock (sync) armed = false;
        }
        // Host playback telemetry must suppress recognition before opening a command window.
        internal void SetPlaybackActive(bool value)
        {
            lock (sync)
            {
                playbackActive = value;
                if (value) { armed = false; pending = null; }
            }
        }
        // The recognizer refused the audio: the best guess it still has is kept as the last thing heard (note "rejected"), the window stays open for another try.
        void Reject(ISpeechInput source, string text, float confidence)
        {
            lock (sync)
            {
                long now = milliseconds();
                if (!ReferenceEquals(input, source) || !armed || playbackBlocked() || fault.Length != 0 || now - windowOpened > WindowLifetimeMs || float.IsNaN(confidence) || confidence > 1) return;
                var key = string.IsNullOrWhiteSpace(text) || text.Length > 160 ? "?" : Normalize(text, culture);
                heard = key; heardConfidence = confidence < 0 ? 0 : confidence; heardNote = "rejected";
            }
        }
        void Accept(ISpeechInput source, string text, float confidence)
        {
            lock (sync)
            {
                long now = milliseconds();
                if (text == null || text.Length > 160 || !ReferenceEquals(input, source) || !armed || playbackBlocked() || fault.Length != 0 || now - windowOpened > WindowLifetimeMs ||
                    float.IsNaN(confidence) || confidence > 1) return;
                string key = Normalize(text, culture);
                heard = key; heardConfidence = confidence;
                string[] commands; long previous;
                if (!phrases.TryGetValue(key, out commands)) { heardNote = "unknown"; return; }
                float needed = NeededConfidence(key);
                if (confidence < needed) { heardNote = "low confidence"; return; }
                if (lastAccepted.TryGetValue(key, out previous) && now - previous < CooldownMs) { heardNote = "repeated"; return; }
                pending = new SpeechIntent { Command = commands[0], Candidates = commands.ToArray(), Phrase = key, Confidence = confidence, Timestamp = now };
                lastAccepted[key] = now; armed = false; heardNote = "accepted";
            }
        }
        internal SpeechIntent TakeIntent()
        {
            lock (sync)
            {
                var result = pending; pending = null;
                return result != null && !playbackBlocked() && milliseconds() - result.Timestamp <= IntentLifetimeMs ? result : null;
            }
        }
        internal void Stop()
        {
            ISpeechInput previous;
            lock (sync) { previous = input; input = null; armed = false; pending = null; }
            if (previous != null) previous.Dispose();
        }
        public void Dispose()
        {
            lock (sync) disposed = true;
            Stop();
        }
    }
}
