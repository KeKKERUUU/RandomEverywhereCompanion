namespace HPGMissionCompanion
{
    // Multilingual Whisper/whisper.cpp, fed only completed speech segments from the active command window.
    internal sealed class WhisperSpeechInput : SegmentedSpeechInput
    {
        internal WhisperSpeechInput(string modelPath, string language) : base("whisper", modelPath, language) { }
    }
}
