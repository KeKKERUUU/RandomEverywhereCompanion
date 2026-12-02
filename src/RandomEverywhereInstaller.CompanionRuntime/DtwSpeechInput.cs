namespace HPGMissionCompanion
{
    // Local, speaker-dependent acoustic templates. The binary routing score is not a calibrated probability.
    internal sealed class DtwSpeechInput : SegmentedSpeechInput
    {
        internal DtwSpeechInput(SpeechCalibration.Profile profile) : base("dtw", "personal", profile.Context.Language)
        {
            Level = profile.Level;
            Recognizer = pcm => SpeechCalibration.MatchAcoustic(profile, pcm);
        }
    }
}
