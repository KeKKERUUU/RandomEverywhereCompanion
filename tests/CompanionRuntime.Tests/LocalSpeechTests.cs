using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using HPGMissionCompanion;

internal static class LocalSpeechTests
{
    // A fake native worker exercises real OS pipes/kill/EOF/deadlines. No model, audio device, UI or simulator.
    internal static int Child(string mode)
    {
        var json = new JavaScriptSerializer();
        using (var input = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8))
        using (var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true })
        {
            if (mode == "startup-hang") { Thread.Sleep(30000); return 0; }
            var configuration = json.Deserialize<SpeechRecognitionProcess.Configuration>(input.ReadLine());
            output.WriteLine("{}");
            input.ReadLine();
            if (mode == "recognize-hang") { Thread.Sleep(30000); return 0; }
            if (mode == "exit") return 0;
            if (mode == "large") { output.Write(new string('x', SpeechRecognitionProcess.MaxMessageChars + 1)); output.Flush(); Thread.Sleep(30000); return 0; }
            if (mode == "unicode") output.WriteLine(json.Serialize(new SpeechRecognitionProcess.Response { Match = new WhisperRecognizer.Match { Text = configuration.Phrases[0], Phrase = configuration.Phrases[0], Similarity = 1f } }));
            else if (mode == "error") output.WriteLine("{\"Error\":\"bad model\"}");
            else output.WriteLine(json.Serialize(new SpeechRecognitionProcess.Response { Match = new WhisperRecognizer.Match { Text = "ready now", Phrase = "ready now", Similarity = 1f } }));
            input.ReadLine();
        }
        return 0;
    }
    static SpeechRecognitionProcess Fixture(string mode)
    {
        return new SpeechRecognitionProcess(Assembly.GetExecutingAssembly().Location, "--speech-test-worker " + mode);
    }
    internal static void Run(Action<bool, string> check)
    {
        var config = new SpeechRecognitionProcess.Configuration();
        var clip = new byte[1280];
        using (var worker = Fixture("ok"))
        {
            worker.Start(config);
            check(worker.Recognize(clip).Phrase == "ready now", "Speech child returns one correlated result over inherited pipes");
        }
        using (var worker = Fixture("unicode"))
        {
            worker.Start(new SpeechRecognitionProcess.Configuration { Phrases = new[] { "è pronto, unité" } });
            check(worker.Recognize(clip).Phrase == "è pronto, unité", "Speech pipes preserve accented phrases independently of the Windows console code page");
        }
        foreach (var mode in new[] { "startup-hang", "recognize-hang", "exit", "large", "error" })
        {
            var timer = Stopwatch.StartNew(); bool refused = false;
            int childId;
            using (var worker = Fixture(mode))
            {
                childId = worker.ProcessId;
                try { worker.Start(config, 1000); worker.Recognize(clip, 1000); }
                catch (Exception error)
                {
                    refused = mode == "startup-hang" || mode == "recognize-hang" ? error is TimeoutException
                        : mode == "exit" ? error is EndOfStreamException
                        : mode == "large" ? error is InvalidDataException
                        : error is InvalidOperationException && error.Message == "bad model";
                }
            }
            bool exited;
            try { using (var child = Process.GetProcessById(childId)) exited = child.WaitForExit(2000); }
            catch (ArgumentException) { exited = true; }
            check(exited, "Failed speech child " + mode + " is actually terminated, not parked");
            check(refused && timer.ElapsedMilliseconds < 5000, "Speech child " + mode + " fails within its deadline and can be disposed");
        }
        using (var worker = Fixture("recognize-hang"))
        {
            worker.Start(config);
            Exception failure = null;
            var running = new Thread(() => { try { worker.Recognize(clip, 10000); } catch (Exception error) { failure = error; } });
            running.Start(); Thread.Sleep(100); worker.Dispose();
            check(running.Join(2000) && failure != null, "Stop kills an in-flight speech call and unblocks its pipe read");
        }
        using (var worker = Fixture("ok"))
        {
            worker.Start(config);
            bool refused = false;
            try { worker.Recognize(new byte[SpeechRecognitionProcess.MaxPcmBytes + 2]); } catch (ArgumentException) { refused = true; }
            check(refused, "Oversized audio never reaches the speech process");
        }

        var parsed = VoskSpeechInput.Parse("{\"text\":\"ready now\",\"result\":[{\"conf\":0.9},{\"conf\":0.7}]}", new[] { "ready now" });
        check(parsed.Phrase == "ready now" && Math.Abs(parsed.Similarity - 0.8f) < 0.001f, "Vosk result keeps exact grammar matching and word confidence");
        check(VoskSpeechInput.Parse("{\"text\":\"[unk]\",\"result\":[{\"conf\":1}]}", new[] { "ready now" }).Phrase.Length == 0, "Unknown Vosk speech cannot become a command");

        check(VoskSpeechInput.Parse("{\"text\":\"sì conferma\",\"result\":[{\"conf\":1}]}", new[] { "sì, conferma" }).Phrase == "sì, conferma", "Punctuation in a declared Vosk phrase maps back to the original command without dropping accented words");
        Segmentation(check);
    }
    static byte[] Piece(bool loud)
    {
        var result = new byte[1280];
        if (loud) for (int n = 0; n < result.Length; n += 2) { result[n] = 0; result[n + 1] = 16; }
        return result;
    }
    static void Say(WhisperSpeechInput input)
    {
        for (int n = 0; n < 5; n++) input.FeedForTest(Piece(true));
        for (int n = 0; n < SegmentedSpeechInput.QuietEndPieces; n++) input.FeedForTest(Piece(false));
    }
    static void Segmentation(Action<bool, string> check)
    {
        long window = 0; int calls = 0, results = 0;
        using (var entered = new ManualResetEvent(false))
        using (var finish = new ManualResetEvent(false))
        using (var done = new ManualResetEvent(false))
        using (var input = new WhisperSpeechInput("fixture", "en"))
        {
            input.Window = () => Interlocked.Read(ref window);
            input.Diagnostic = text => { if (text.Contains("stale")) done.Set(); };
            input.Recognizer = pcm => { Interlocked.Increment(ref calls); entered.Set(); finish.WaitOne(2000); return new WhisperRecognizer.Match { Text = "ready now", Phrase = "ready now", Similarity = 1f }; };
            input.RecognizedInWindow += (id, text, confidence) => Interlocked.Increment(ref results);
            input.StartForTest(new[] { "ready now" });
            Say(input);
            check(calls == 0, "Closed PTT captures no utterances and runs no native inference");
            Interlocked.Exchange(ref window, 1);
            for (int n = 0; n < 20; n++) input.FeedForTest(Piece(false));
            check(calls == 0, "Silence does not invoke local ASR");
            input.FeedForTest(Piece(true));
            for (int n = 0; n < 12; n++) input.FeedForTest(Piece(false));
            check(calls == 0, "Short microphone clicks do not invoke local ASR");
            Say(input); check(entered.WaitOne(2000), "A completed speech segment starts inference");
            Say(input); Say(input);
            Interlocked.Exchange(ref window, 2); finish.Set();
            check(done.WaitOne(2000) && calls == 1 && results == 0, "Busy recognition has no backlog and its result cannot enter the next PTT window");
        }
        using (var finished = new ManualResetEvent(false))
        using (var input = new WhisperSpeechInput("fixture", "en"))
        {
            window = 3;
            input.Window = () => window;
            input.Diagnostic = _ => { };
            input.Recognizer = pcm => new WhisperRecognizer.Match { Text = "ready now", Phrase = "ready now", Similarity = 1f };
            input.RecognizedInWindow += (id, text, confidence) => { if (id == 3 && text == "ready now") finished.Set(); };
            input.StartForTest(new[] { "ready now" }); Say(input);
            check(finished.WaitOne(2000), "A timely local result retains its PTT window and phrase");
        }
        using (var input = new WhisperSpeechInput("fixture", "en"))
        {
            int count = 0; window = 4;
            input.Window = () => window; input.Diagnostic = _ => { };
            input.Recognizer = pcm => { count++; return new WhisperRecognizer.Match(); };
            input.StartForTest(new[] { "ready now" });
            for (int n = 0; n < SegmentedSpeechInput.MaxPieces + 10; n++) input.FeedForTest(Piece(true));
            for (int n = 0; n < 12; n++) input.FeedForTest(Piece(false));
            check(count == 0, "Overlong uninterrupted noise is discarded instead of transcribing a partial command");
        }
    }
}
