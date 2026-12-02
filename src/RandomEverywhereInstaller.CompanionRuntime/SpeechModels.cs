using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace HPGMissionCompanion
{
    // The recognition models of the optional voice command engines: what can be installed, what is installed, install / repair / remove.
    // A download is checked against the SHA-256 of the catalog; nothing is kept when it differs. Whisper: one ggml file; Vosk: one small model per language.
    internal static class SpeechModels
    {
        internal sealed class Entry
        {
            public string Id, Engine, Language, Name, Url, File, Sha256;
            public long Size;
        }

        const string WhisperBase = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";
        const string VoskBase = "https://alphacephei.com/vosk/models/";

        static Entry W(string id, string name, string file, long size, string sha) { return new Entry { Id = id, Engine = "whisper", Language = "", Name = name, Url = WhisperBase + file, File = file, Size = size, Sha256 = sha }; }
        static Entry V(string language, string model, long size, string sha) { return new Entry { Id = "vosk-" + language.ToLowerInvariant(), Engine = "vosk", Language = language, Name = model, Url = VoskBase + model + ".zip", File = model, Size = size, Sha256 = sha }; }

        internal static readonly Entry[] Catalog =
        {
            W("whisper-tiny", "Whisper tiny", "ggml-tiny-q5_1.bin", 32152673, "818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7"),
            W("whisper-base", "Whisper base", "ggml-base-q5_1.bin", 59707625, "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898"),
            V("EN", "vosk-model-small-en-us-0.15", 41205931, "30f26242c4eb449f948e42cb302dd7a686cb29a3423a8367f99ff41780942498"),
            V("IT", "vosk-model-small-it-0.22", 49665141, "9ec65e75861d1c6c2e457cccd932705340dcdf233f5b239f00733b4de0bf3267"),
            V("DE", "vosk-model-small-de-0.15", 46499967, "b7e53c90b1f0a38456f4cd62b366ecd58803cd97cd42b06438e2c131713d5e43"),
            V("FR", "vosk-model-small-fr-0.22", 42233323, "cabf6180e177eb9b3a9a9d43a437bd5e549f3a7d09525e5d69a3fed787be12ad"),
            V("ES", "vosk-model-small-es-0.42", 39817833, "09b239888f633ef2f0b4e09736e3d9936acfd810bc65d53fad45261762c6511f")
        };

        internal static Entry Find(string id) { return Catalog.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase)); }

        static string Root { get { return Path.Combine(Ctx.BaseDir, "speech-models"); } }
        internal static string TargetOf(Entry entry) { return Path.Combine(Root, entry.Engine, entry.File); }

        internal static bool IsInstalled(Entry entry)
        {
            try
            {
                var target = TargetOf(entry);
                if (entry.Engine == "whisper") return File.Exists(target) && new FileInfo(target).Length == entry.Size;
                return Directory.Exists(Path.Combine(target, "am"));
            }
            catch (Exception) { return false; }
        }

        internal static object Status()
        {
            return Catalog.Select(entry => new { entry.Id, entry.Engine, entry.Language, entry.Name, entry.Size, Installed = IsInstalled(entry) }).ToArray();
        }

        // Installs or repairs: downloads again and replaces what was there. The progress goes to the host as the other downloads do.
        internal static void Install(Entry entry, Action<long, long> progress)
        {
            Release(entry);
            var target = TargetOf(entry);
            var folder = Path.GetDirectoryName(target);
            Directory.CreateDirectory(folder);
            if (entry.Engine == "whisper")
            {
                Net.Download(entry.Url, target, progress, null, entry.Size, entry.Sha256);
                return;
            }
            var zip = target + ".zip";
            try
            {
                Net.Download(entry.Url, zip, progress, null, entry.Size, entry.Sha256);
                var staging = target + ".extract-" + Guid.NewGuid().ToString("N");
                try
                {
                    Extract(zip, staging);
                    var inner = Path.Combine(staging, entry.File);
                    var source = Directory.Exists(Path.Combine(inner, "am")) ? inner : staging;
                    if (!Directory.Exists(Path.Combine(source, "am"))) throw new InvalidDataException("The downloaded Vosk model is not complete.");
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.Move(source, target);
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            }
            finally { if (File.Exists(zip)) File.Delete(zip); }
        }

        // Extracts without ever writing outside the staging folder.
        static void Extract(string zip, string staging)
        {
            var root = Path.GetFullPath(staging).TrimEnd('\\') + "\\";
            Directory.CreateDirectory(staging);
            long total = 0;
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var item in archive.Entries)
                {
                    var path = Path.GetFullPath(Path.Combine(staging, item.FullName));
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The model archive holds a path outside its folder.");
                    if (item.FullName.EndsWith("/") || item.FullName.EndsWith("\\")) { Directory.CreateDirectory(path); continue; }
                    total += item.Length;
                    if (total > 1024L * 1024 * 1024) throw new InvalidDataException("The model archive is larger than expected.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    item.ExtractToFile(path, true);
                }
        }

        internal static void Remove(Entry entry)
        {
            Release(entry);
            var target = TargetOf(entry);
            if (entry.Engine == "whisper") { if (File.Exists(target)) File.Delete(target); }
            else if (Directory.Exists(target)) Directory.Delete(target, true);
        }

        // The engine lets go of the model, and the voice commands that use it stop (the host starts them again with what is left).
        static void Release(Entry entry)
        {
            if (SpeechController.Active && SpeechController.EngineInUse == entry.Engine) SpeechController.Stop();
            if (entry.Engine == "whisper") WhisperRecognizer.Forget(TargetOf(entry)); else VoskSpeechInput.Forget();
        }
    }
}
