using System;
using System.Globalization;
using NAudio.Wave;

namespace HPGMissionCompanion
{
    // Base of the recognizers that take the microphone sound themselves (Whisper, Vosk): same chosen device, volume and automatic volume as the
    // Windows recognizer, same level bar, same tap for the phrase page. The sound is analysed in memory and never stored.
    internal abstract class CapturedSpeechInput : ISpeechInput, ISpeechRejections, ISpeechGated
    {
        public event Action<string, float> Recognized;
        public event Action<string> Failed;
        public event Action<string, float> Rejected;
        public Func<bool> Gate { get; set; }

        WaveInEvent capture;
        bool counted; volatile bool disposed;
        protected CultureInfo Culture;
        protected string[] Phrases = new string[0];

        // Is a command window open now? Without a gate (tests) always.
        protected bool WindowOpen { get { var gate = Gate; return gate == null || gate(); } }
        protected bool Disposed { get { return disposed; } }

        protected abstract void Prepare();                // loads the model; throws when it cannot
        protected abstract void OnAudio(byte[] pcm16k);   // one conditioned piece (40 ms) of 16 kHz 16 bit mono sound
        protected abstract void Release();                // frees the model and stops workers

        protected void RaiseRecognized(string text, float confidence) { var handler = Recognized; if (handler != null) handler(text, confidence); }
        protected void RaiseRejected(string text, float confidence) { var handler = Rejected; if (handler != null) handler(text, confidence); }
        protected void RaiseFailed(string error) { var handler = Failed; if (handler != null) handler(error); }

        public void Start(CultureInfo culture, string[] phrases)
        {
            if (capture != null) throw new InvalidOperationException("Speech input is already active.");
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("No microphone was found.");
            Culture = culture; Phrases = phrases ?? new string[0];
            try
            {
                Prepare();
                capture = new WaveInEvent { DeviceNumber = WindowsSpeechInput.ResolveDevice(WindowsSpeechInput.MicDevice), WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 4 };
                capture.DataAvailable += OnData;
                capture.RecordingStopped += OnStopped;
                WindowsSpeechInput.CountCapture(1); counted = true;
                capture.StartRecording();
            }
            catch { Dispose(); throw; }
        }

        void OnData(object sender, WaveInEventArgs args)
        {
            if (disposed) return;
            var output = WindowsSpeechInput.Condition(args.Buffer, args.BytesRecorded & ~1);
            if (output == null) return;
            WindowsSpeechInput.Tap(output);
            try { OnAudio(output); }
            catch (Exception ex) { RaiseFailed(ex.Message); }
        }

        void OnStopped(object sender, StoppedEventArgs args)
        {
            if (ReferenceEquals(sender, capture) && args.Exception != null) RaiseFailed(args.Exception.Message);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            var microphone = capture; capture = null;
            if (microphone != null)
            {
                if (counted) { counted = false; WindowsSpeechInput.CountCapture(-1); }
                microphone.DataAvailable -= OnData; microphone.RecordingStopped -= OnStopped;
                try { microphone.StopRecording(); } catch (Exception) { }
                microphone.Dispose();
            }
            try { Release(); } catch (Exception) { }
        }
    }
}
