using Firefly.Companion;
using Firefly.Companion.Voice;

if (args.Length is < 1 or > 2)
    throw new ArgumentException("Pass the path to a short local WAV fixture, and optionally a /transcribe base URL.");

byte[] wav = await File.ReadAllBytesAsync(args[0]);
// Use the real settings loader (profile + .env precedence) and only point the
// client at the requested local STT endpoint (Whisper by default, or SenseVoice).
var settings = CompanionSettings.Load("firefly") with
{
    WhisperUrl = args.Length == 2 ? args[1] : "http://127.0.0.1:10300",
    WhisperLanguage = "zh",
    WhisperTimeoutSeconds = 90,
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
