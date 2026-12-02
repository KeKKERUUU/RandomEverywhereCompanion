using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using RandomEverywhereInstaller.Storage;

namespace HPGMissionCompanion
{
    internal sealed class NamedCrewPreset
    {
        public string Name;
        public string Language;
        public CrewProfile Crew;
    }

    internal sealed class NamedCrewDocument
    {
        public int Version;
        public List<NamedCrewPreset> Presets = new List<NamedCrewPreset>();
    }

    // Read/modify/write snapshots: failed persistence cannot mutate a cached library or live settings.
    internal sealed class NamedCrewLibrary
    {
        readonly string path;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        internal NamedCrewLibrary(string audioRoot)
        {
            path = CompanionStoragePaths.ManagedPath(CompanionStoragePaths.ValidateRoot(audioRoot), "crew-presets.json");
        }

        internal NamedCrewDocument Read()
        {
            CompanionStoragePaths.RejectLinks(path);
            if (!File.Exists(path)) return new NamedCrewDocument { Version = 1 };
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length > 8 * 1024 * 1024) throw new InvalidDataException("Crew library exceeds its supported size.");
                using (var text = new StreamReader(input))
                {
                    NamedCrewDocument document;
                    try { document = json.Deserialize<NamedCrewDocument>(text.ReadToEnd()); }
                    catch (Exception error) when (error is ArgumentException || error is InvalidOperationException)
                    { throw new InvalidDataException("Malformed crew library; original file was kept.", error); }
                    Validate(document);
                    return document;
                }
            }
        }

        internal void Save(string name, Settings settings, bool overwrite)
        {
            name = Name(name);
            var document = Read();
            var existing = Find(document, name);
            if (existing != null && !overwrite) throw new InvalidOperationException("A crew with this name already exists.");
            if (existing != null) document.Presets.Remove(existing);
            document.Presets.Add(new NamedCrewPreset { Name = name, Language = settings.DefaultLanguage, Crew = settings.CaptureCrewProfile() });
            Write(document);
        }

        internal void Rename(string name, string newName, bool duplicate)
        {
            newName = Name(newName);
            var document = Read();
            var item = Find(document, name) ?? throw new InvalidOperationException("Crew preset was not found.");
            if (Find(document, newName) != null) throw new InvalidOperationException("A crew with this name already exists.");
            if (duplicate) document.Presets.Add(new NamedCrewPreset { Name = newName, Language = item.Language, Crew = item.Crew.Copy() });
            else item.Name = newName;
            Write(document);
        }

        internal void Delete(string name)
        {
            var document = Read();
            var item = Find(document, name) ?? throw new InvalidOperationException("Crew preset was not found.");
            document.Presets.Remove(item);
            Write(document);
        }

        internal NamedCrewPreset Get(string name)
        {
            return Find(Read(), name) ?? throw new InvalidOperationException("Crew preset was not found.");
        }

        internal Settings Apply(string name, Settings current, List<VoiceInfo> voices, string settingsPath)
        {
            var preset = Get(name);
            CrewProfileValidation.RequireProfile(preset.Crew, voices);
            var candidate = json.Deserialize<Settings>(json.Serialize(current));
            if (candidate.ActiveCrewProfile < 1 || candidate.ActiveCrewProfile > Settings.CrewProfileCount ||
                candidate.CrewProfiles == null || candidate.CrewProfiles.Count != Settings.CrewProfileCount)
                throw new InvalidDataException("The active mission crew slot is invalid.");
            var crew = preset.Crew.Copy();
            candidate.CrewNames = crew.CrewNames;
            candidate.CallSignMode = crew.CallSignMode; candidate.CallSign = crew.CallSign;
            candidate.Languages = crew.Languages; candidate.DefaultLanguage = preset.Language;
            candidate.CrewProfiles[candidate.ActiveCrewProfile - 1] = crew.Copy();
            candidate.Save(settingsPath);
            return candidate;
        }

        internal bool Matches(NamedCrewPreset preset, Settings settings)
        {
            return preset.Language == settings.DefaultLanguage && json.Serialize(preset.Crew) == json.Serialize(settings.CaptureCrewProfile());
        }

        static NamedCrewPreset Find(NamedCrewDocument document, string name)
        { return document.Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)); }

        static string Name(string name)
        {
            if (name == null || name.Trim().Length == 0 || name.Trim().Length > 64 || name.Any(char.IsControl))
                throw new InvalidDataException("Crew name must contain 1–64 printable characters.");
            return name.Trim();
        }

        static void Validate(NamedCrewDocument document)
        {
            if (document == null || document.Version != 1 || document.Presets == null || document.Presets.Count > 100)
                throw new InvalidDataException("Unsupported or invalid crew library.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in document.Presets)
            {
                if (preset == null || preset.Name != Name(preset.Name) || !names.Add(preset.Name) || LangInfo.ByCode(preset.Language) == null ||
                    preset.Crew == null || preset.Crew.Languages == null || preset.Crew.Languages.Count > 64)
                    throw new InvalidDataException("Invalid crew preset.");
                if (!preset.Crew.Languages.ContainsKey(preset.Language)) throw new InvalidDataException("Crew language has no assignments.");
                foreach (var language in preset.Crew.Languages)
                {
                    if (LangInfo.ByCode(language.Key) == null || language.Value == null || language.Value.Actors == null || language.Value.Actors.Count != Actors.Count)
                        throw new InvalidDataException("Invalid crew actor list.");
                    foreach (var actor in language.Value.Actors)
                        if (actor == null || double.IsNaN(actor.Speed) || double.IsInfinity(actor.Speed) || actor.Speed <= 0 || actor.Speed > 10 ||
                            actor.Pool != null && actor.Pool.Count > 1000)
                            throw new InvalidDataException("Invalid crew voice settings.");
                }
            }
        }

        void Write(NamedCrewDocument document)
        {
            Validate(document);
            CompanionStoragePaths.RejectLinks(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            RuntimeAtomicFile.WriteText(path, json.Serialize(document));
        }
    }
}
