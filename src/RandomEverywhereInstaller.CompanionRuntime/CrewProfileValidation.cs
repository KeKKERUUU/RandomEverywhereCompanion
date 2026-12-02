using System;
using System.Collections.Generic;
using System.IO;
using RandomEverywhereInstaller.Storage;

namespace HPGMissionCompanion
{
    internal static class CrewProfileValidation
    {
        internal static void RequireAvailable(Settings settings, int index, List<VoiceInfo> voices)
        {
            if (index < 1 || index > Settings.CrewProfileCount || index == settings.ActiveCrewProfile) return;
            if (settings.CrewProfiles == null || settings.CrewProfiles.Count < index || settings.CrewProfiles[index - 1] == null)
                throw new InvalidOperationException("Crew profile is unavailable; the current crew was kept.");
            var profile = settings.CrewProfiles[index - 1];
            RequireProfile(profile, voices);
        }

        internal static void RequireProfile(CrewProfile profile, List<VoiceInfo> voices)
        {
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            if (profile.Languages == null) throw new InvalidOperationException("Crew profile has no language assignments.");
            foreach (var language in profile.Languages)
            {
                if (language.Value == null || language.Value.Actors == null)
                    throw new InvalidOperationException("Crew profile has invalid actor assignments.");
                foreach (var actor in language.Value.Actors)
                {
                    if (actor == null) throw new InvalidOperationException("Crew profile has an invalid actor.");
                    if (!string.IsNullOrEmpty(actor.Voice) && !Available(voices, actor.Voice)) missing.Add(actor.Voice);
                    if (actor.Pool != null)
                        foreach (var voice in actor.Pool)
                            if (!string.IsNullOrEmpty(voice) && !Available(voices, voice)) missing.Add(voice);
                }
            }
            if (missing.Count > 0)
                throw new InvalidOperationException("Crew requires missing voices: " + string.Join(", ", missing) + ". Install or reassign them first; the current crew was kept.");
        }

        static bool Available(List<VoiceInfo> voices, string id)
        {
            var voice = VoiceLibrary.ById(voices, id);
            if (voice == null) return false;
            if (voice.Engine != "piper") return true;
            try
            {
                foreach (var file in new[] { voice.ModelPath, voice.ConfigPath })
                {
                    if (string.IsNullOrEmpty(file) || !File.Exists(file)) return false;
                    CompanionStoragePaths.RejectLinks(file);
                    if (new FileInfo(file).Length == 0) return false;
                }
                return true;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return false; }
        }
    }
}
