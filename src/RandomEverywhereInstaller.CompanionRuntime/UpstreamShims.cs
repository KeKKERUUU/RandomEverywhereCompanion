namespace HPGMissionCompanion
{
    // Names that the engine of the Mission Companion 0.36 and later takes from its update class (src/Updates.cs upstream).
    // The update check of this application lives in the WPF layer; it has to tell the runtime the newest published mission build
    // (two integers: release 169.65 is major 169, minor 65) so that SimLink can publish them. Until then both stay 0 and the mission shows no notice.
    internal static class Updates
    {
        public const string VarLatestMajor = "L:HMC_MISSION_LATEST_MAJOR";
        public const string VarLatestMinor = "L:HMC_MISSION_LATEST_MINOR";
    }
}