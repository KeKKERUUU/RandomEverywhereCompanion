using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HPGMissionCompanion
{
    // Feedback sounds of the push to talk (request of the mission side, 2026-10-24): the press, the squelch at the release, the sidetone, the tones of
    // the acknowledgement of a spoken command. Everything is played here, locally; no variable is written. The caller decides whether the radio can work
    // (battery master or GPCP switch on, CARLS connected); only the Test buttons of the options ignore that. The files are in Audio\ptt and can be replaced.
    internal static class PttFeedback
    {
        // Silence rendered before a push to talk sound, so the output device is running when the click starts (issue 118).
        internal const int PreRollMs = 90;
        internal const string Click = "click.wav", Beep1 = "beep1.wav", Beep2 = "beep2.wav", Squelch = "squelch.wav", Ack = "ack.wav", Nack = "nack.wav", User = "user.wav";
        const int SampleRate = 22050, MaxFileBytes = 4 * 1024 * 1024;
        static readonly object sync = new object();

        // The master volume (0-100) and the output device of the voices in use; the worker sets both.
        internal static Func<int> Master = () => 100;
        internal static Func<int> Device = () => -1;
        // Tests: gets (file, level in percent) instead of the sound card.
        internal static Action<string, int> Sink;

        static PttSettings Options { get { return Ctx.Settings == null ? new PttSettings() : Ctx.Settings.Ptt; } }
        internal static string Folder { get { return Path.Combine(Ctx.AudioDir, "ptt"); } }

        // The six files the user can replace. A file that exists is never touched.
        internal static void EnsureFiles()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var made = new Dictionary<string, Func<float[]>>
                {
                    { Click, MakeClick }, { Beep1, delegate { return MakeTone(1000, 1000, 0.090, 0.55); } }, { Beep2, delegate { return MakeTone(1500, 1500, 0.070, 0.55); } },
                    { Squelch, MakeSquelch }, { Ack, delegate { return MakeTone(700, 1200, 0.140, 0.55); } }, { Nack, delegate { return MakeTone(650, 330, 0.200, 0.55); } }
                };
                foreach (var pair in made)
                {
                    var path = Path.Combine(Folder, pair.Key);
                    if (File.Exists(path)) continue;
                    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
                    File.WriteAllBytes(temporary, WavBytes(pair.Value()));
                    File.Move(temporary, path);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ReportedFailure.Report(ex, () => Log("[WARN] the sounds of the push to talk could not be prepared: " + ex.Message));
            }
        }

        static void Log(string text) { if (Ctx.Log != null) Ctx.Log(text); }

        // ---- the events ------------------------------------------------------------------------------------------------------------
        internal static void OnPress(bool radioCanWork)
        {
            var o = Options;
            if (!radioCanWork)
            {
                // user rule 2026-11-17: with the power off the click still sounds, so the press is always heard
                if (o.Enabled) { Log("[PTT] press: click only, no power or no simulator data"); Play(Click); }
                else Log("[PTT] press: no sound, the feedback sounds are off");
                return;
            }
            if (o.Enabled)
            {
                var file = PressSound(o);
                Log("[PTT] press: " + (file == null ? "no sound chosen (Press " + o.Press + ")" : "sound " + file));
                if (file != null) Play(file);
            }
            else Log("[PTT] press: no sound, the feedback sounds are off");
            if (o.Sidetone && o.SidetoneVolume > 0) StartSidetone(o.SidetoneVolume);
        }

        internal static void OnRelease(bool radioCanWork)
        {
            StopSidetone();
            var o = Options;
            if (!radioCanWork || !o.Enabled) { Log("[PTT] release: no sound, " + (!radioCanWork ? "no power or no simulator data" : "the feedback sounds are off")); return; }
            var file = ReleaseSound(o);
            Log("[PTT] release: " + (file == null ? "no sound chosen (Release " + o.Release + ", Squelch " + o.Squelch + ")" : "sound " + file));
            if (file != null) Play(file);
        }

        static string PressSound(PttSettings options)
        {
            return options.Press == "Click" ? Click : options.Press == "Beep1" ? Beep1 : options.Press == "Beep2" ? Beep2 : options.Press == "User" ? User : null;
        }

        static string ReleaseSound(PttSettings options)
        {
            return options.Release == "Beep" ? Beep2 : options.Release == "Squelch" && options.Squelch ? Squelch : null;
        }

        // accepted: the mission clicked the button; otherwise the command was refused. The words, if any, follow after the tone.
        internal static bool OnAcknowledgement(bool accepted, bool radioCanWork)
        {
            var o = Options;
            if (!radioCanWork) return false;
            if (accepted) { if (!o.AckTones) return false; Play(Ack); return true; }
            if (!o.NackTones) return false;
            Play(Nack);
            return true;
        }

        // The press ended with nothing recognized: the refusal tone, so the pilot knows the command was not understood (user 2026-11-17).
        internal static void OnNothingRecognized(bool radioCanWork)
        {
            if (radioCanWork && Options.NackTones) Play(Nack);
        }

        // The Test buttons of the options: no power rule.
        internal static void Preview(string kind)
        {
            var o = Options;
            string file;
            switch (kind)
            {
                case "press": file = PressSound(o); break;
                case "release": file = ReleaseSound(o); break;
                case "ack": file = Ack; break;
                case "nack": file = Nack; break;
                default: throw new ArgumentException("Unknown sound: " + kind);
            }
            if (file != null) Play(file);
        }

        // ---- playing ---------------------------------------------------------------------------------------------------------------
        static void Play(string name)
        {
            var level = Options.Volume;
            var master = Math.Max(0, Math.Min(100, Master()));
            if (Sink != null) { Sink(name, level * master / 100); return; }
            var device = Device();
            var queued = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var path = Path.Combine(Folder, name);
                    if (!File.Exists(path)) EnsureFiles();
                    if (!File.Exists(path)) { Log("[WARN] push to talk sound " + name + " is not in " + Folder); return; }
                    if (new FileInfo(path).Length > MaxFileBytes) { Log("[WARN] push to talk sound " + name + " is larger than 4 MB and was not played"); return; }
                    var wav = SyntheticNotificationAudio.Render(File.ReadAllBytes(path), level, master, PreRollMs);
                    var started = DateTime.UtcNow;
                    var played = new WaveOutPlayback().Play(wav, device);
                    var done = DateTime.UtcNow;
                    Log("[PTT] " + name + (played ? " played" : " NOT played (the device could not be opened or the file is not PCM)") + "; level " + level + "% x master " + master + "%; device " + device +
                        "; waited " + (int)(started - queued).TotalMilliseconds + " ms, played " + (int)(done - started).TotalMilliseconds + " ms, pre-roll " + PreRollMs + " ms");
                }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Log("[WARN] push to talk sound " + name + ": " + ex.Message)); }
            });
        }

        // ---- sidetone: the microphone to the headset while the key is held; silent while a voice of the program speaks (no loop with the sound of the simulator) ----
        static WaveInEvent micIn;
        static WaveOutEvent micOut;
        static BufferedWaveProvider micBuffer;
        static volatile int sidetoneVolume;

        internal static bool SidetoneActive { get { lock (sync) return micIn != null; } }

        static void StartSidetone(int volume)
        {
            if (Sink != null) { sidetoneVolume = volume; lock (sync) { if (micIn == null) Sink("sidetone", volume); } return; }
            lock (sync)
            {
                if (micIn != null) return;
                try
                {
                    sidetoneVolume = volume;
                    var format = new WaveFormat(16000, 16, 1);
                    micBuffer = new BufferedWaveProvider(format) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(400) };
                    ISampleProvider chain = new WdlResamplingSampleProvider(micBuffer.ToSampleProvider(), 44100);
                    chain = new MonoToStereoSampleProvider(chain);
                    micOut = new WaveOutEvent { DeviceNumber = Device(), DesiredLatency = 80 };
                    micOut.Init(chain.ToWaveProvider());
                    micIn = new WaveInEvent { DeviceNumber = WindowsSpeechInput.ResolveDevice(WindowsSpeechInput.MicDevice), WaveFormat = format, BufferMilliseconds = 30, NumberOfBuffers = 3 };
                    micIn.DataAvailable += OnMicData;
                    micOut.Play();
                    micIn.StartRecording();
                }
                catch (Exception ex)
                {
                    ReportedFailure.Report(ex, () => Log("[WARN] sidetone could not start: " + ex.Message));
                    DisposeSidetone();
                }
            }
        }

        static void OnMicData(object sender, WaveInEventArgs args)
        {
            var buffer = micBuffer;
            if (buffer == null || args.BytesRecorded < 2) return;
            // a voice of the program is speaking: the sidetone would feed the sound back through the simulator
            if (PlaybackSpeechGate.Current.IsBlocked) return;
            var count = args.BytesRecorded & ~1;
            var scaled = new byte[count];
            var gain = Math.Max(0, Math.Min(100, sidetoneVolume)) / 100.0;
            for (int offset = 0; offset < count; offset += 2)
            {
                double value = (short)(args.Buffer[offset] | (args.Buffer[offset + 1] << 8)) * gain;
                if (value > 32767) value = 32767; else if (value < -32768) value = -32768;
                var sample = (short)value;
                scaled[offset] = (byte)(sample & 0xFF); scaled[offset + 1] = (byte)((sample >> 8) & 0xFF);
            }
            buffer.AddSamples(scaled, 0, count);
        }

        internal static void StopSidetone()
        {
            lock (sync)
            {
                if (Sink != null) { sidetoneVolume = 0; return; }
                DisposeSidetone();
            }
        }

        static void DisposeSidetone()
        {
            var input = micIn; var output = micOut;
            micIn = null; micOut = null; micBuffer = null;
            if (input != null)
            {
                input.DataAvailable -= OnMicData;
                try { input.StopRecording(); } catch (Exception) { }
                input.Dispose();
            }
            if (output != null)
            {
                try { output.Stop(); } catch (Exception) { }
                output.Dispose();
            }
        }

        // ---- the default sounds ----------------------------------------------------------------------------------------------------
        static float[] MakeTone(double from, double to, double seconds, double amplitude)
        {
            int n = (int)(seconds * SampleRate), fade = (int)(0.006 * SampleRate);
            var data = new float[n];
            double phase = 0;
            for (int i = 0; i < n; i++)
            {
                phase += 2 * Math.PI * (from + (to - from) * i / n) / SampleRate;
                double envelope = i < fade ? i / (double)fade : i > n - fade ? (n - i) / (double)fade : 1.0;
                data[i] = (float)(Math.Sin(phase) * amplitude * envelope);
            }
            return data;
        }

        static float[] MakeClick()
        {
            var random = new Random(1);
            int n = (int)(0.020 * SampleRate);
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)SampleRate;
                data[i] = (float)((random.NextDouble() * 2 - 1) * 0.5 * Math.Exp(-t / 0.004) + Math.Sin(2 * Math.PI * 1800 * t) * 0.35 * Math.Exp(-t / 0.003));
            }
            return data;
        }

        // a band of noise that dies away: the tail of a radio transmission, about 110 ms
        static float[] MakeSquelch()
        {
            var random = new Random(2);
            int n = (int)(0.110 * SampleRate);
            var data = new float[n];
            double last = 0;
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)SampleRate, noise = random.NextDouble() * 2 - 1;
                last = last * 0.35 + noise * 0.65;
                data[i] = (float)(last * 0.45 * Math.Exp(-t / 0.045));
            }
            return data;
        }

        static byte[] WavBytes(float[] data)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                int bytes = data.Length * 2;
                writer.Write(new[] { 'R', 'I', 'F', 'F' }); writer.Write(36 + bytes); writer.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
                writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(SampleRate); writer.Write(SampleRate * 2); writer.Write((short)2); writer.Write((short)16);
                writer.Write(new[] { 'd', 'a', 't', 'a' }); writer.Write(bytes);
                foreach (var sample in data) writer.Write((short)Math.Max(-32768, Math.Min(32767, Math.Round(sample * 32767.0))));
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
