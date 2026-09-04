using Firefly.Companion;
using Firefly.Companion.Voice;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

CompanionSettings settings = CompanionSettings.Load("march7");
int seed = args.Length > 0 && int.TryParse(args[0], out int parsedSeed)
    ? parsedSeed
    : settings.GptSovitsSeed;
int streamingMode = args.Length > 1 && int.TryParse(args[1], out int parsedMode)
    ? parsedMode
    : settings.TtsStreamingMode;
string synthesisText = args.Length > 2 ? args[2] : "你好，今天也要记录一点开心的事。";
string promptText = args.Length > 3
    ? args[3]
    : settings.GptSovitsRefFree ? string.Empty : settings.GptSovitsPromptText;
string referenceAudioPath = args.Length > 4
    ? Path.GetFullPath(args[4])
    : settings.GptSovitsRefAudio;
if (settings.CharacterProfile.Id != "march7")
    throw new InvalidOperationException("The active profile is not March 7th.");
if (!File.Exists(referenceAudioPath))
    throw new FileNotFoundException("The selected March 7th reference audio is missing.", referenceAudioPath);

using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(90) };
using WhisperClient whisper = new(settings);

byte[] referenceWav = await File.ReadAllBytesAsync(referenceAudioPath);
WhisperTranscription referenceTranscript = await whisper.TranscribeAsync(referenceWav, CancellationToken.None);
Console.WriteLine($"Reference transcript: {referenceTranscript.Text}");

using HttpRequestMessage request = new(HttpMethod.Post, settings.GptSovitsUrl.TrimEnd('/') + "/tts")
{
    Content = new StringContent(
        JsonSerializer.Serialize(new
        {
            text = synthesisText,
            text_lang = "zh",
            ref_audio_path = referenceAudioPath,
            prompt_text = promptText,
            prompt_lang = settings.GptSovitsPromptLang,
            text_split_method = "cut5",
            batch_size = 1,
            split_bucket = true,
            parallel_infer = true,
            media_type = "wav",
            streaming_mode = streamingMode,
            seed,
        }),
        Encoding.UTF8,
        "application/json"),
};

using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
response.EnsureSuccessStatusCode();
MediaTypeHeaderValue? mediaType = response.Content.Headers.ContentType;
if (mediaType?.MediaType is not { } value || !value.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException($"Expected audio output but received {mediaType?.MediaType ?? "unknown"}.");

byte[] wav = await response.Content.ReadAsByteArrayAsync();

if (wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || Encoding.ASCII.GetString(wav, 8, 4) != "WAVE")
    throw new InvalidDataException("GPT-SoVITS did not return a playable WAV header.");

WhisperTranscription generatedTranscript = await whisper.TranscribeAsync(wav, CancellationToken.None);
Console.WriteLine($"Generated transcript: {generatedTranscript.Text}");
string generatedText = generatedTranscript.Text.Replace(" ", string.Empty, StringComparison.Ordinal);
string[] leakedReferencePhrases =
[
    "名字是我",
    "大家也叫我",
    "小三月",
    "你想叫我",
    "你想教我",
    "你想见我"
];
string? leakedPhrase = leakedReferencePhrases.FirstOrDefault(
    phrase => generatedText.Contains(phrase, StringComparison.Ordinal));
if (leakedPhrase is not null)
    throw new InvalidDataException($"GPT-SoVITS leaked reference speech into the result: {leakedPhrase}");
Console.WriteLine($"March 7th TTS smoke passed with seed {seed}, mode {streamingMode}, ref-free {string.IsNullOrEmpty(promptText)}: {mediaType.MediaType}, {wav.Length} WAV bytes received and transcribed.");
