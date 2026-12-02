using System;
using System.Collections.Generic;
using System.Threading;

namespace HPGMissionCompanion
{
    // Issue 151: the push to talk sounds (press, squelch) do not depend on the voice commands. With the voice commands off (no consent, no recognizer, no microphone)
    // this watcher reads the push to talk binding and the power of the helicopter (battery master or GPCP switch) and plays the same sounds as the speech controller.
    // While the speech controller is active it does nothing: the controller plays the sounds itself, so a press never sounds twice.
    internal static class PttSoundsWatcher
    {
        const long OpenRetryMs = 3000;
        static readonly object sync = new object();
        static SpeechPttBinding binding = new SpeechPttBinding();
        static IMissionSpeechTransport link;
        static SpeechSimConnectTransport real;
        static Func<long> clock;
        static Func<SpeechPttBinding, bool> isDown = SpeechPttDevices.IsDown;
        static Thread loop;
        static volatile bool stopping;
        static bool pressed, running;
        static long nextOpen;

        internal static bool Running { get { lock (sync) return running; } }

        // The binding and the thread. Called again when the binding changes; a binding that is not set stops the watcher (nothing to watch).
        internal static void Start(Dictionary<string, object> payload)
        {
            var next = new SpeechPttBinding();
            if (payload != null && payload.ContainsKey("PttKind"))
            {
                var kind = Convert.ToString(payload["PttKind"]);
                if (kind == "key") next = SpeechPttDevices.FromKey(Convert.ToInt32(payload["PttVk"]));
                else if (kind == "joy") next = SpeechPttDevices.FromJoystick(Convert.ToInt32(payload["PttDevice"]), Convert.ToInt32(payload["PttButton"]));
            }
            if (!next.IsSet) { Stop(); return; }
            lock (sync) { binding = next; if (running) return; }
            StartCore(null, null, null, true);
        }

        // Test seam: fake link, fake clock and fake key, manual ticks.
        internal static void StartCore(IMissionSpeechTransport injectedLink, Func<long> injectedClock, Func<SpeechPttBinding, bool> injectedDown, bool startThread)
        {
            Stop();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var now = injectedClock ?? (() => timer.ElapsedMilliseconds);
            SpeechSimConnectTransport own = null;
            var source = injectedLink;
            if (source == null)
            {
                // only the two power variables are read; the request variables of the contract are never written by this link
                var contract = SpeechController.ParseContract(SpeechController.EmbeddedContractText(), "EN", "en-US");
                own = new SpeechSimConnectTransport(new[] { SimLink.CtxRadio, SimLink.CtxPower }, contract, now);
                source = own;
            }
            lock (sync)
            {
                clock = now; link = source; real = own; pressed = false; nextOpen = 0; stopping = false; running = true;
                isDown = injectedDown ?? SpeechPttDevices.IsDown;
            }
            Log("Push to talk sounds on without voice commands: " + (binding.IsSet ? binding.Name : "no push to talk set") + ".");
            if (startThread)
            {
                loop = new Thread(Run) { IsBackground = true, Name = "ptt-sounds" };
                loop.Start();
            }
        }

        internal static void Stop()
        {
            Thread joining;
            lock (sync) { if (!running && loop == null) return; stopping = true; joining = loop; loop = null; }
            if (joining != null && joining != Thread.CurrentThread) joining.Join(1500);
            lock (sync)
            {
                running = false; pressed = false;
                PttFeedback.StopSidetone();
                if (real != null) real.Dispose();
                real = null; link = null;
            }
        }

        static void Log(string text) { if (Ctx.Log != null) Ctx.Log("[PTT] " + text); }

        static void Run()
        {
            while (!stopping)
            {
                try { Tick(); }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Log("Error: " + ex.Message)); Thread.Sleep(1000); }
                Thread.Sleep(30);
            }
        }

        internal static void Tick()
        {
            IMissionSpeechTransport source; SpeechSimConnectTransport own; SpeechPttBinding ptt; long now; Func<SpeechPttBinding, bool> read;
            lock (sync) { source = link; own = real; ptt = binding; read = isDown; now = clock == null ? 0 : clock(); if (!running) return; }
            if (SpeechController.Active)
            {
                // the speech controller plays the sounds; its own link is in use, so this one is closed and re-opened after the voice commands stop
                if (own != null && own.IsOpen) own.Dispose();
                pressed = read(ptt);
                return;
            }
            if (own != null && !own.IsOpen && now >= nextOpen)
            {
                try { own.Open(); }
                catch (Exception) { nextOpen = now + OpenRetryMs; }
            }
            bool down = read(ptt);
            if (down == pressed) return;
            pressed = down;
            try
            {
                var snapshot = source.Read();
                Log((down ? "press: " : "release: ") + SpeechController.RadioReason(snapshot, now));
                if (down) PttFeedback.OnPress(SpeechController.PttSoundsCanPlay(snapshot, now));
                else PttFeedback.OnRelease(SpeechController.PttSoundsCanPlay(snapshot, now));
            }
            catch (Exception ex) { ReportedFailure.Report(ex, () => Log("Feedback sound: " + ex.Message)); }
        }
    }
}
