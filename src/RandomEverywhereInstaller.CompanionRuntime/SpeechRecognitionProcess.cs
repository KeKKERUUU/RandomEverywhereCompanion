using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Vosk;

namespace HPGMissionCompanion
{
    // Native ASR is disposable: a hung model must not hold the audio/runtime process or accumulate parked native threads.
    // One child per active local recognizer, one request at a time, inherited anonymous pipes, no audio files or network.
    internal sealed class SpeechRecognitionProcess : IDisposable
    {
        internal const int StartupTimeoutMs = 10000, RecognitionTimeoutMs = 2200, MaxPcmBytes = 16000 * 2 * 8;
        internal const int MaxMessageChars = 512 * 1024;
        internal sealed class Configuration
        {
            public string Engine, Model, Language, Prompt, Culture;
            public string[] Phrases;
            public bool FreeDictation;
            public int MinimumPercent = SpeechCommands.DefaultMinimumPercent;
        }
        internal sealed class Request { public string Pcm; }
        internal sealed class Response
        {
            public string Error = "";
            public WhisperRecognizer.Match Match;
        }
        readonly Process process;
        StreamWriter input;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = MaxMessageChars };
        int disposed, busy;

        internal SpeechRecognitionProcess() : this(typeof(SpeechRecognitionProcess).Assembly.Location,
            "--speech-recognition " + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)) { }

        // Test transport uses the same process/pipe/deadline path with a fixture child and no native model or microphone.
        internal SpeechRecognitionProcess(string executable, string arguments)
        {
            process = new Process { StartInfo = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executable)
            } };
            // Prevent native math runtimes from consuming the simulator's full CPU budget.
            process.StartInfo.EnvironmentVariables["OMP_NUM_THREADS"] = "2";
            process.StartInfo.EnvironmentVariables["OPENBLAS_NUM_THREADS"] = "1";
            process.StartInfo.EnvironmentVariables["MKL_NUM_THREADS"] = "2";
            try
            {
                if (!process.Start()) throw new IOException("The speech recognition process did not start.");
                input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                // Vosk/Whisper native diagnostics use stderr. Drain continuously without retaining unbounded output.
                process.ErrorDataReceived += (_, __) => { };
                process.BeginErrorReadLine();
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
            }
            catch { Dispose(); throw; }
        }

        internal int ProcessId { get { return process.Id; } }

        internal void Start(Configuration configuration, int timeoutMs = StartupTimeoutMs)
        {
            Exchange(json.Serialize(configuration), timeoutMs);
        }

        internal WhisperRecognizer.Match Recognize(byte[] pcm, int timeoutMs = RecognitionTimeoutMs)
        {
            if (pcm == null || pcm.Length == 0 || pcm.Length > MaxPcmBytes || (pcm.Length & 1) != 0)
                throw new ArgumentException("Speech audio must be at most eight seconds of 16 kHz mono PCM16.");
            var response = Exchange(json.Serialize(new Request { Pcm = Convert.ToBase64String(pcm) }), timeoutMs);
            if (response.Match == null) throw new InvalidDataException("No speech recognition result.");
            return response.Match;
        }

        Response Exchange(string request, int timeoutMs)
        {
            if (timeoutMs < 1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            if (request.Length > MaxMessageChars) throw new InvalidDataException("Speech recognition request too large.");
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(SpeechRecognitionProcess));
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw new InvalidOperationException("Speech recognition is already busy.");
            try
            {
                var operation = Task.Run(() =>
                {
                    input.WriteLine(request);
                    var line = ReadBoundedLine(process.StandardOutput);
                    if (line == null) throw new EndOfStreamException("Speech recognition process exited.");
                    return json.Deserialize<Response>(line);
                });
                // Observe even a failure arriving after a timeout; killing the child releases the blocked pipe operation.
                operation.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                if (!Task.WhenAny(operation, Task.Delay(timeoutMs)).GetAwaiter().GetResult().Equals(operation))
                {
                    Dispose();
                    throw new TimeoutException("Speech recognition exceeded " + timeoutMs + " ms; its process was stopped.");
                }
                var response = operation.GetAwaiter().GetResult();
                if (response == null) throw new InvalidDataException("Invalid speech recognition response.");
                if (!string.IsNullOrEmpty(response.Error)) throw new InvalidOperationException(response.Error);
                return response;
            }
            catch { Dispose(); throw; }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        internal static string ReadBoundedLine(TextReader reader)
        {
            var line = new StringBuilder();
            int value;
            while ((value = reader.Read()) != -1)
            {
                if (value == '\n') return line.ToString().TrimEnd('\r');
                if (line.Length >= MaxMessageChars) throw new InvalidDataException("Speech recognition message too large.");
                line.Append((char)value);
            }
            return line.Length == 0 ? null : throw new EndOfStreamException("Incomplete speech recognition message.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            // Kill closes the inherited pipe handles. Do not wait for native code or run native Dispose in the parent.
            // Process.Dispose does not synchronously dispose redirected StreamReader/Writer while another thread uses them.
            process.Dispose();
        }

        internal static int RunChild(string parentId)
        {
            int id;
            if (!int.TryParse(parentId, out id)) return 2;
            var watchdog = new Thread(() =>
            {
                while (true)
                {
                    try { using (var parent = Process.GetProcessById(id)) if (parent.HasExited) break; }
                    catch (ArgumentException) { break; }
                    Thread.Sleep(1000);
                }
                Environment.Exit(0);
            }) { IsBackground = true, Name = "speech-parent" };
            watchdog.Start();
            var json = new JavaScriptSerializer { MaxJsonLength = MaxMessageChars };
            // Only this protocol owns stdout, native diagnostics remain on stderr.
            using (var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
            using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true })
            {
                try
                {
                    var config = json.Deserialize<Configuration>(ReadBoundedLine(input) ?? "");
                    if (config == null || (config.Engine != "vosk" && config.Engine != "whisper" && config.Engine != "windows") ||
                        string.IsNullOrEmpty(config.Model) || (config.Engine != "windows" && !Path.IsPathRooted(config.Model)) ||
                        config.Phrases == null || config.Phrases.Length > 256)
                        throw new InvalidDataException("Invalid local speech configuration.");
                    Model model = null; VoskRecognizer vosk = null;
                    System.Speech.Recognition.SpeechRecognitionEngine windows = null;
                    if (config.Engine == "vosk")
                    {
                        VoskSpeechInput.EnsureNatives(); Vosk.Vosk.SetLogLevel(-1);
                        model = new Model(config.Model);
                        var grammar = new string[config.Phrases.Length + 1];
                        for (int n = 0; n < config.Phrases.Length; n++) grammar[n] = SpeechExtraPhrases.Clean(config.Phrases[n]); grammar[grammar.Length - 1] = "[unk]";
                        vosk = config.FreeDictation ? new VoskRecognizer(model, 16000f) : new VoskRecognizer(model, 16000f, json.Serialize(grammar)); vosk.SetWords(true);
                    }
                    else if (config.Engine == "windows")
                    {
                        windows = new System.Speech.Recognition.SpeechRecognitionEngine(CultureInfo.GetCultureInfo(config.Culture));
                        var grammar = new System.Speech.Recognition.GrammarBuilder { Culture = CultureInfo.GetCultureInfo(config.Culture) };
                        if (config.FreeDictation) windows.LoadGrammar(new System.Speech.Recognition.DictationGrammar());
                        else
                        {
                            grammar.Append(new System.Speech.Recognition.Choices(config.Phrases));
                            windows.LoadGrammar(new System.Speech.Recognition.Grammar(grammar));
                        }
                        SpeechCommands.MinimumPercent = Math.Max(SpeechCommands.LowestMinimumPercent, Math.Min(SpeechCommands.HighestMinimumPercent, config.MinimumPercent));
                        windows.EndSilenceTimeout = TimeSpan.FromMilliseconds(180);
                        windows.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(350);
                        WindowsSpeechInput.ApplyRejection(windows);
                    }
                    else WhisperRecognizer.LoadNative(config.Model);
                    output.WriteLine(json.Serialize(new Response()));
                    string line;
                    while ((line = ReadBoundedLine(input)) != null)
                    {
                        var request = json.Deserialize<Request>(line);
                        var pcm = Convert.FromBase64String(request.Pcm ?? "");
                        if (pcm.Length == 0 || pcm.Length > MaxPcmBytes || (pcm.Length & 1) != 0) throw new InvalidDataException("Invalid speech audio length.");
                        WhisperRecognizer.Match match;
                        if (windows != null)
                        {
                            var clock = Stopwatch.StartNew();
                            using (var audio = new MemoryStream(pcm, false))
                            {
                                windows.SetInputToAudioStream(audio, new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
                                var heard = windows.Recognize(TimeSpan.FromSeconds(8));
                                match = new WhisperRecognizer.Match { Text = heard == null ? "" : heard.Text,
                                    Phrase = heard == null ? "" : heard.Text, Similarity = heard == null ? 0 : heard.Confidence,
                                    RunMs = (int)clock.ElapsedMilliseconds, AudioMs = pcm.Length / 32 };
                            }
                        }
                        else if (vosk != null)
                        {
                            var clock = Stopwatch.StartNew();
                            vosk.Reset(); vosk.AcceptWaveform(pcm, pcm.Length);
                            match = VoskSpeechInput.Parse(vosk.FinalResult(), config.Phrases);
                            match.Model = "vosk " + Path.GetFileName(config.Model);
                            match.RunMs = (int)clock.ElapsedMilliseconds; match.AudioMs = pcm.Length / 32;
                        }
                        else
                        {
                            var samples = new float[Math.Max(17600, pcm.Length / 2)];
                            for (int n = 0; n < pcm.Length / 2; n++) samples[n] = (short)(pcm[2 * n] | (pcm[2 * n + 1] << 8)) / 32768f;
                            match = WhisperRecognizer.TranscribeNative(config.Model, samples, config.Language, config.Prompt, config.Phrases);
                        }
                        output.WriteLine(json.Serialize(new Response { Match = match }));
                        GC.KeepAlive(model);
                    }
                    return 0;
                }
                catch (Exception error)
                {
                    output.WriteLine(json.Serialize(new Response { Error = error.GetType().Name + ": " + error.Message }));
                    return 1;
                }
            }
        }
    }
}
