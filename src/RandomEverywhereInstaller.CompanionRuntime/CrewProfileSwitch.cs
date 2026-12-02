using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace HPGMissionCompanion
{
    internal static class CrewProfileSwitch
    {
        // Publish the new Settings reference only after its durable write succeeds.
        internal static Settings Apply(Settings current, int index, List<VoiceInfo> voices, string path, bool fill)
        {
            if (!fill)
            {
                if (index < 1 || index > Settings.CrewProfileCount || index == current.ActiveCrewProfile) return current;
                CrewProfileValidation.RequireAvailable(current, index, voices);
            }
            var serializer = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            var candidate = serializer.Deserialize<Settings>(serializer.Serialize(current));
            if (fill)
            {
                candidate.Normalize();
                for (var slot = 0; slot < Settings.CrewProfileCount; slot++) candidate.CrewProfiles[slot] = candidate.CaptureCrewProfile();
            }
            else candidate.SwitchCrewProfile(index);
            candidate.Save(path);
            return candidate;
        }
    }
}
