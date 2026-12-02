using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace HPGMissionCompanion
{
    // SpellCaster's capture -> speech segment -> local ASR pattern, using the existing multilingual models.
    // The inexpensive level detector runs only in a valid PTT window; native ASR lives in one killable child.
    // No backlog: one utterance may be in flight, and it must finish in its original window.
    internal abstract class SegmentedSpeechInput : CapturedSpeechInput, ISpeechWindowed
    {
        internal const float SpeechLevel = 0.04f;
        internal const int QuietEndPieces = 8, PrerollPieces = 6, MinSpeechPieces = 4, MaxPieces = 200;
        internal const float RejectBelow = 0.55f;
        internal float Level = SpeechLevel;
        public Func<long> Window { get; set; }
        public event Action<long, string, float> RecognizedInWindow;
        public event Action<long, string, float> RejectedInWindow;
        readonly SpeechRecognitionProcess.Configuration configuration;
        readonly BlockingCollection<Clip> queue = new BlockingCollection<Clip>(1);
        readonly Queue<byte[]> preroll = new Queue<byte[]>();
        readonly List<byte[]> utterance = new List<byte[]>();
        readonly object audioSync = new object();
        SpeechRecognitionProcess process;
        Thread worker;
        int speechPieces, quietPieces, busy;
        long segmentWindow;
        bool inSpeech;
        internal sealed class Clip { internal byte[] Pcm; internal long Window; internal long Created; }
        protected SegmentedSpeechInput(string engine, string model, string language)
        {
            configuration = new SpeechRecognitionProcess.Configuration { Engine = engine, Model = model, Language = language };
        }
        // Deterministic seams exercise segmentation, backpressure and stale-result rejection without native models/devices.
        internal Func<byte[], WhisperRecognizer.Match> Recognizer;
        internal Action<string> Diagnostic = text => { if (Ctx.Log != null) Ctx.Log("[SPEECH] " + text); };
        long CurrentWindow { get { return Disposed ? 0 : Window != null ? Window() : WindowOpen ? 1 : 0; } }
        protected override void Prepare()
        {
            configuration.Phrases = Phrases;
            configuration.Prompt = string.Join(", ", Phrases.Take(40));
            if (Recognizer == null)
            {
                var startup = Stopwatch.StartNew();
                process = new SpeechRecognitionProcess();
                process.Start(configuration);
                Diagnostic("Local " + configuration.Engine + " ready in " + startup.ElapsedMilliseconds + " ms.");
                Recognizer = pcm => process.Recognize(pcm);
            }
            worker = new Thread(Work) { IsBackground = true, Name = "local-speech-segments", Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }
        protected override void Release()
        {
            lock (audioSync) { queue.CompleteAdding(); Reset(); }
            var child = process;
            if (child != null) child.Dispose();
            var thread = worker; worker = null;
            if (thread != null && thread != Thread.CurrentThread) thread.Join(500);
        }
        void Reset() { inSpeech = false; utterance.Clear(); preroll.Clear(); speechPieces = quietPieces = 0; }
        protected override void OnAudio(byte[] pcm)
        {
            lock (audioSync)
            {
                long current = CurrentWindow;
                if (current == 0 || Volatile.Read(ref busy) != 0) { Reset(); segmentWindow = current; return; }
                if (segmentWindow != current) { Reset(); segmentWindow = current; }
                float peak = 0;
                for (int at = 0; at + 1 < pcm.Length; at += 2)
                    peak = Math.Max(peak, Math.Abs((int)(short)(pcm[at] | (pcm[at + 1] << 8))) / 32768f);
                bool loud = peak >= Level;
                if (!inSpeech)
                {
                    if (!loud) { preroll.Enqueue(pcm); while (preroll.Count > PrerollPieces) preroll.Dequeue(); return; }
                    inSpeech = true; utterance.AddRange(preroll); preroll.Clear();
                }
                utterance.Add(pcm);
                if (loud) { speechPieces++; quietPieces = 0; } else quietPieces++;
                if (quietPieces < QuietEndPieces && utterance.Count < MaxPieces) return;
                // Never dispatch a partial command cut in mid-speech: discard until the next quiet endpoint.
                if (utterance.Count >= MaxPieces && quietPieces < QuietEndPieces)
                {
                    Reset(); Diagnostic("Local speech dropped: eight-second utterance limit.");
                    suppressedWindow = current;
                    return;
                }
                var heard = speechPieces;
                var pieces = utterance.ToArray();
                Reset();
                if (heard < MinSpeechPieces) return;
                if (suppressedWindow == current) return;
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
                var bytes = pieces.SelectMany(piece => piece).ToArray();
                if (!queue.TryAdd(new Clip { Pcm = bytes, Window = current, Created = Stopwatch.GetTimestamp() }))
                    Interlocked.Exchange(ref busy, 0);
            }
        }
        long suppressedWindow;
        void Work()
        {
            try
            {
                foreach (var clip in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (CurrentWindow != clip.Window) { Diagnostic("Local speech dropped: PTT window expired before recognition."); continue; }
                        var match = Recognizer(clip.Pcm);
                        var elapsed = (Stopwatch.GetTimestamp() - clip.Created) * 1000 / Stopwatch.Frequency;
                        Diagnostic("Local " + configuration.Engine + " recognition: " + elapsed + " ms, " + clip.Pcm.Length / 32 + " ms audio.");
                        if (CurrentWindow != clip.Window || elapsed > SpeechRecognitionProcess.RecognitionTimeoutMs)
                        { Diagnostic("Local speech dropped: stale recognition result."); continue; }
                        if (!string.IsNullOrEmpty(match.Error)) { RaiseFailed(configuration.Engine + ": " + match.Error); return; }
                        var heard = SpeechExtraPhrases.Clean(match.Text);
                        if (heard.Length == 0) { Diagnostic("Local speech: no words detected."); continue; }
                        if (match.Phrase.Length == 0 || match.Similarity < RejectBelow)
                        {
                            if (RejectedInWindow != null) RejectedInWindow(clip.Window, heard, match.Similarity);
                            else RaiseRejected(heard, match.Similarity);
                        }
                        else
                        {
                            if (RecognizedInWindow != null) RecognizedInWindow(clip.Window, match.Phrase, match.Similarity);
                            else RaiseRecognized(match.Phrase, match.Similarity);
                        }
                    }
                    finally { Interlocked.Exchange(ref busy, 0); }
                }
            }
            catch (Exception error) { if (!Disposed) RaiseFailed(configuration.Engine + ": " + error.Message); }
            finally { if (process != null) process.Dispose(); }
        }
        internal void StartForTest(string[] phrases) { Phrases = phrases; Prepare(); }
        internal void FeedForTest(byte[] pcm) { OnAudio(pcm); }
    }
}
