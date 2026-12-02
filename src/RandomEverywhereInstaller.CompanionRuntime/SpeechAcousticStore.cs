using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RandomEverywhereInstaller.Speech;

namespace HPGMissionCompanion
{
    // Owned example sets are published by the existing atomic profile manifest. No arbitrary paths from JSON are followed.
    internal static class SpeechAcousticStore
    {
        internal sealed class Draft { internal string Action; internal byte[] Pcm; }
        internal sealed class Entry { public string Action, File, PcmHash, FeatureHash; }
        const string Owner = "RECompanionAcousticExamples-v1";
        internal const long MaxManagedBytes = 128L * 1024 * 1024;
        internal const long MaxBytes = 64L * 1024 * 1024;
        static string Root { get { return Path.Combine(Path.GetDirectoryName(SpeechCalibration.PathProvider()), "speech-acoustic-examples"); } }
        static void NoLink(string path)
        {
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked acoustic example paths are not supported.");
        }
        static string Folder(string id)
        {
            if (id == null || !Regex.IsMatch(id, "\\A[a-f0-9]{32}\\z")) throw new InvalidDataException("Invalid acoustic example set.");
            NoLink(Root); var folder = Path.Combine(Root, id); NoLink(folder); return folder;
        }
        internal static void Publish(SpeechCalibration.Profile profile, Action commit)
        {
            if (!profile.Acoustic) { commit(); return; }
            if (profile.DraftExamples == null || profile.AcousticModel == null || profile.DraftExamples.Count != profile.AcousticModel.Templates.Length)
                throw new InvalidOperationException("The three acoustic examples per command are not ready.");
            var previous = ReadPrevious();
            long managedBytes = 0; int ownedSets = 0;
            foreach (var owned in OwnedSets())
            {
                ownedSets++;
                foreach (var file in Directory.EnumerateFiles(owned).Take(500)) { NoLink(file); managedBytes += new FileInfo(file).Length; }
            }
            long required = profile.DraftExamples.Sum(d => (long)d.Pcm.Length + 44) + profile.AcousticModel.PayloadBytes + 4096;
            if (ownedSets >= 8 || managedBytes + required > MaxManagedBytes) throw new InvalidDataException("Managed acoustic storage budget exceeded; remove unused examples first.");
            string id = Guid.NewGuid().ToString("N"); var folder = Folder(id); Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, ".owner"), Owner, new UTF8Encoding(false));
            var entries = new List<Entry>(); long total = 0; bool published = false;
            try
            {
                for (int n = 0; n < profile.DraftExamples.Count; n++)
                {
                    var draft = profile.DraftExamples[n]; var template = profile.AcousticModel.Templates[n]; string name = n.ToString("D3");
                    total += draft.Pcm.Length + 44 + template.Frames.Length * SpeechMfccDtw.Coefficients * 4 + 12;
                    if (total > MaxBytes || n >= SpeechMfccDtw.MaxTemplates) throw new InvalidDataException("Acoustic example storage budget exceeded.");
                    var entry = new Entry { Action = draft.Action, File = name, PcmHash = SpeechCalibration.Hash(draft.Pcm) }; entries.Add(entry);
                    var wav = Path.Combine(folder, name + ".wav"); var feature = Path.Combine(folder, name + ".mfcc");
                    using (var writer = new BinaryWriter(File.Create(wav)))
                    {
                        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(draft.Pcm.Length + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
                        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(draft.Pcm.Length); writer.Write(draft.Pcm);
                    }
                    using (var writer = new BinaryWriter(File.Create(feature)))
                    {
                        writer.Write(0x3143464d); writer.Write(template.Frames.Length); writer.Write(SpeechMfccDtw.Coefficients);
                        foreach (var row in template.Frames) foreach (var value in row) writer.Write(value);
                    }
                    entry.FeatureHash = SpeechCalibration.Hash(File.ReadAllBytes(feature));
                }
                profile.ExampleSet = id; profile.Examples = entries; profile.FeatureMean = profile.AcousticModel.Mean; profile.FeatureScale = profile.AcousticModel.Scale;
                profile.DistanceLimits = profile.AcousticModel.Limits; profile.ExampleBytes = total;
                commit(); published = true;
                if (previous != null && previous.ExampleSet != id) Remove(previous);
            }
            finally { if (!published) RemoveSet(id, entries); }
        }
        static SpeechCalibration.Profile ReadPrevious()
        {
            try
            {
                var path = SpeechCalibration.PathProvider();
                if (!File.Exists(path) || new FileInfo(path).Length > SpeechCalibration.MaxProfileBytes) return null;
                return new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = SpeechCalibration.MaxProfileBytes }.Deserialize<SpeechCalibration.Profile>(Encoding.UTF8.GetString(ReadBounded(path, SpeechCalibration.MaxProfileBytes)).TrimStart('\ufeff'));
            }
            catch (Exception) { return null; }
        }
        internal static SpeechMfccDtw.Model Load(SpeechCalibration.Profile profile)
        {
            if (!profile.Acoustic || profile.Examples == null || profile.Examples.Count == 0 || profile.Examples.Count > SpeechMfccDtw.MaxTemplates ||
                profile.Examples.Any(e => e == null) || profile.Examples.Select(e => e.File).Distinct().Count() != profile.Examples.Count ||
                profile.Examples.GroupBy(e => e.Action).Any(g => g.Count() != 3) || profile.FeatureMean == null || profile.FeatureScale == null ||
                profile.FeatureMean.Length != 13 || profile.FeatureScale.Length != 13 || profile.FeatureMean.Any(v => double.IsNaN(v) || double.IsInfinity(v)) ||
                profile.FeatureScale.Any(v => double.IsNaN(v) || double.IsInfinity(v) || v < 0.5) || profile.DistanceLimits == null)
                throw new InvalidDataException("Incomplete acoustic profile.");
            var folder = Folder(profile.ExampleSet); var templates = new List<SpeechMfccDtw.Template>(); long total = 0;
            foreach (var entry in profile.Examples)
            {
                if (entry == null || !Regex.IsMatch(entry.File ?? "", "\\A[0-9]{3}\\z") || !Regex.IsMatch(entry.Action ?? "", "\\A[a-z][a-z0-9_.-]{0,63}\\z")) throw new InvalidDataException("Invalid acoustic example name.");
                var wave = Path.Combine(folder, entry.File + ".wav"); var feature = Path.Combine(folder, entry.File + ".mfcc"); NoLink(wave); NoLink(feature);
                if (!File.Exists(wave) || new FileInfo(wave).Length > SpeechMfccDtw.MaxPcmBytes + 44 || !File.Exists(feature) || new FileInfo(feature).Length > 12 + 96 * 13 * 4)
                    throw new InvalidDataException("Acoustic example is missing or exceeds its budget.");
                total += new FileInfo(wave).Length + new FileInfo(feature).Length; if (total > MaxBytes) throw new InvalidDataException("Acoustic storage budget exceeded.");
                var wavBytes = ReadBounded(wave, SpeechMfccDtw.MaxPcmBytes + 44);
                if (wavBytes.Length < 44 || Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" || BitConverter.ToInt32(wavBytes, 24) != 16000 ||
                    BitConverter.ToInt16(wavBytes, 22) != 1 || BitConverter.ToInt16(wavBytes, 34) != 16 || BitConverter.ToInt32(wavBytes, 40) != wavBytes.Length - 44)
                    throw new InvalidDataException("Invalid acoustic WAV example.");
                using (var hash = System.Security.Cryptography.SHA256.Create())
                    if (BitConverter.ToString(hash.ComputeHash(wavBytes, 44, wavBytes.Length - 44)).Replace("-", "").ToLowerInvariant() != entry.PcmHash)
                        throw new InvalidDataException("Acoustic example changed.");
                var bytes = ReadBounded(feature, 12 + 96 * 13 * 4);
                if (SpeechCalibration.Hash(bytes) != entry.FeatureHash) throw new InvalidDataException("Acoustic features changed.");
                using (var reader = new BinaryReader(new MemoryStream(bytes, false)))
                {
                    int magic = reader.ReadInt32(), rows = reader.ReadInt32(), cols = reader.ReadInt32();
                    if (magic != 0x3143464d || rows < 4 || rows > 96 || cols != 13 || bytes.Length != 12 + rows * cols * 4) throw new InvalidDataException("Invalid MFCC example.");
                    var frames = new float[rows][];
                    for (int n = 0; n < rows; n++) { frames[n] = new float[cols]; for (int c = 0; c < cols; c++) frames[n][c] = reader.ReadSingle(); }
                    if (!SpeechMfccDtw.Valid(frames)) throw new InvalidDataException("Invalid MFCC coefficients.");
                    templates.Add(new SpeechMfccDtw.Template { Action = entry.Action, Frames = frames });
                }
            }
            if (profile.DistanceLimits.Any(p => double.IsNaN(p.Value) || double.IsInfinity(p.Value) || p.Value <= 0 || p.Value > 2)) throw new InvalidDataException("Invalid DTW distance limit.");
            return new SpeechMfccDtw.Model { Templates = templates.ToArray(), Mean = profile.FeatureMean, Scale = profile.FeatureScale, Limits = profile.DistanceLimits };
        }
        // Re-reads the PCM of a profile already validated by Load, in the same order as its examples.
        internal static List<Draft> ReadDrafts(SpeechCalibration.Profile profile)
        {
            var folder = Folder(profile.ExampleSet); var drafts = new List<Draft>();
            foreach (var entry in profile.Examples)
            {
                var wave = Path.Combine(folder, entry.File + ".wav"); NoLink(wave);
                var bytes = ReadBounded(wave, SpeechMfccDtw.MaxPcmBytes + 44);
                var pcm = new byte[bytes.Length - 44]; Buffer.BlockCopy(bytes, 44, pcm, 0, pcm.Length);
                drafts.Add(new Draft { Action = entry.Action, Pcm = pcm });
            }
            return drafts;
        }
        internal static byte[] ReadBounded(string path, int limit)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[4096]; int count;
                while ((count = input.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)output.Length))) > 0)
                {
                    output.Write(buffer, 0, count);
                    if (output.Length > limit) throw new InvalidDataException("Acoustic/profile input budget exceeded.");
                }
                return output.ToArray();
            }
        }
        internal static void Remove(SpeechCalibration.Profile profile) { if (profile != null && profile.Acoustic) RemoveSet(profile.ExampleSet, profile.Examples); }
        static void RemoveSet(string id, List<Entry> entries)
        {
            try
            {
                var folder = Folder(id);
                if (!Directory.Exists(folder)) return;
                if (entries != null) foreach (var entry in entries)
                    if (entry != null && Regex.IsMatch(entry.File ?? "", "\\A[0-9]{3}\\z")) foreach (var extension in new[] { ".wav", ".mfcc" })
                    { var path = Path.Combine(folder, entry.File + extension); NoLink(path); if (File.Exists(path)) File.Delete(path); }
                var marker = Path.Combine(folder, ".owner"); NoLink(marker); if (File.Exists(marker)) File.Delete(marker);
                Directory.Delete(folder, false); // unknown user files are preserved
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { }
        }
        static IEnumerable<string> OwnedSets()
        {
            NoLink(Root); if (!Directory.Exists(Root)) yield break;
            int count = 0;
            foreach (var folder in Directory.EnumerateDirectories(Root))
            {
                if (++count > 256) throw new InvalidDataException("Too many acoustic directories.");
                if (!Regex.IsMatch(Path.GetFileName(folder), "\\A[a-f0-9]{32}\\z")) continue;
                NoLink(folder); var marker = Path.Combine(folder, ".owner"); NoLink(marker);
                if (File.Exists(marker) && Encoding.UTF8.GetString(ReadBounded(marker, 64)) == Owner) yield return folder;
            }
        }
        internal static void DeleteSaved()
        {
            var old = ReadPrevious(); SpeechCalibration.DeleteManifest(); Remove(old);
            foreach (var folder in OwnedSets().ToArray())
            {
                var entries = Directory.EnumerateFiles(folder).Take(500).Where(p => Regex.IsMatch(Path.GetFileName(p), "\\A[0-9]{3}\\.(wav|mfcc)\\z"))
                    .Select(p => new Entry { File = Path.GetFileNameWithoutExtension(p) }).ToList();
                RemoveSet(Path.GetFileName(folder), entries);
            }
        }
    }
}
