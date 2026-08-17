using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion;

internal sealed record TtsSynthesisResult(
    string FilePath,
    double TimeToFirstAudioMs,
    double TotalMs,
    long AudioBytes);

internal sealed class GptSovitsClient : IDisposable
{
    private readonly CompanionSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly Uri _ttsUri;

    public GptSovitsClient(CompanionSettings settings, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _ttsUri = new Uri(settings.GptSovitsUrl.TrimEnd('/') + "/tts");
    }

    public async Task<TtsSynthesisResult> SynthesizeAsync(
        string text,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_settings.GptSovitsRefAudio))
        {
            throw new FileNotFoundException(
                "GPT-SoVITS reference audio was not found. Set GPT_SOVITS_REF_AUDIO.",
                _settings.GptSovitsRefAudio);
        }

        var payload = new
        {
            text,
            text_lang = "zh",
            ref_audio_path = _settings.GptSovitsRefAudio,
            prompt_text = _settings.GptSovitsPromptText,
            prompt_lang = _settings.GptSovitsPromptLang,
            text_split_method = "cut5",
            batch_size = 1,
            split_bucket = true,
            parallel_infer = true,
            media_type = "wav",
            streaming_mode = _settings.TtsStreamingMode,
            seed = 12345
        };

        using HttpRequestMessage request = new(HttpMethod.Post, _ttsUri)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };

        long started = Stopwatch.GetTimestamp();
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"GPT-SoVITS returned HTTP {(int)response.StatusCode}: {error}");
        }

        string? contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType is null || !contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"GPT-SoVITS returned {contentType ?? "unknown content"} instead of audio.");

        Directory.CreateDirectory(_settings.AudioOutputDirectory);
        string outputPath = Path.Combine(
            _settings.AudioOutputDirectory,
            $"firefly-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.wav");

        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using FileStream output = new(
            outputPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] buffer = new byte[16 * 1024];
        long audioBytes = 0;
        double firstAudioMs = 0;
        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (audioBytes == 0)
                firstAudioMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            audioBytes += read;
        }

        if (audioBytes < 44)
        {
            output.Close();
            File.Delete(outputPath);
            throw new InvalidDataException("GPT-SoVITS returned an empty WAV payload.");
        }

        await output.FlushAsync(cancellationToken);
        FinalizeStreamingWavHeader(output, audioBytes);

        return new TtsSynthesisResult(
            outputPath,
            Math.Round(firstAudioMs, 1),
            Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
            audioBytes);
    }

    private static void FinalizeStreamingWavHeader(FileStream wav, long audioBytes)
    {
        if (audioBytes > uint.MaxValue || audioBytes < 44)
            return;

        wav.Position = 0;
        using BinaryReader reader = new(wav, Encoding.ASCII, leaveOpen: true);
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF")
            return;
        reader.ReadUInt32();
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE")
            return;

        using BinaryWriter writer = new(wav, Encoding.ASCII, leaveOpen: true);
        wav.Position = 4;
        writer.Write(checked((uint)(audioBytes - 8)));
        writer.Flush();

        wav.Position = 12;
        while (wav.Position <= audioBytes - 8)
        {
            string chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
            uint declaredSize = reader.ReadUInt32();
            long chunkDataStart = wav.Position;

            if (chunkId == "data")
            {
                long availableData = audioBytes - chunkDataStart;
                if (declaredSize == 0 || declaredSize > availableData)
                {
                    wav.Position = chunkDataStart - sizeof(uint);
                    writer.Write(checked((uint)availableData));
                    writer.Flush();
                }
                return;
            }

            long nextChunk = chunkDataStart + declaredSize + (declaredSize & 1);
            if (nextChunk <= chunkDataStart || nextChunk > audioBytes)
                return;
            wav.Position = nextChunk;
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
