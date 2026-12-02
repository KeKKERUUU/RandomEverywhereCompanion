using System;
using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace HPGMissionCompanion
{
    // Decode notification WAVs before gain application; never fall back to unscaled playback.
    internal static class SyntheticNotificationAudio
    {
        internal static byte[] Render(byte[] wav, double level, int master) { return Render(wav, level, master, 0); }

        // preRollMs: silence before the sound. A very short sound (the click of the push to talk) opened on a device that is still starting is lost or clipped (issue 118).
        internal static byte[] Render(byte[] wav, double level, int master, int preRollMs)
        {
            using (var input = new MemoryStream(wav, false))
            using (var reader = new WaveFileReader(input))
            using (var output = new MemoryStream())
            {
                var gain = new VolumeSampleProvider(reader.ToSampleProvider());
                gain.Volume = (float)(Math.Max(0, Math.Min(100, level)) / 100.0 * Math.Max(0, Math.Min(100, master)) / 100.0);
                ISampleProvider chain = gain;
                if (preRollMs > 0) chain = new OffsetSampleProvider(gain) { DelayBy = TimeSpan.FromMilliseconds(Math.Min(preRollMs, 500)) };
                WaveFileWriter.WriteWavFileToStream(output, chain.ToWaveProvider16());
                return output.ToArray();
            }
        }
    }
}
