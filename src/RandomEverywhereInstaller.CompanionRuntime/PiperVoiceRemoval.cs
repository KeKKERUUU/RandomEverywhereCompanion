using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HPGMissionCompanion
{
    internal static class PiperVoiceRemoval
    {
        internal static void Remove(string key)
        {
            var paths = new[] { ".onnx", ".onnx.json", ".MODEL_CARD.txt" }
                .Select(suffix => RuntimeFileSafety.ManagedPath(Ctx.PiperVoicesDir, key + suffix)).ToArray();
            string id = "piper:" + key;
            Func<string, bool> matches = value => value == id || (value != null && value.StartsWith(id + ":", StringComparison.Ordinal));
            var uses = Ctx.Settings.Languages.SelectMany(language => language.Value.Actors.Select((actor, index) =>
                new { language.Key, Actor = actor, Index = index })).Where(row => matches(row.Actor.Voice) ||
                (row.Actor.Pool != null && row.Actor.Pool.Any(matches))).Select(row => row.Key + ": " + Actors.Names[row.Index]).ToList();
            // The saved crews that are not active hold their own assignments: they must not lose a voice either.
            var crews = Ctx.Settings.CrewProfiles;
            for (int crew = 1; crews != null && crew <= crews.Count; crew++)
            {
                if (crew == Ctx.Settings.ActiveCrewProfile || crews[crew - 1] == null || crews[crew - 1].Languages == null) continue;
                foreach (var language in crews[crew - 1].Languages)
                {
                    if (language.Value == null || language.Value.Actors == null) continue;
                    for (int index = 0; index < language.Value.Actors.Count; index++)
                    {
                        var actor = language.Value.Actors[index];
                        if (actor != null && (matches(actor.Voice) || (actor.Pool != null && actor.Pool.Any(matches))))
                            uses.Add("crew " + crew + " " + language.Key + ": " + Actors.Names[index]);
                    }
                }
            }
            if (uses.Count > 0) throw new InvalidOperationException("Reassign this voice and remove it from random pools before uninstalling: " + string.Join(", ", uses));
            // Stage the complete model before deletion; a failed move restores every staged file.
            var moved = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (string path in paths.Where(File.Exists))
                {
                    string temporary = RuntimeFileSafety.ManagedPath(Ctx.PiperVoicesDir, Path.GetFileName(path) + ".removed-" + Guid.NewGuid().ToString("N"));
                    File.Move(path, temporary); moved.Add(new KeyValuePair<string, string>(path, temporary));
                }
            }
            catch
            {
                foreach (var pair in moved.AsEnumerable().Reverse()) File.Move(pair.Value, pair.Key);
                throw;
            }
            foreach (var pair in moved)
            {
                try { File.Delete(pair.Value); }
                catch (IOException ex) { ReportedFailure.Report(ex, () => Ctx.Log("[WARN] Removed voice staging cleanup pending: " + pair.Value + ": " + ex.Message)); }
            }
        }
    }
}
