using System;
using System.Globalization;
using HPGMissionCompanion;

internal static class SpeechCommandTests
{
    sealed class Input : ISpeechInput
    {
        public event Action<string, float> Recognized;
        public event Action<string> Failed;
        public bool Started, Disposed, ThrowOnStart;
        public void Start(CultureInfo culture, string[] phrases)
        {
            if (ThrowOnStart) throw new InvalidOperationException("fixture start failure");
            Started = true;
        }
        public void Say(string text, float confidence = 0.95f) { Recognized?.Invoke(text, confidence); }
        public void Fail() { Failed?.Invoke("fixture input failure"); }
        public void Dispose() { Disposed = true; }
    }
    sealed class RejectingInput : ISpeechInput, ISpeechRejections
    {
        public event Action<string, float> Recognized;
        public event Action<string> Failed;
        public event Action<string, float> Rejected;
        public void Start(CultureInfo culture, string[] phrases) { }
        public void Refuse(string text, float confidence) { Rejected?.Invoke(text, confidence); }
        public void Say(string text, float confidence = 0.95f) { Recognized?.Invoke(text, confidence); }
        public void Dispose() { }
    }
    sealed class WindowedInput : ISpeechInput, ISpeechWindowed
    {
        public event Action<string, float> Recognized { add { } remove { } }
        public event Action<string> Failed { add { } remove { } }
        public event Action<long, string, float> RecognizedInWindow;
        public event Action<long, string, float> RejectedInWindow { add { } remove { } }
        public Func<long> Window { get; set; }
        public void Start(CultureInfo culture, string[] phrases) { }
        public void Say(long window) { RecognizedInWindow?.Invoke(window, "Ready now", 0.99f); }
        public void Dispose() { }
    }
    internal static void Run(Action<bool, string> check)
    {
        long time = 0; int created = 0;
        var input = new Input();
        using (var engine = new SpeechCommands(() => { created++; return input; }, () => time))
        {
            check(created == 0 && !engine.Listening, "Speech construction never opens input");
            bool rejected = false; try { engine.Start(true); } catch (InvalidOperationException) { rejected = true; }
            check(rejected && created == 0, "Empty speech grammar cannot activate microphone");
            var bindings = new[] { new SpeechPhrase { Phrase = "Ready now", Command = "mission.ready" } };
            engine.Configure("en-US", bindings, new[] { "mission.ready" });
            bindings[0].Phrase = "Mutated";
            check(created == 0, "Speech configuration is lazy and isolated from caller mutation");
            rejected = false; try { engine.Start(false); } catch (InvalidOperationException) { rejected = true; }
            check(rejected && created == 0, "Microphone activation requires explicit consent");
            engine.Start(true);
            engine.SetPlaybackActive(true); engine.SetArmed(true); input.Say("Ready now");
            check(engine.TakeIntent() == null, "Companion playback suppresses speech command windows");
            engine.SetPlaybackActive(false);
            input.Say("Ready now"); check(engine.TakeIntent() == null, "Unarmed speech cannot trigger commands");
            engine.SetArmed(true); input.Say("Ready now", 0.5f); input.Say("Ready now", float.NaN); input.Say("Other words");
            check(engine.TakeIntent() == null, "Low confidence, invalid confidence and unknown phrases are rejected");
            input.Say("  READY   now ");
            check(engine.TakeIntent()?.Command == "mission.ready" && engine.TakeIntent() == null, "Exact normalized phrase creates one consumable intent");
            input.Say("Ready now"); check(engine.TakeIntent() == null, "A successful phrase closes the listening window");
            engine.SetArmed(true); input.Say("Ready now"); check(engine.TakeIntent() == null, "Command cooldown suppresses repeated recognition");
            time = 1600; input.Say("Ready now"); time = 2700;
            check(engine.TakeIntent() == null, "Stale recognition intents expire instead of executing late");
            engine.SetArmed(true); time += 10001; input.Say("Ready now");
            check(engine.TakeIntent() == null, "Abandoned listening windows expire");
            engine.SetArmed(true); input.Fail(); input.Say("Ready now");
            check(engine.TakeIntent() == null && engine.Fault.Length > 0, "Input faults disarm command routing");
            engine.Stop(); input.Say("Ready now");
            check(input.Disposed && !engine.Listening && engine.TakeIntent() == null, "Stop disposes input and rejects late callbacks");
            rejected = false; try { engine.Configure("en-US", new[] { new SpeechPhrase { Phrase = "Run", Command = "shell.exec" } }, new[] { "mission.ready" }); } catch (ArgumentException) { rejected = true; }
            check(rejected, "Speech command IDs require explicit allowlisting");
            rejected = false; try { engine.Configure("en-US", new[] { new SpeechPhrase { Phrase = "Ready", Command = "mission.ready" }, new SpeechPhrase { Phrase = " ready ", Command = "mission.ready" } }, new[] { "mission.ready" }); } catch (ArgumentException) { rejected = true; }
            check(rejected, "Duplicate normalized speech phrases are rejected");
        }
        var delayed = new WindowedInput(); long delayedTime = 0;
        using (var engine = new SpeechCommands(() => delayed, () => delayedTime))
        {
            engine.Configure("en-US", new[] { new SpeechPhrase { Phrase = "Ready now", Command = "mission.ready" } }, new[] { "mission.ready" });
            engine.Start(true); engine.SetArmed(true);
            long first = delayed.Window();
            engine.Disarm(); engine.SetArmed(true);
            delayed.Say(first);
            check(first != delayed.Window() && engine.TakeIntent() == null, "Delayed local speech from an earlier press cannot execute in a new window");
            delayed.Say(delayed.Window());
            check(engine.TakeIntent()?.Command == "mission.ready", "Current-window local speech still creates one intent");
            engine.SetArmed(true); delayedTime += 10001;
            check(delayed.Window() == 0, "Local inference gate closes on window expiry without waiting for another PTT event");
        }
        // The user sees what the recognizer heard even when it refused it (debug of a voice that is not understood).
        long refusedTime = 0; var refusing = new RejectingInput();
        using (var engine = new SpeechCommands(() => refusing, () => refusedTime))
        {
            engine.Configure("en-US", new[] { new SpeechPhrase { Phrase = "Ready now", Command = "mission.ready" } }, new[] { "mission.ready" });
            engine.Start(true);
            refusing.Refuse("red a now", 0.40f);
            check(engine.Heard.Length == 0, "A refusal outside a listening window shows nothing");
            engine.SetArmed(true);
            refusing.Refuse("  Red  A Now ", 0.40f);
            check(engine.Heard == "red a now" && engine.HeardNote == "rejected" && Math.Abs(engine.HeardConfidence - 0.40f) < 0.001f, "A refused phrase is shown as heard with its confidence");
            refusing.Refuse("", 0f);
            check(engine.Heard == "?" && engine.HeardNote == "rejected", "A refusal with no text is shown as a question mark");
            refusing.Say("Ready now");
            check(engine.TakeIntent()?.Command == "mission.ready" && engine.HeardNote == "accepted", "A refusal keeps the window open for the next try");
        }
        var failing = new Input { ThrowOnStart = true };
        using (var engine = new SpeechCommands(() => failing))
        {
            engine.Configure("en-US", new[] { new SpeechPhrase { Phrase = "Ready", Command = "mission.ready" } }, new[] { "mission.ready" });
            try { engine.Start(true); } catch (InvalidOperationException) { }
            check(failing.Disposed && !engine.Listening, "Failed speech startup releases input");
        }
    }
}
