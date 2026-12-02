using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace HPGMissionCompanion
{
    internal static class SpeechCalibrationCapture
    {
        // At most six seconds PCM16 (192 KB), with a finite device wait. Always stopped/disposed before inference starts.
        internal static byte[] Record(bool ambient)
        {
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("No microphone was found.");
            using (var data = new MemoryStream())
            using (var done = new ManualResetEventSlim(false))
            using (var mic = new WaveInEvent { DeviceNumber = WindowsSpeechInput.ResolveDevice(WindowsSpeechInput.MicDevice),
                WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 4 })
            {
                var gate = new object();
                bool closed = false; int voiced = 0, quiet = 0; Exception failed = null;
                mic.RecordingStopped += (_, args) => { lock (gate) { if (!closed && args.Exception != null) { failed = args.Exception; done.Set(); } } };
                mic.DataAvailable += (_, args) =>
                {
                    lock (gate)
                    {
                        if (closed) return;
                        int count = Math.Min(args.BytesRecorded & ~1, 192000 - (int)data.Length);
                        if (count <= 0) { done.Set(); return; }
                        var pcm = WindowsSpeechInput.Condition(args.Buffer, count);
                        if (pcm == null) return;
                        data.Write(pcm, 0, pcm.Length);
                        float peak = 0;
                        for (int n = 0; n + 1 < pcm.Length; n += 2) peak = Math.Max(peak, Math.Abs((int)(short)(pcm[n] | pcm[n + 1] << 8)) / 32768f);
                        if (peak >= 0.006f) { voiced++; quiet = 0; } else quiet++;
                        if ((ambient && data.Length >= 64000) || (!ambient && voiced >= 4 && quiet >= 18) || data.Length >= 192000) done.Set();
                    }
                };
                try { mic.StartRecording(); done.Wait(6500); }
                finally
                {
                    lock (gate) closed = true;
                    try { mic.StopRecording(); } catch (Exception) { }
                    // The event is deliberately not disposed until capture callbacks have been detached by WaveInEvent.Dispose.
                }
                if (failed != null) throw new IOException("Microphone capture failed.", failed);
                lock (gate) return data.ToArray();
            }
        }
    }
}
