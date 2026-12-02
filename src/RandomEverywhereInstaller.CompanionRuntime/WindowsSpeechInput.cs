using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using NAudio.Wave;

namespace HPGMissionCompanion
{
    // Local Windows grammar recognizer; no cloud service, recording or voice-model download (the one-shot dictation of the phrase page is in SpeechDictation).
    // The microphone is captured here (chosen device, volume, automatic volume) and handed to the recognizer as a live stream; the audio is never stored.
    internal sealed class WindowsSpeechInput : ISpeechInput, ISpeechRejections
    {
        // Live options: changed by the host while the microphone is open.
        internal static volatile string MicDevice = "";
        internal static double Volume = 1.0;
        internal static volatile bool AutoVolume = true;
        // What the pilot sees: the loudest sample since the last read (after the volume), and the gain applied right now.
        static volatile float peakSinceRead;
        static double currentGain = 1.0;
        const double AutoTarget = 0.30, AutoMaxGain = 20.0, SilencePeak = 0.006;

        // The sound the live recognizer captures, after the volume: the phrase page listens to it instead of opening a second capture
        // of the same device (a Bluetooth headset gives nothing to a second capture, while the level bar shows the first).
        static int captures;
        internal static bool IsCapturing { get { return System.Threading.Volatile.Read(ref captures) > 0; } }
        internal static event Action<byte[]> AudioTap;

        // The recognizer refuses on its own below a confidence of its own (60 by default): it is kept under the program's bar, so a result
        // between the two reaches the bar of the option instead of being thrown away.
        internal static int EngineRejectionPercent() { return Math.Max(0, Math.Min(60, SpeechCommands.MinimumPercent - 10)); }
        internal static void ApplyRejection(SpeechRecognitionEngine target)
        {
            try { target.UpdateRecognizerSetting("CFGConfidenceRejectionThreshold", EngineRejectionPercent()); }
            catch (Exception) { } // a recognizer without the setting keeps its own bar
        }
        static WindowsSpeechInput live;
        internal static void ApplyLiveRejection()
        {
            var current = live; var target = current == null ? null : current.engine;
            if (target != null) ApplyRejection(target);
        }

        SpeechRecognitionEngine engine;
        bool counted; // this input is counted in IsCapturing
        WaveInEvent capture;
        LiveStream stream;
        public event Action<string, float> Recognized;
        public event Action<string> Failed;
        public event Action<string, float> Rejected;

        internal static string[] AvailableCultures()
        {
            return SpeechRecognitionEngine.InstalledRecognizers().Select(recognizer => recognizer.Culture.Name).Distinct().OrderBy(name => name).ToArray();
        }

        internal static string[] Microphones()
        {
            var names = new List<string>();
            for (int index = 0; index < WaveInEvent.DeviceCount; index++) names.Add(WaveInEvent.GetCapabilities(index).ProductName);
            return names.ToArray();
        }

        internal static int ResolveDevice(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            var names = Microphones();
            for (int index = 0; index < names.Length; index++) if (names[index] == name) return index;
            for (int index = 0; index < names.Length; index++) if (name.StartsWith(names[index], StringComparison.OrdinalIgnoreCase) || names[index].StartsWith(name, StringComparison.OrdinalIgnoreCase)) return index;
            return 0; // a microphone that is no longer connected falls back to the Windows default
        }

        // Issue 157: what the microphone gave while a push to talk window was open (peak 0..1 before the gain, number of 40 ms pieces), read by the controller.
        static double windowPeak; static int windowPieces;
        internal static void ResetWindow() { windowPeak = 0; System.Threading.Interlocked.Exchange(ref windowPieces, 0); }
        internal static void ReadWindow(out double peak, out int pieces) { peak = windowPeak; pieces = windowPieces; }
        internal const double SilenceFloor = SilencePeak;
        internal static string CurrentDeviceName() { try { var names = Microphones(); return names.Length == 0 ? "(no microphone)" : names[Math.Min(ResolveDevice(MicDevice), names.Length - 1)]; } catch (Exception) { return "(unknown)"; } }

        // The gain the live recognizer works with now (1 when the commands are off), for the one-shot dictation of the phrase page.
        internal static double ProbeGain() { return AutoVolume ? Math.Max(1.0, currentGain) : 1.0; }

        // Level 0..1 since the last call, and the gain now applied.
        internal static void ReadLevel(out double level, out double gain)
        {
            level = peakSinceRead; peakSinceRead = 0; gain = currentGain;
        }

        public void Start(CultureInfo culture, string[] phrases)
        {
            if (engine != null) throw new InvalidOperationException("Speech input is already active.");
            var recognizer = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(candidate => candidate.Culture.Name == culture.Name);
            if (recognizer == null) throw new InvalidOperationException("No local Windows speech recognizer is installed for " + culture.Name + ".");
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("No microphone was found.");
            var created = new SpeechRecognitionEngine(recognizer);
            engine = created; live = this;
            ApplyRejection(created);
            try
            {
                var grammar = new GrammarBuilder { Culture = culture };
                grammar.Append(new Choices(phrases));
                created.LoadGrammar(new Grammar(grammar));
                created.EndSilenceTimeout = TimeSpan.FromMilliseconds(180);
                created.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(350);
                created.SpeechRecognized += OnRecognized;
                created.SpeechRecognitionRejected += OnRejected;
                created.RecognizeCompleted += OnCompleted;
                stream = new LiveStream();
                currentGain = 1.0; peakSinceRead = 0;
                capture = new WaveInEvent { DeviceNumber = ResolveDevice(MicDevice), WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 4 };
                capture.DataAvailable += OnData;
                capture.RecordingStopped += OnCaptureStopped;
                created.SetInputToAudioStream(stream, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                System.Threading.Interlocked.Increment(ref captures); counted = true;
                capture.StartRecording();
                created.RecognizeAsync(RecognizeMode.Multiple);
            }
            catch { Dispose(); throw; }
        }

        void OnData(object sender, WaveInEventArgs args)
        {
            var output = Condition(args.Buffer, args.BytesRecorded & ~1);
            if (output == null) return;
            var target = stream;
            if (target != null) target.Write(output);
            Tap(output);
        }

        // The other recognizers (Whisper, Vosk) capture the same way: they count as a capture and give the phrase page the same tap.
        internal static void CountCapture(int delta) { System.Threading.Interlocked.Add(ref captures, delta); }
        internal static void Tap(byte[] output) { var tap = AudioTap; if (tap != null) tap(output); }

        // Chosen volume and automatic volume applied to one piece of microphone sound; updates the level and gain the pilot sees.
        internal static byte[] Condition(byte[] buffer, int count)
        {
            if (count <= 0) return null;
            int peakRaw = 0;
            for (int offset = 0; offset < count; offset += 2)
            {
                int sample = (short)(buffer[offset] | (buffer[offset + 1] << 8));
                int magnitude = sample < 0 ? -sample : sample;
                if (magnitude > peakRaw) peakRaw = magnitude;
            }
            double raw = peakRaw / 32768.0, gain = currentGain;
            if (raw > windowPeak) windowPeak = raw;
            System.Threading.Interlocked.Increment(ref windowPieces);
            if (AutoVolume)
            {
                // fast to lower (never clip), slow to raise, never raised on silence
                if (raw > SilencePeak)
                {
                    double wanted = Math.Max(1.0, Math.Min(AutoMaxGain, AutoTarget / raw));
                    gain = wanted < gain ? wanted : gain + (wanted - gain) * 0.04;
                }
            }
            else gain = 1.0;
            currentGain = gain;
            double total = gain * Volume;
            var output = new byte[count];
            float peak = 0;
            for (int offset = 0; offset < count; offset += 2)
            {
                double value = (short)(buffer[offset] | (buffer[offset + 1] << 8)) * total;
                if (value > 32767) value = 32767; else if (value < -32768) value = -32768;
                short sample = (short)value;
                output[offset] = (byte)(sample & 0xFF); output[offset + 1] = (byte)((sample >> 8) & 0xFF);
                int absolute = sample < 0 ? -(int)sample : sample; // Math.Abs(short) throws on -32768, which a clipped peak reaches
                float magnitude = absolute / 32768f;
                if (magnitude > peak) peak = magnitude;
            }
            if (peak > peakSinceRead) peakSinceRead = peak;
            return output;
        }

        void OnCaptureStopped(object sender, StoppedEventArgs args)
        {
            if (ReferenceEquals(sender, capture) && args.Exception != null) Failed?.Invoke(args.Exception.Message);
        }

        void OnRecognized(object sender, SpeechRecognizedEventArgs args)
        {
            if (ReferenceEquals(sender, engine) && args.Result != null) Recognized?.Invoke(args.Result.Text, args.Result.Confidence);
        }
        void OnRejected(object sender, SpeechRecognitionRejectedEventArgs args)
        {
            if (ReferenceEquals(sender, engine)) Rejected?.Invoke(args.Result == null ? "" : args.Result.Text, args.Result == null ? 0f : args.Result.Confidence);
        }
        void OnCompleted(object sender, RecognizeCompletedEventArgs args)
        {
            if (ReferenceEquals(sender, engine)) Failed?.Invoke(args.Error == null ? "Recognition stopped; explicit restart required." : args.Error.Message);
        }
        public void Dispose()
        {
            if (ReferenceEquals(live, this)) live = null;
            var previous = engine; engine = null;
            var microphone = capture; capture = null;
            var pipe = stream; stream = null;
            if (microphone != null)
            {
                if (counted) { counted = false; System.Threading.Interlocked.Decrement(ref captures); }
                microphone.DataAvailable -= OnData; microphone.RecordingStopped -= OnCaptureStopped;
                try { microphone.StopRecording(); } catch (Exception) { }
                microphone.Dispose();
            }
            if (pipe != null) pipe.Close();
            if (previous == null) return;
            previous.SpeechRecognized -= OnRecognized;
            previous.RecognizeCompleted -= OnCompleted;
            try { previous.RecognizeAsyncCancel(); }
            finally { previous.Dispose(); }
        }

        // A blocking read-only stream that the recognizer pulls from; it ends when closed.
        internal sealed class LiveStream : Stream
        {
            readonly Queue<byte[]> chunks = new Queue<byte[]>();
            byte[] current = new byte[0];
            int position;
            bool closed;
            public void Write(byte[] data)
            {
                lock (chunks)
                {
                    if (closed) return;
                    // a stalled consumer never grows the queue without bound (about 2 s of audio)
                    if (chunks.Count > 50) chunks.Dequeue();
                    chunks.Enqueue(data); System.Threading.Monitor.Pulse(chunks);
                }
            }
            public override void Close()
            {
                lock (chunks) { closed = true; System.Threading.Monitor.PulseAll(chunks); }
                base.Close();
            }
            public override int Read(byte[] buffer, int offset, int count)
            {
                // The recognizer reads like a file: a read is filled completely, and only the end of the stream returns less.
                int total = 0;
                while (total < count)
                {
                    if (position >= current.Length)
                    {
                        lock (chunks)
                        {
                            while (chunks.Count == 0 && !closed) System.Threading.Monitor.Wait(chunks);
                            if (chunks.Count == 0) return total;
                            current = chunks.Dequeue(); position = 0;
                        }
                    }
                    int n = Math.Min(count - total, current.Length - position);
                    Buffer.BlockCopy(current, position, buffer, offset + total, n);
                    position += n; total += n;
                }
                return total;
            }
            public override bool CanRead { get { return true; } }
            // The recognizer's stream wrapper asks for Length and Position even on a live source: report an endless, unseekable-in-practice stream.
            public override bool CanSeek { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return long.MaxValue; } }
            public override long Position { get { return 0; } set { } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { return 0; }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }
}
