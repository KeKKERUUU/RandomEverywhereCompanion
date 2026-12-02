using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RandomEverywhereInstaller.Diagnostics;

namespace HPGMissionCompanion
{
    // Anonymous redirected handles belong to this parent/child pair, not a public endpoint.
    // Neither encoding nor pipe IO runs on speech/logging callbacks.
    internal sealed class WorkerDiagnosticTransport
    {
        private readonly BlockingCollection<object> pending = new BlockingCollection<object>();
        private readonly Task output;
        internal WorkerDiagnosticTransport(TextReader input, TextWriter writer)
        {
            SessionDiagnostics.Transcript.Observer = entry => Enqueue(entry);
            output = Task.Factory.StartNew(() =>
            {
                try
                {
                    foreach (var item in pending.GetConsumingEnumerable())
                    {
                        var entry = item as TranscriptEntry;
                        var bytes = entry == null ? null : Encoding.UTF8.GetBytes(entry.Text);
                        writer.WriteLine(entry == null ? "B|" + item :
                            "L|" + entry.Utc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + (entry.IsError ? "1" : "0") + "|" +
                            bytes.Length.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToBase64String(bytes));
                        if (entry == null || pending.Count == 0) writer.Flush();
                    }
                    writer.Flush();
                }
                catch (Exception) { /* Host gone: local full-error capture remains independent. */ }
                finally { Fail(); }
            }, TaskCreationOptions.LongRunning);
            new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = input.ReadLine()) != null)
                    {
                        Guid token;
                        if (Guid.TryParseExact(line, "N", out token))
                            SessionDiagnostics.Transcript.AtBoundary(() => Enqueue(token.ToString("N")));
                    }
                }
                catch (Exception) { }
            }) { IsBackground = true, Name = "Diagnostic capture barriers" }.Start();
        }
        // A producer racing with CompleteAdding must never throw into the transcript: the entry is simply not transported.
        private void Enqueue(object item)
        {
            try { pending.TryAdd(item); }
            catch (InvalidOperationException) { }
        }

        // The writer is gone (or the stream ended): no consumer remains, so detach the producer and release what is queued.
        // The full local transcript is kept by the transcript itself; nothing is logged through this failed transport.
        private void Fail()
        {
            try { SessionDiagnostics.Transcript.Observer = null; } catch (Exception) { }
            try { pending.CompleteAdding(); } catch (InvalidOperationException) { }
            object ignored;
            while (pending.TryTake(out ignored)) { }
        }

        internal void Finish()
        {
            SessionDiagnostics.Transcript.AtBoundary(() => { SessionDiagnostics.Transcript.Observer = null; pending.CompleteAdding(); });
            output.Wait(500);
        }
    }
}
