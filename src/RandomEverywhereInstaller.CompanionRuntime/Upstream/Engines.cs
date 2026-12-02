// HPG Mission Companion - speech engines: Windows (OneCore) voices and Piper, plus the player queue.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    // The Windows.Media.SpeechSynthesis classes are used through reflection and dynamic: no Windows SDK metadata is needed to build.
    internal static class WinRt
    {
        public static readonly Type SynthType = Type.GetType("Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType=WindowsRuntime");

        public static System.Collections.IEnumerable AllVoices()
        {
            return (System.Collections.IEnumerable)SynthType.GetProperty("AllVoices").GetValue(null, null);
        }

        static readonly System.Reflection.MethodInfo AsStreamForRead = FindAsStreamForRead();

        static System.Reflection.MethodInfo FindAsStreamForRead()
        {
            System.Reflection.Assembly asm = System.Reflection.Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
            foreach (System.Reflection.MethodInfo m in asm.GetType("System.IO.WindowsRuntimeStreamExtensions").GetMethods())
                if (m.Name == "AsStreamForRead" && m.GetParameters().Length == 1) return m;
            throw new InvalidOperationException("AsStreamForRead not found");
        }

        static readonly Type AsyncInfoType = Type.GetType("Windows.Foundation.IAsyncInfo, Windows.Foundation, ContentType=WindowsRuntime");
        static readonly Type AsyncOperationType = Type.GetType("Windows.Foundation.IAsyncOperation`1, Windows.Foundation, ContentType=WindowsRuntime");
        static readonly Type StreamType = Type.GetType("Windows.Media.SpeechSynthesis.SpeechSynthesisStream, Windows.Media.SpeechSynthesis, ContentType=WindowsRuntime");

        static dynamic synth;
        static string synthId;
        static double synthRate;

        public static byte[] Render(string winId, double rate, string text)
        {
            if (synth == null || synthId != winId || synthRate != rate)
            {
                dynamic s = Activator.CreateInstance(SynthType);
                foreach (dynamic v in AllVoices())
                {
                    if ((string)v.Id == winId) { s.Voice = v; break; }
                }
                try { s.Options.SpeakingRate = rate; } catch (Exception) { }
                synth = s; synthId = winId; synthRate = rate;
            }
            object op = synth.SynthesizeTextToStreamAsync(text);
            System.Reflection.PropertyInfo statusProperty = AsyncInfoType.GetProperty("Status");
            int status;
            do
            {
                status = Convert.ToInt32(statusProperty.GetValue(op, null));
                if (status == 0) Thread.Sleep(5);
            } while (status == 0);
            if (status != 1) throw new InvalidOperationException("speech synthesis failed (status " + status + ")");
            object stream = AsyncOperationType.MakeGenericType(StreamType).GetMethod("GetResults").Invoke(op, null);
            Stream st = (Stream)AsStreamForRead.Invoke(null, new object[] { stream });
            using (st)
            using (MemoryStream copy = new MemoryStream())
            {
                st.CopyTo(copy);
                return copy.ToArray();
            }
        }
    }

    // One piper.exe kept running per voice, speaker and speed: the model is loaded once, then every line of text
    // written to its standard input answers with the path of a wav file on its standard output.
    internal sealed class PiperHost
    {
        public string Key;
        public DateTime LastUsed = DateTime.UtcNow;
        readonly Process proc;
        readonly string outDir;
        readonly BlockingCollection<string> outLines = new BlockingCollection<string>();
        readonly Queue<string> errLines = new Queue<string>();
        readonly StreamWriter input;
        // One request/answer transaction at a time per host: the standard input and output are shared, so a second request
        // would otherwise receive the wav path of the first. Leases keep pool eviction away from a host that is in use.
        readonly object transaction = new object();
        public int Leases;
        volatile bool stopped;

        public PiperHost(string key, VoiceInfo v, double lengthScale)
        {
            Key = key;
            outDir = PiperOutputStorage.Create(Ctx.BaseDir);
            StringBuilder args = new StringBuilder();
            args.Append("--model \"").Append(v.ModelPath).Append("\" --config \"").Append(v.ConfigPath).Append("\"");
            args.Append(" --output_dir \"").Append(outDir).Append("\"");
            args.Append(" --length_scale ").Append(lengthScale.ToString("0.00", CultureInfo.InvariantCulture));
            if (v.Speaker >= 0) args.Append(" --speaker ").Append(v.Speaker.ToString(CultureInfo.InvariantCulture));
            ProcessStartInfo psi = new ProcessStartInfo(Ctx.PiperExe, args.ToString());
            psi.WorkingDirectory = Ctx.PiperDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            proc = new Process();
            proc.StartInfo = psi;
            proc.OutputDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) outLines.Add(e.Data); };
            proc.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (errLines) { errLines.Enqueue(e.Data); while (errLines.Count > 12) errLines.Dequeue(); }
            };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            input = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false));
            input.NewLine = "\n";
            input.AutoFlush = true;
        }

        public bool Alive { get { try { return !proc.HasExited; } catch (Exception) { return false; } } }

        string LastErrors()
        {
            lock (errLines) { return string.Join(" | ", errLines.ToArray()); }
        }

        public byte[] Synthesize(string text, int timeoutMs)
        {
            lock (transaction)
            {
                if (stopped) throw new InvalidOperationException("Piper host was stopped");
                return SynthesizeLocked(text, timeoutMs);
            }
        }

        byte[] SynthesizeLocked(string text, int timeoutMs)
        {
            LastUsed = DateTime.UtcNow;
            string line;
            while (outLines.TryTake(out line)) { }
            input.WriteLine(text.Replace("\r", " ").Replace("\n", " "));
            string path = null;
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                if (outLines.TryTake(out line, 200))
                {
                    if (line.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) { path = line.Trim(); break; }
                }
                else if (!Alive) break;
            }
            if (path == null) throw new InvalidOperationException("Piper gave no audio" + (Alive ? " (timeout)" : " (process ended)") + ": " + LastErrors());
            path = PiperOutputStorage.ValidateOutput(outDir, path);
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    try { File.Delete(path); } catch (Exception) { }
                    return bytes;
                }
                catch (IOException) { Thread.Sleep(50); }
            }
            throw new IOException("cannot read " + path);
        }

        public void Stop()
        {
            stopped = true;
            try { input.Close(); } catch (Exception) { }
            try { if (!proc.HasExited) proc.Kill(); } catch (Exception) { }
            try { PiperOutputStorage.Cleanup(outDir); } catch (Exception) { }
        }
    }

    internal static class PiperEngine
    {
        const int MaxHosts = 4;
        static readonly List<PiperHost> pool = new List<PiperHost>();
        static readonly object poolLock = new object();

        public static byte[] Render(VoiceInfo v, double speed, string text)
        {
            double ls = Math.Round(v.LengthScale / Math.Max(0.5, speed), 2);
            string key = v.ModelPath + "|" + v.Speaker + "|" + ls.ToString("0.00", CultureInfo.InvariantCulture);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                PiperHost host = Get(key, v, ls);
                try { return host.Synthesize(text, 30000); }
                catch (Exception ex)
                {
                    Drop(host);
                    if (attempt == 1) throw;
                    ReportedFailure.Report(ex, () => Ctx.Log("[WARN] Piper restarted: " + ex.Message));
                }
                finally { Interlocked.Decrement(ref host.Leases); }
            }
            throw new InvalidOperationException("Piper failed");
        }

        static PiperHost Get(string key, VoiceInfo v, double ls)
        {
            lock (poolLock)
            {
                foreach (PiperHost h in pool) if (h.Key == key && h.Alive) { Interlocked.Increment(ref h.Leases); return h; }
                pool.RemoveAll(delegate (PiperHost h) { if (!h.Alive && Volatile.Read(ref h.Leases) == 0) { h.Stop(); return true; } return false; });
                while (pool.Count >= MaxHosts)
                {
                    // Only a host nobody holds a lease on may be evicted; when all are in use the pool grows for a moment.
                    PiperHost oldest = null;
                    foreach (PiperHost h in pool) if (Volatile.Read(ref h.Leases) == 0 && (oldest == null || h.LastUsed < oldest.LastUsed)) oldest = h;
                    if (oldest == null) break;
                    oldest.Stop();
                    pool.Remove(oldest);
                }
                PiperHost created = new PiperHost(key, v, ls);
                created.Leases = 1;
                pool.Add(created);
                return created;
            }
        }

        static void Drop(PiperHost h)
        {
            lock (poolLock) { h.Stop(); pool.Remove(h); }
        }

        public static void StopAll()
        {
            lock (poolLock)
            {
                foreach (PiperHost h in pool) h.Stop();
                pool.Clear();
            }
        }
    }

    // Online Swiss German TTS (FHNW STT4SG: speecht5 fine-tune over Gradio API) with multi-dialect support and disk caching.
    internal static class Stt4sgEngine
    {
        public const string BaseUrl = "https://stt4sg.fhnw.ch/tts";

        public static readonly string[] Dialects = new string[]
        {
            "Aargau",
            "Basel",
            "Bern",
            "Graub\u00fcnden",
            "Luzern",
            "St. Gallen",
            "Valais",
            "Z\u00fcrich"
        };

        public static readonly Dictionary<string, string> DialectLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Aargau", "Aargau (Aargauerduetsch)" },
            { "Basel", "Basel (Baseldytsch)" },
            { "Bern", "Bern (Baernduetsch)" },
            { "Graub\u00fcnden", "Graubuenden (Buendnerduetsch)" },
            { "Luzern", "Luzern (Lozaernerduetsch)" },
            { "St. Gallen", "St. Gallen (Ostschwiizerisch)" },
            { "Valais", "Valais (Wallisertiitsch)" },
            { "Z\u00fcrich", "Zuerich (Zueriduetsch)" }
        };

        static readonly object cacheLock = new object();
        static readonly Dictionary<string, string> textCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static bool textCacheLoaded;
        static bool textCacheLoadFailed;
        static string detectedNewLine = "\r\n";
        static string detectedIndent = "  ";
        static string detectedColon = ": ";

        static void DetectFormatting(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            if (json.Contains("\r\n")) detectedNewLine = "\r\n";
            else if (json.Contains("\n")) detectedNewLine = "\n";

            int startOfLine = -1;
            for (int i = 0; i < json.Length; i++)
            {
                if (json[i] == '\n') startOfLine = i + 1;
                else if (json[i] == '"' && startOfLine >= 0)
                {
                    string ws = json.Substring(startOfLine, i - startOfLine);
                    if (ws.Length > 0 && ws.Trim().Length == 0)
                    {
                        detectedIndent = ws;
                        break;
                    }
                }
            }

            int colonIndex = json.IndexOf(':');
            if (colonIndex >= 0 && colonIndex + 1 < json.Length && json[colonIndex + 1] == ' ')
                detectedColon = ": ";
        }

        public static void ClearCache()
        {
            lock (cacheLock)
            {
                textCache.Clear();
                textCacheLoaded = false;
                textCacheLoadFailed = false;
                detectedNewLine = "\r\n";
                detectedIndent = "  ";
                detectedColon = ": ";
            }
        }

        public static string CacheDir
        {
            get { return Path.Combine(Path.Combine(Ctx.BaseDir, "audio"), "cache", "stt4sg"); }
        }

        static string TranslationsFile
        {
            get { return Path.Combine(CacheDir, "translations.json"); }
        }

        static void EnsureCacheLoaded()
        {
            lock (cacheLock)
            {
                if (textCacheLoaded) return;
                textCacheLoaded = true;
                textCacheLoadFailed = false;
                try
                {
                    if (File.Exists(TranslationsFile))
                    {
                        string json = File.ReadAllText(TranslationsFile, Encoding.UTF8);
                        DetectFormatting(json);
                        JavaScriptSerializer js = new JavaScriptSerializer();
                        Dictionary<string, object> dict = js.DeserializeObject(json) as Dictionary<string, object>;
                        if (dict != null)
                        {
                            foreach (KeyValuePair<string, object> kv in dict)
                            {
                                if (kv.Value != null) textCache[kv.Key] = Convert.ToString(kv.Value);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    textCacheLoadFailed = true;
                    ReportedFailure.Report(ex, () => Ctx.Log("[WARN] STT4SG load text cache: " + ex.Message));
                }
            }
        }

        internal static void SaveTextCache()
        {
            lock (cacheLock)
            {
                try
                {
                    Directory.CreateDirectory(CacheDir);
                    StringBuilder sb = new StringBuilder();
                    sb.Append('{');
                    if (textCache.Count > 0)
                    {
                        sb.Append(detectedNewLine);
                        JavaScriptSerializer js = new JavaScriptSerializer();
                        bool first = true;
                        foreach (KeyValuePair<string, string> kv in textCache)
                        {
                            if (!first)
                            {
                                sb.Append(',');
                                sb.Append(detectedNewLine);
                            }
                            first = false;
                            sb.Append(detectedIndent);
                            sb.Append(js.Serialize(kv.Key));
                            sb.Append(detectedColon);
                            sb.Append(js.Serialize(kv.Value));
                        }
                        sb.Append(detectedNewLine);
                    }
                    sb.Append('}');
                    sb.Append(detectedNewLine);
                    File.WriteAllText(TranslationsFile, sb.ToString(), Encoding.UTF8);
                }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] STT4SG save text cache: " + ex.Message)); }
            }
        }

        static string Hash(string val)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] b = md5.ComputeHash(Encoding.UTF8.GetBytes(val));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        static string SafeDialect(string dialect)
        {
            if (string.IsNullOrEmpty(dialect)) return "Bern";
            foreach (string d in Dialects)
            {
                if (string.Equals(d, dialect, StringComparison.OrdinalIgnoreCase)) return d;
            }
            return dialect;
        }

        public static string Translate(string germanText, string dialect)
        {
            if (string.IsNullOrEmpty(germanText)) return "";
            EnsureCacheLoaded();
            dialect = SafeDialect(dialect);
            string cacheKey = dialect + "|" + germanText.Trim();
            lock (cacheLock)
            {
                string cached;
                if (textCache.TryGetValue(cacheKey, out cached) && !string.IsNullOrEmpty(cached)) return cached;
            }

            try
            {
                string sse = CallEndpoint("translate_interface", new object[] { germanText, dialect }, 15000);
                JavaScriptSerializer js = new JavaScriptSerializer();
                object[] res = js.DeserializeObject(sse) as object[];
                if (res != null && res.Length > 0 && res[0] != null)
                {
                    string translated = Convert.ToString(res[0]).Trim();
                    if (translated.Length > 0)
                    {
                        lock (cacheLock)
                        {
                            textCache[cacheKey] = translated;
                            SaveTextCache();
                        }
                        return translated;
                    }
                }
            }
            catch (Exception ex)
            {
                ReportedFailure.Report(ex, () => Ctx.Log("[WARN] STT4SG translate (" + dialect + "): " + ex.Message));
            }
            return germanText;
        }

        public static byte[] Synthesize(string swissGermanText, string dialect)
        {
            if (string.IsNullOrEmpty(swissGermanText)) return new byte[0];
            dialect = SafeDialect(dialect);
            string sse = CallEndpoint("speech_interface", new object[] { swissGermanText, dialect }, 30000);
            JavaScriptSerializer js = new JavaScriptSerializer();
            object[] res = js.DeserializeObject(sse) as object[];
            if (res == null || res.Length == 0 || res[0] == null) throw new InvalidOperationException("STT4SG returned invalid audio payload");

            Dictionary<string, object> fileObj = res[0] as Dictionary<string, object>;
            if (fileObj == null) throw new InvalidOperationException("STT4SG returned invalid file object");
            string url = Convert.ToString(fileObj["url"]);
            if (string.IsNullOrEmpty(url))
            {
                string path = Convert.ToString(fileObj["path"]);
                if (!string.IsNullOrEmpty(path)) url = BaseUrl + "/file=" + path;
            }
            if (string.IsNullOrEmpty(url)) throw new InvalidOperationException("STT4SG audio URL not found");

            return DownloadWav(url);
        }

        public static int PruneOrphanedAudioFiles()
        {
            lock (cacheLock)
            {
                if (!Directory.Exists(CacheDir)) return 0;
                ClearCache();
                EnsureCacheLoaded();
                if (textCacheLoadFailed || !File.Exists(TranslationsFile)) return 0;

                HashSet<string> validFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> kv in textCache)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    int pipe = kv.Key.IndexOf('|');
                    if (pipe <= 0 || pipe >= kv.Key.Length - 1) continue;
                    string dialect = SafeDialect(kv.Key.Substring(0, pipe));
                    string norm = kv.Key.Substring(pipe + 1);
                    string chText = kv.Value;
                    string hash = Hash(dialect + "|" + norm + "|" + chText);
                    string expectedPath = Path.GetFullPath(Path.Combine(Path.Combine(CacheDir, dialect), hash + ".wav"));
                    validFiles.Add(expectedPath);
                }

                int pruned = 0;
                try
                {
                    foreach (string dialectDir in Directory.GetDirectories(CacheDir))
                    {
                        foreach (string wav in Directory.GetFiles(dialectDir, "*.wav"))
                        {
                            string fullWav = Path.GetFullPath(wav);
                            if (!validFiles.Contains(fullWav))
                            {
                                try
                                {
                                    File.Delete(wav);
                                    pruned++;
                                }
                                catch (Exception) { }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ReportedFailure.Report(ex, () => Ctx.Log("[WARN] STT4SG prune cache: " + ex.Message));
                }

                if (pruned > 0)
                {
                    Ctx.Log("[CACHE] Pruned " + pruned + " orphaned STT4SG audio file(s)");
                }
                return pruned;
            }
        }

        public static byte[] Render(VoiceInfo v, double speed, string text)
        {
            if (string.IsNullOrEmpty(text)) return new byte[0];
            string dialect = "Bern";
            if (v != null && !string.IsNullOrEmpty(v.Id) && v.Id.StartsWith("stt4sg:", StringComparison.OrdinalIgnoreCase))
            {
                dialect = v.Id.Substring(7);
            }
            dialect = SafeDialect(dialect);

            string norm = text.Trim();
            // Translate first (using memory/disk cache, or Gradio API on miss)
            string chText = Translate(norm, dialect);
            string hash = Hash(dialect + "|" + norm + "|" + chText);
            string dDir = Path.Combine(CacheDir, dialect);
            string wavFile = Path.Combine(dDir, hash + ".wav");

            if (File.Exists(wavFile))
            {
                try
                {
                    byte[] cached = File.ReadAllBytes(wavFile);
                    if (cached.Length > 44) return cached;
                }
                catch (Exception) { }
            }

            // Generate speech audio
            byte[] wav = Synthesize(chText, dialect);
            if (wav != null && wav.Length > 44)
            {
                try
                {
                    Directory.CreateDirectory(dDir);
                    File.WriteAllBytes(wavFile, wav);
                }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] STT4SG write cache: " + ex.Message)); }
                return wav;
            }

            throw new InvalidOperationException("STT4SG audio synthesis failed (empty response)");
        }

        static HttpWebRequest CreateReq(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "HPGMissionCompanion/0.2";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            return req;
        }

        static string CallEndpoint(string endpoint, object[] args, int timeoutMs)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            string jsonBody = js.Serialize(new Dictionary<string, object> { { "data", args } });
            byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);

            string postUrl = BaseUrl + "/call/" + endpoint;
            HttpWebRequest postReq = CreateReq(postUrl, timeoutMs);
            postReq.Method = "POST";
            postReq.ContentType = "application/json";
            postReq.ContentLength = bodyBytes.Length;

            using (Stream reqStream = postReq.GetRequestStream())
            {
                reqStream.Write(bodyBytes, 0, bodyBytes.Length);
            }

            string eventId;
            using (WebResponse resp = postReq.GetResponse())
            using (StreamReader r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string respJson = r.ReadToEnd();
                Dictionary<string, object> parsed = js.DeserializeObject(respJson) as Dictionary<string, object>;
                if (parsed == null || !parsed.ContainsKey("event_id")) throw new InvalidOperationException("STT4SG event_id missing in response: " + respJson);
                eventId = Convert.ToString(parsed["event_id"]);
            }

            string sseUrl = BaseUrl + "/call/" + endpoint + "/" + eventId;
            HttpWebRequest sseReq = CreateReq(sseUrl, timeoutMs);
            sseReq.Method = "GET";
            sseReq.Accept = "text/event-stream";

            using (WebResponse sseResp = sseReq.GetResponse())
            using (Stream sseStream = sseResp.GetResponseStream())
            using (StreamReader r = new StreamReader(sseStream, Encoding.UTF8))
            {
                string line;
                string lastEvent = "";
                while ((line = r.ReadLine()) != null)
                {
                    if (line.StartsWith("event:"))
                    {
                        lastEvent = line.Substring(6).Trim();
                    }
                    else if (line.StartsWith("data:"))
                    {
                        string data = line.Substring(5).Trim();
                        if (lastEvent == "complete" || lastEvent == "process_completed")
                        {
                            return data;
                        }
                        else if (lastEvent == "error")
                        {
                            throw new InvalidOperationException("STT4SG reported error: " + data);
                        }
                    }
                }
            }

            throw new InvalidOperationException("STT4SG stream completed without result data");
        }

        static byte[] DownloadWav(string url)
        {
            HttpWebRequest req = CreateReq(url, 30000);
            using (WebResponse resp = req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }
    }

    internal static class Synth
    {
        static readonly Dictionary<string, byte[]> cache = new Dictionary<string, byte[]>();
        static readonly Queue<string> order = new Queue<string>();
        static long cacheBytes;

        // How the engines say a few words (user request of 2026-10-18: "SAR" was said as the word "sar"): the letters are spelled, whatever the language of the voice.
        static readonly Regex SpellSar = new Regex(@"\bSAR\b", RegexOptions.Compiled);

        public static string Pronounce(string text)
        {
            return string.IsNullOrEmpty(text) ? text : SpellSar.Replace(text, "S A R");
        }

        public static byte[] Render(VoiceInfo v, double speed, string text)
        {
            text = Pronounce(text);
            string key = v.Id + "|" + speed.ToString("0.00", CultureInfo.InvariantCulture) + "|" + text;
            lock (cache) { byte[] hit; if (cache.TryGetValue(key, out hit)) return hit; }
            byte[] wav;
            if (v.Engine == "piper")
            {
                string renderText = text;
                string dialect = VoiceLibrary.SwissDialectFromKey(v.Id);
                if (dialect != null)
                {
                    renderText = Stt4sgEngine.Translate(text, dialect);
                    if (!string.Equals(renderText, text, StringComparison.Ordinal))
                    {
                        Ctx.Log("[VOICE] Swiss-German (" + dialect + "): " + renderText);
                    }
                }
                wav = PiperEngine.Render(v, speed, renderText);
            }
            else if (v.Engine == "stt4sg") wav = Stt4sgEngine.Render(v, speed, text);
            else wav = WinRt.Render(v.WinId, speed, text);
            lock (cache)
            {
                if (!cache.ContainsKey(key))
                {
                    cache[key] = wav; order.Enqueue(key); cacheBytes += wav.Length;
                    while (cacheBytes > 48 * 1024 * 1024 && order.Count > 0)
                    {
                        string old = order.Dequeue();
                        byte[] b;
                        if (cache.TryGetValue(old, out b)) { cacheBytes -= b.Length; cache.Remove(old); }
                    }
                }
            }
            return wav;
        }

        public static void ClearCache()
        {
            lock (cache)
            {
                cache.Clear();
                order.Clear();
                cacheBytes = 0;
            }
        }

        public static int PurgeCache(out long bytesFreed)
        {
            bytesFreed = 0;
            int files = 0;
            string cacheDir = Path.Combine(Path.Combine(Ctx.BaseDir, "audio"), "cache");
            if (Directory.Exists(cacheDir))
            {
                try
                {
                    foreach (string f in Directory.GetFiles(cacheDir, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            FileInfo fi = new FileInfo(f);
                            bytesFreed += fi.Length;
                            files++;
                        }
                        catch (Exception) { }
                    }
                    Directory.Delete(cacheDir, true);
                }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] Purge cache: " + ex.Message)); }
            }
            Stt4sgEngine.ClearCache();
            ClearCache();
            return files;
        }

        public static int PruneOrphanedCache()
        {
            return Stt4sgEngine.PruneOrphanedAudioFiles();
        }
    }

    // Speech and wav playback. Four lanes (radio, crew, checklist, fx) speak together, each one a line at a time; what waits is ordered by priority, and a line that
    // waited too long or was replaced by a later message of its subject is dropped (Sched.cs decides, docs/architecture/VOICEPACKS.md "Queue"). Interrupt cancels the
    // lane of the line (a checklist line: the checklist lane; any other line: every lane but the checklist) and the line that speaks there; CancelAll cancels everything.
    internal sealed class Player
    {
        sealed class Item { public bool IsFile; public int NoiseMs; public string Value; public List<Segment> Segs; public bool Test; public VoiceInfo PreviewVoice; public int Vol = 100; public SchedItem S; }

        readonly SchedCore core = new SchedCore();
        readonly int[] generation = new int[Lanes.Count];
        readonly Playing[] current = new Playing[Lanes.Count];
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Func<double> time;
        readonly Func<Plan, string, byte[]> render;
        readonly Action<int, byte[]> output;

        double Now { get { return time != null ? time() : clock.Elapsed.TotalSeconds; } }

        // what plays now in a lane, to be stopped by an interrupt: the system player (default device only) or a playback on a chosen device
        sealed class Playing
        {
            public SoundPlayer Sp; public WaveOutPlayback Wo;
            public void Stop() { if (Sp != null) Sp.Stop(); if (Wo != null) Wo.Stop(); }
        }

        // the categories of the output (the advanced options of the Volume tab)
        enum Cat { Headset, External, Notify }

        static string DeviceFor(Cat c) { return c == Cat.External ? Ctx.Settings.AudioOut.ExternalDevice : Ctx.Settings.AudioOut.HeadsetDevice; }      // the notifications go to the headset
        static double LevelFor(Cat c) { AudioOutSettings a = Ctx.Settings.AudioOut; return (c == Cat.External ? a.ExternalLevel : c == Cat.Notify ? a.NotifyLevel : a.HeadsetLevel) / 100.0; }

        public Player() : this(null, null, null, true) { }

        // Deterministic host for the production queue/renderer path: no background workers or device.
        internal Player(Func<double> time, Func<Plan, string, byte[]> render, Action<int, byte[]> output)
            : this(time, render, output, false)
        {
            if (time == null || render == null || output == null) throw new ArgumentNullException("Deterministic player dependencies");
        }

        Player(Func<double> time, Func<Plan, string, byte[]> render, Action<int, byte[]> output, bool workers)
        {
            this.time = time; this.render = render; this.output = output;
            if (!workers) return;
            for (int l = 0; l < Lanes.Count; l++)
            {
                int lane = l;
                Thread worker = new Thread(delegate () { Run(lane); });
                worker.IsBackground = true;
                worker.Name = "player-" + Lanes.Names[l];
                worker.Start();
            }
        }

        public void EnqueueText(string text, bool interrupt) { EnqueueText(text, interrupt, 0, null, false); }

        // a test of the program itself (the Test buttons, Try a text): it does not depend on the simulator, so the volume of the mission and the
        // inside / outside level are not applied (as if L:VOLUME_CREW were 100): the program can be set up before the simulator and the mission run
        public void EnqueueTest(string text, VoiceInfo previewVoice = null) { EnqueueText(text, true, 0, null, true, previewVoice); }

        // maxAgeSeconds > 0: the item is dropped when its turn comes later than that (lines from the simulator variables must not arrive late)
        public void EnqueueText(string text, bool interrupt, int maxAgeSeconds) { EnqueueText(text, interrupt, maxAgeSeconds, null, false); }

        // hint: the pack message the text was made from (the bridge), for its priority and subject
        public void EnqueueText(string text, bool interrupt, int maxAgeSeconds, PackMessage hint) { EnqueueText(text, interrupt, maxAgeSeconds, hint, false); }

        void EnqueueText(string text, bool interrupt, int maxAgeSeconds, PackMessage hint, bool test, VoiceInfo previewVoice = null)
        {
            List<string> notes = new List<string>();
            string wavFile;
            text = Say.Process(text, notes, out wavFile);       // <say:KEY>, <pack:..>, <names:..>, <variety:..>, <plain>
            string key; PackMessage msg;
            Say.TakeLast(out key, out msg);
            if (hint != null) { msg = hint; key = hint.Key; }
            List<Segment> segs = TagParser.Parse(text, notes);
            foreach (string n in notes) Ctx.Log("[WARN] " + n);
            // Issue 114: the second half of the [TIP] line (the first one, written when the language was chosen, names the language and the pack): the actor and the voice that will speak it.
            if (!test && key != null && key.StartsWith("TIP.", StringComparison.Ordinal) && segs.Count > 0)
            {
                LangInfo tipInfo = LangInfo.ByCode(segs[0].Lang) ?? LangInfo.ByCode(Ctx.Settings.DefaultLanguage) ?? LangInfo.All[0];
                int tipActor = segs[0].Actor > 0 ? segs[0].Actor : 1;
                ActorSetting tipSetting = Ctx.Settings.Get(tipInfo.Code, tipActor);
                Ctx.Log("[TIP] key " + key + "; speaks as actor " + tipActor + " in " + tipInfo.Code + "; voice " + (tipSetting.Random ? "drawn from the random pool" : string.IsNullOrEmpty(tipSetting.Voice) ? "automatic of the language" : tipSetting.Voice));
            }
            if (!test) Say.ApplyDelivery(segs);              // the dispatcher: external radio call, or nothing with the radio off
            int lane = segs.Count > 0 ? SchedRules.LaneOf(segs[0]) : Lanes.Crew;
            if (interrupt) Interrupt(lane);
            SchedMeta meta = test ? new SchedMeta() : SchedRules.Classify(key, msg);
            if (wavFile != null)
            {
                int wavVol;
                wavFile = Say.SplitWav(wavFile, out wavVol);
                string path = Path.GetFullPath(Path.Combine(Ctx.AudioDir, wavFile.Replace("\\", "").Replace("..", "")));
                string located = AppSounds.Locate(path);
                if (located != null)
                {
                    Ctx.Log("[PLAY] " + wavFile + (wavVol < 100 ? " (level " + wavVol + ")" : ""));
                    Item f = new Item(); f.IsFile = true; f.Value = located; f.Vol = wavVol;
                    Submit(f, Lanes.Fx, 0, meta, key, maxAgeSeconds);
                }
                else Ctx.Log("[WARN] sound file " + wavFile + " is not in the audio folder");
            }
            if (segs.Count == 0) return;
            Item item = new Item();
            item.Segs = segs;
            item.Test = test;
            item.PreviewVoice = previewVoice;
            Submit(item, lane, segs[0].Actor, meta, key, maxAgeSeconds);
        }

        // a sound file of the audio folder by name (sound-only messages of a pack)
        public void PlayAudioFile(string spec, int maxAgeSeconds) { PlayAudioFile(spec, maxAgeSeconds, null); }

        public void PlayAudioFile(string spec, int maxAgeSeconds, PackMessage hint)
        {
            int vol;
            string name = Say.SplitWav(spec, out vol);
            string path = Path.GetFullPath(Path.Combine(Ctx.AudioDir, name.Replace("\\", "").Replace("..", "")));
            path = AppSounds.Locate(path);
            if (path == null) { Ctx.Log("[WARN] sound file " + name + " is not in the audio folder and not in the mission Sound folder"); return; }
            Ctx.Log("[PLAY] " + name + (vol < 100 ? " (level " + vol + ")" : ""));
            Item item = new Item();
            item.IsFile = true;
            item.Value = path;
            item.Vol = vol;
            Submit(item, Lanes.Fx, 0, SchedRules.Classify(hint != null ? hint.Key : "", hint), hint != null ? hint.Key : "", maxAgeSeconds);
        }

        public void EnqueueFile(string path, bool interrupt) { EnqueueFile(path, interrupt, 100); }

        // the Test button of the notifications: a sound file of the audio folder at the notification level, not at the volume of the mission
        public void PlayNotificationTest(string name)
        {
            string path = Path.GetFullPath(Path.Combine(Ctx.AudioDir, name));
            path = AppSounds.Locate(path);
            if (path == null) { Ctx.Log("[WARN] sound file " + name + " is not in the audio folder and not in the mission Sound folder"); return; }
            Ctx.Log("[PLAY] " + name + " (test)");
            Item item = new Item();
            item.IsFile = true;
            item.Value = path;
            item.Test = true;
            Submit(item, Lanes.Fx, 0, new SchedMeta(), "", 0);
        }

        public void EnqueueFile(string path, bool interrupt, int vol)
        {
            if (interrupt) Interrupt(Lanes.Fx);
            Item item = new Item();
            item.IsFile = true;
            item.Value = path;
            item.Vol = vol;
            SchedMeta meta = new SchedMeta(); meta.Prio = 3;
            Submit(item, Lanes.Fx, 0, meta, "", 0);
        }

        // puts a line in its lane: the lines it replaces or pushes out are dropped, and a time critical line cuts the small talk that is speaking in its lane
        void Submit(Item item, int lane, int actor, SchedMeta meta, string key, int callerMaxAge)
        {
            SchedItem s = new SchedItem();
            s.Lane = lane; s.Actor = actor; s.Key = key ?? ""; s.Prio = meta.Prio; s.Topic = meta.Topic; s.Rank = meta.Rank;
            s.MaxAge = SchedRules.EffectiveAge(meta.Age, callerMaxAge);
            if (item.Test) { s.Prio = 3; s.MaxAge = 0; s.Topic = ""; }
            s.Tag = item; item.S = s;
            List<SchedDrop> dropped = new List<SchedDrop>();
            lock (core.Lock)
            {
                core.Overlap = Ctx.Settings == null || Ctx.Settings.OverlapMode != 0; core.Turns = Ctx.Settings == null || Ctx.Settings.OverlapMode == 1;
                s.Born = Now;
                SchedItem cut = core.Add(s, dropped);
                if (cut != null) StopLane(cut.Lane);
                Monitor.PulseAll(core.Lock);
            }
            LogDrops(dropped);
        }

        // the caller holds core.Lock
        void StopLane(int lane)
        {
            generation[lane]++;
            if (current[lane] != null)
            {
                try { current[lane].Stop(); } catch (Exception) { }
            }
        }

        // an interrupt of a line of this lane: the checklist lane only for a checklist line, every other lane for any other line
        void Interrupt(int lane)
        {
            List<SchedDrop> dropped = new List<SchedDrop>();
            lock (core.Lock)
            {
                for (int l = 0; l < Lanes.Count; l++)
                {
                    if (lane == Lanes.Checklist ? l != Lanes.Checklist : l == Lanes.Checklist) continue;
                    core.Clear(l, dropped, "interrupted");
                    StopLane(l);
                }
                Monitor.PulseAll(core.Lock);
            }
            LogDrops(dropped);
        }

        public void CancelAll()
        {
            List<SchedDrop> dropped = new List<SchedDrop>();
            lock (core.Lock)
            {
                core.Clear(-1, dropped, "cancelled");
                for (int l = 0; l < Lanes.Count; l++) StopLane(l);
                Monitor.PulseAll(core.Lock);
            }
            LogDrops(dropped);
        }

        static void LogDrops(List<SchedDrop> dropped)
        {
            foreach (SchedDrop d in dropped)
            {
                if (d.Why == "interrupted" || d.Why == "cancelled") continue;      // asked for by the mission: not worth a line of the log
                Ctx.Log("[DROP] " + d.Item.Name + " (lane " + Lanes.Names[d.Item.Lane] + ", priority " + d.Item.Prio + "): " + d.Why);
            }
        }

        bool Stale(int lane, int gen) { return Thread.VolatileRead(ref generation[lane]) != gen; }

        // nothing waits and nothing is speaking (the self test waits for this)
        public bool Idle()
        {
            lock (core.Lock)
            {
                if (core.PendingCount() > 0) return false;
                for (int l = 0; l < Lanes.Count; l++) if (core.Playing[l] != null) return false;
                return true;
            }
        }

        void Run(int lane)
        {
            while (true) ProcessNext(lane, true);
        }

        internal bool ProcessNext(int lane) { return ProcessNext(lane, false); }

        bool ProcessNext(int lane, bool wait)
        {
            if (lane < 0 || lane >= Lanes.Count) throw new ArgumentOutOfRangeException("lane");
            SchedItem s;
            int gen = 0;
            List<SchedDrop> dropped = new List<SchedDrop>();
            lock (core.Lock)
            {
                core.Overlap = Ctx.Settings == null || Ctx.Settings.OverlapMode != 0; core.Turns = Ctx.Settings == null || Ctx.Settings.OverlapMode == 1;
                s = core.Next(lane, Now, dropped);
                if (s != null) gen = generation[lane];
                else if (wait && dropped.Count == 0) Monitor.Wait(core.Lock, 250); // production worker only; deterministic host never blocks
            }
            LogDrops(dropped);
            if (s == null) return false;
            Item item = (Item)s.Tag;
            try
            {
                if (!Stale(lane, gen))
                {
                    if (item.NoiseMs > 0) PlayIcsNoise(item, lane, gen);
                    else if (item.IsFile) PlayFile(item, lane, gen);
                    else
                    {
                        foreach (Segment seg in item.Segs)
                        {
                            if (Stale(lane, gen)) break;
                            Speak(item, seg, lane, gen);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ReportedFailure.Report(ex, () => Ctx.Log("[ERROR] " + ex.Message));
            }
            finally
            {
                lock (core.Lock)
                {
                    core.Finished(lane);
                    Monitor.PulseAll(core.Lock);
                }
            }
            return true;
        }

        void Speak(Item item, Segment seg, int lane, int gen)
        {
            Plan p = Resolver.Resolve(seg, Ctx.Settings, Ctx.Voices, item.PreviewVoice);
            if (p.Voice == null) { Ctx.Log(seg.Lang != null ? "[SKIP] no " + p.Lang + " voice installed for the tagged text, not spoken (" + p.Note.Trim() + "): " + seg.Text : "[ERROR] no voice available"); return; }
            double level = item.Test ? p.Volume : p.Volume * Mixer.MissionFactor(p.Actor) * Mixer.SpatialFactor(p.Radio, Say.SpeakerInside(p.Actor));
            if (p.Far) level *= RadioRules.FarVolume;
            Cat cat = p.Radio ? Cat.Headset : Cat.External;       // intercom, radio and external radio calls are heard in the headset, a voice in the air is not
            level *= LevelFor(cat);
            string where = " [lane " + Lanes.Names[lane] + ", priority " + item.S.Prio + (item.S.Key.Length > 0 ? ", " + item.S.Key : "") + ", waited " + Math.Max(0, Now - item.S.Born).ToString("0.0", CultureInfo.InvariantCulture) + " s]";
            Ctx.Log("[VOICE] actor " + p.Actor + ", " + p.Lang + ", " + p.Voice.Display + ", speed " + p.Speed.ToString("0.0#", CultureInfo.InvariantCulture) + ", vol " + level.ToString("0.#", CultureInfo.InvariantCulture) + (item.Test ? " (test: the volume of the mission is not applied)" : "") + (p.Radio ? (p.Fx == "ics" ? ", intercom" : (p.Fx == "ext" ? ", external radio" : ", radio")) + (p.Beep != null ? " (" + p.Beep + ")" : "") : "") + (p.Far ? ", far (30 to 100 m)" : "") + (p.Note.Length > 0 ? " (" + p.Note.Trim() + ")" : "") + where + ": " + seg.Text);
            DateTime t0 = DateTime.UtcNow;
            byte[] wav = render != null ? render(p, seg.Text) : Synth.Render(p.Voice, p.Speed, seg.Text);
            Ctx.Log("[RENDER] " + (int)(DateTime.UtcNow - t0).TotalMilliseconds + " ms, " + (wav.Length / 1024) + " KB");
            if (Stale(lane, gen)) return;
            if (seg.PauseBefore > 0)
            {
                // [pause:N]: N seconds of silence after the previous part; the time the voice needed to render already counts
                int wait = (int)(seg.PauseBefore * 1000) - (int)(DateTime.UtcNow - t0).TotalMilliseconds;
                while (wait > 0 && !Stale(lane, gen)) { int step = Math.Min(wait, 100); Thread.Sleep(step); wait -= step; }
                if (Stale(lane, gen)) return;
            }
            RadioSettings rs = FxSettings(p);
            byte[] fx = AudioFx.Apply(wav, level, Ctx.Settings.MasterVolume, p.Radio, rs);
            PlayBytes(lane, gen, fx, null, cat);
        }

        // the radio effect of a line: the intercom has the hiss of the user and a click; a radio call the radio hiss and the beep of the user (or the one of
        // the tag); an external radio call uses its independent configured effect options (Double beep is only the default)
        static RadioSettings FxSettings(Plan p)
        {
            RadioSettings b = Ctx.Settings.Radio;
            RadioSettings rs = new RadioSettings();
            rs.NoiseLevel = b.NoiseLevel; rs.RadioNoiseLevel = b.RadioNoiseLevel; rs.ExtRadioNoiseLevel = b.ExtRadioNoiseLevel; rs.BeepLevel = b.BeepLevel; rs.Tail = b.Tail; rs.Quality = b.Quality; rs.Beep = b.Beep;
            if (p.Fx == "ics") { rs.Beep = RadioRules.IcsBeep; rs.Tail = false; }
            else if (p.Fx == "ext")
            {
                // the external radio uses its own options (it never took the beep of a message tag)
                rs.Beep = b.ExtBeep; rs.BeepLevel = b.ExtBeepLevel; rs.Tail = b.ExtTail; rs.Quality = b.ExtQuality; rs.NoiseLevel = b.ExtRadioNoiseLevel;
            }
            else
            {
                rs.NoiseLevel = b.RadioNoiseLevel;
                if (p.Beep != null) rs.Beep = p.Beep;
            }
            // wind and rotor noise (user, 2026-11-21): intercom and crew radio only, never the external radio
            rs.AmbientOn = b.AmbientOn; rs.AmbientLevel = b.AmbientLevel;
            if (p.Radio && p.Fx != "ext" && b.AmbientOn && b.AmbientLevel > 0)
                rs.AmbientAmp = AmbientRules.Exposure(Say.AmbientNow(), p.Fx == "ics") * b.AmbientLevel / 50.0;  // 50 = the realistic level (user 2026-11-21), 100 = double
            // the test button "intercom + wind": the wind at the full exposure of an open door, at the level chosen (25 when the option is off), so it can be heard without the simulator
            if (p.Radio && p.Wind && p.Fx == "ics") rs.AmbientAmp = (b.AmbientOn && b.AmbientLevel > 0 ? b.AmbientLevel : 25) / 50.0;
            return rs;
        }

        // the noise of the intercom keyed by a badly set VOX (issue 168): the intercom hiss and the wind of the flight for ms milliseconds, no voice, no beep and no
        // click at the release. It is heard on the intercom only; the radio chain adds about 0.26 s of lead-in and tail, taken out of the length asked
        public void PlayIcsNoise(int ms)
        {
            if (ms <= 0) return;
            Item item = new Item();
            item.NoiseMs = Math.Max(100, Math.Min(10000, ms));
            SchedMeta meta = new SchedMeta(); meta.Prio = 3;
            Submit(item, Lanes.Fx, 0, meta, "", 5);
        }

        void PlayIcsNoise(Item item, int lane, int gen)
        {
            Plan p = new Plan { Radio = true, Fx = "ics", Actor = 1, Volume = 100, Note = "" };
            RadioSettings rs = FxSettings(p);
            rs.Beep = "None"; rs.Tail = false;
            byte[] fx = AudioFx.Apply(AudioFx.SilentWav(Math.Max(100, item.NoiseMs - 260)), LevelFor(Cat.Headset) * 100.0, Ctx.Settings.MasterVolume, true, rs);
            PlayBytes(lane, gen, fx, null, Cat.Headset);
        }

        // a wav file of the audio folder, at the master volume (PCM 16 bit); any other format plays as it is
        void PlayFile(Item item, int lane, int gen)
        {
            byte[] fx = null;
            double level = item.Vol * (item.Test ? 1.0 : Mixer.CrewFactor()) * LevelFor(Cat.Notify) * NewDispatchAlerts.Gain(item.Value);
            try { fx = SyntheticNotificationAudio.Render(File.ReadAllBytes(item.Value), level, Ctx.Settings.MasterVolume); }
            catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] Notification skipped: cannot apply notification volume: " + ex.Message)); return; }
            PlayBytes(lane, gen, fx, null, Cat.Notify);
        }

        void PlayBytes(int lane, int gen, byte[] bytes, string path, Cat cat)
        {
            if (Stale(lane, gen)) return;
            if (output != null) { output(lane, bytes); return; }
            using (PlaybackSpeechGate.Current.Begin()) PlayBytesCore(lane, gen, bytes, path, cat);
        }

        void PlayBytesCore(int lane, int gen, byte[] bytes, string path, Cat cat)
        {
            if (Ctx.Silent)
            {
                Ctx.Log("[SILENT] " + (path != null ? path : (bytes.Length + " bytes of speech")));
                return;
            }
            // a PCM wav goes to the device of its category (the Windows default device when none is chosen); any other format, or a device that does not open, plays on the default device
            if (bytes != null)
            {
                WaveOutPlayback wo = new WaveOutPlayback();
                Playing pw = new Playing(); pw.Wo = wo;
                lock (core.Lock) { current[lane] = pw; }
                if (Stale(lane, gen)) { lock (core.Lock) { current[lane] = null; } return; }
                bool played = false;
                try { played = wo.Play(bytes, WaveOutDevices.Resolve(DeviceFor(cat))); }
                catch (Exception ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] the output device failed (" + ex.Message + "): the Windows default device is used")); }
                finally { lock (core.Lock) { current[lane] = null; } }
                if (played) return;
                if (Stale(lane, gen)) return;
            }
            using (MemoryStream ms = bytes != null ? new MemoryStream(bytes) : null)
            {
                SoundPlayer player = bytes != null ? new SoundPlayer(ms) : new SoundPlayer(path);
                Playing ps = new Playing(); ps.Sp = player;
                lock (core.Lock) { current[lane] = ps; }
                if (Stale(lane, gen)) { lock (core.Lock) { current[lane] = null; } return; }
                try { player.PlaySync(); }
                finally { lock (core.Lock) { current[lane] = null; } player.Dispose(); }
            }
        }
    }
}
