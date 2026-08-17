using Firefly.Companion;
using Firefly.Companion.Voice;

if (args.Length != 1)
    throw new ArgumentException("Pass the path to a short local WAV fixture.");

byte[] wav = await File.ReadAllBytesAsync(args[0]);
var settings = new CompanionSettings
{
    FastLlmBaseUrl = "",
    FastLlmApiKey = "",
    FastLlmModel = "",
    AdvancedLlmBaseUrl = "",
    AdvancedLlmApiKey = "",
    AdvancedLlmModel = "",
    GptSovitsUrl = "http://127.0.0.1:9880",
    GptSovitsRefAudio = "",
    GptSovitsPromptText = "",
    GptSovitsPromptLang = "zh",
    CharacterConfigPath = "",
    AudioOutputDirectory = "",
    LongTermMemoryDatabasePath = "",
    MemoryEmbeddingBaseUrl = "",
    MemoryEmbeddingApiKey = "",
    MemoryEmbeddingModel = "",
    EmotionMapPath = "",
    WhisperUrl = "http://127.0.0.1:10300",
    WhisperLanguage = "zh",
    HistoryMessageLimit = 30,
    MemoryWriteIntervalTurns = 3,
    MemoryRetrievalLimit = 6,
    MemoryEmbeddingTimeoutSeconds = 5,
    AvatarLlmPlannerEnabled = false,
    VoiceInputEnabled = true,
    WhisperMinimumRecordingMilliseconds = 350,
    WhisperTimeoutSeconds = 90,
    TtsStreamingMode = 1,
    Temperature = 0.8
};

using var client = new WhisperClient(settings);
WhisperTranscription transcription = await client.TranscribeAsync(wav, CancellationToken.None);
if (transcription.Text.Length == 0 || !string.Equals(transcription.Language, "zh", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Whisper response did not contain a Chinese transcription.");

bool remoteRejected = false;
try
{
    _ = new WhisperClient(settings with { WhisperUrl = "http://example.com:10300" });
}
catch (InvalidOperationException)
{
    remoteRejected = true;
}
if (!remoteRejected)
    throw new InvalidOperationException("WhisperClient accepted a non-local endpoint.");

Console.WriteLine("voice: local Whisper client, response parsing, and loopback-only guard passed");
