using System;
using System.Diagnostics;
using System.Threading;

namespace HPGMissionCompanion
{
    // Covers both playback pipelines without changing their audio data or output devices.
    internal sealed class PlaybackSpeechGate
    {
        internal static PlaybackSpeechGate Current = new PlaybackSpeechGate();
        readonly object sync = new object();
        readonly Func<long> now;
        int active;
        long quietAfter;
        internal PlaybackSpeechGate(Func<long> clock = null)
        {
            var timer = Stopwatch.StartNew();
            now = clock ?? (() => timer.ElapsedMilliseconds);
        }
        internal bool IsBlocked { get { lock (sync) return active > 0 || now() < quietAfter; } }
        internal IDisposable Begin()
        {
            lock (sync) active++;
            return new Lease(this);
        }
        void End()
        {
            lock (sync) { active--; quietAfter = now() + 500; }
        }
        sealed class Lease : IDisposable
        {
            PlaybackSpeechGate owner;
            internal Lease(PlaybackSpeechGate owner) { this.owner = owner; }
            public void Dispose() { var previous = Interlocked.Exchange(ref owner, null); if (previous != null) previous.End(); }
        }
    }
}
