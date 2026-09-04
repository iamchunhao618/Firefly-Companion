using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Live2DCSharpSDK.WinUI.LApp;

namespace Firefly.Companion;

internal sealed record TtsSynthesisResult(
    string FilePath,
    double ResponseHeadersMs,
    double TimeToFirstResponseByteMs,
    double TimeToFirstPlayableAudioMs,
    double TotalMs,
    long AudioBytes);

internal sealed record StreamingTtsFirstAudio(
    double ResponseHeadersMs,
    double TimeToFirstResponseByteMs,
    double TimeToFirstPlayableAudioMs);

internal sealed record StreamingTtsResult(
    double ResponseHeadersMs,
    double TimeToFirstResponseByteMs,
    double TimeToFirstPlayableAudioMs,
    double TotalMs,
    long AudioBytes);

internal sealed class GptSovitsClient : IDisposable
{
    private readonly CompanionSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly Uri _ttsUri;
    private readonly SemaphoreSlim _requestGate = new(1, 1);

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
        await _requestGate.WaitAsync(cancellationToken);
        try
        {
            return await SynthesizeCoreAsync(text, cancellationToken);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<TtsSynthesisResult> SynthesizeCoreAsync(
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
            // In reference-free mode the complete recording still supplies the
            // voice timbre, but its transcript is not fed to the semantic model
            // as a sentence to continue.
            prompt_text = _settings.GptSovitsRefFree ? string.Empty : _settings.GptSovitsPromptText,
            prompt_lang = _settings.GptSovitsPromptLang,
            text_split_method = "cut5",
            batch_size = 1,
            split_bucket = true,
            parallel_infer = true,
            media_type = "wav",
            streaming_mode = _settings.TtsStreamingMode,
            seed = _settings.GptSovitsSeed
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
        double responseHeadersMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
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
        double firstResponseByteMs = 0;
        double firstPlayableAudioMs = 0;
        WavStreamProbe wavProbe = new();
        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (audioBytes == 0)
                firstResponseByteMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (firstPlayableAudioMs == 0 && wavProbe.Observe(audioBytes, buffer.AsSpan(0, read)))
                firstPlayableAudioMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            audioBytes += read;
        }

        if (audioBytes < 44)
        {
            output.Close();
            File.Delete(outputPath);
            throw new InvalidDataException("GPT-SoVITS returned an empty WAV payload.");
        }
        if (firstPlayableAudioMs == 0)
        {
            output.Close();
            File.Delete(outputPath);
            throw new InvalidDataException("GPT-SoVITS returned a WAV header without playable PCM audio.");
        }

        await output.FlushAsync(cancellationToken);
        FinalizeStreamingWavHeader(output, audioBytes);

        return new TtsSynthesisResult(
            outputPath,
            Math.Round(responseHeadersMs, 3),
            Math.Round(firstResponseByteMs, 3),
            Math.Round(firstPlayableAudioMs, 3),
            Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
            audioBytes);
    }

    /// <summary>
    /// Consumes GPT-SoVITS' mode-1 WAV header followed by raw PCM chunks.  PCM
    /// is made visible to the media source immediately instead of waiting for a
    /// complete WAV file to be written to disk.
    /// </summary>
    public async Task<StreamingTtsResult> SynthesizeStreamingAsync(
        string text,
        StreamingPcmBuffer audioBuffer,
        Func<StreamingTtsFirstAudio, Task> onFirstAudio,
        CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken);
        try
        {
            return await SynthesizeStreamingCoreAsync(text, audioBuffer, onFirstAudio, cancellationToken);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<StreamingTtsResult> SynthesizeStreamingCoreAsync(
        string text,
        StreamingPcmBuffer audioBuffer,
        Func<StreamingTtsFirstAudio, Task> onFirstAudio,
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
            prompt_text = _settings.GptSovitsRefFree ? string.Empty : _settings.GptSovitsPromptText,
            prompt_lang = _settings.GptSovitsPromptLang,
            text_split_method = "cut5",
            batch_size = 1,
            split_bucket = true,
            parallel_infer = true,
            media_type = "wav",
            streaming_mode = _settings.TtsStreamingMode,
            seed = _settings.GptSovitsSeed
        };

        try
        {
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
            double responseHeadersMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new HttpRequestException(
                    $"GPT-SoVITS returned HTTP {(int)response.StatusCode}: {error}");
            }

            string? contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is null || !contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"GPT-SoVITS returned {contentType ?? "unknown content"} instead of audio.");

            await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);
            byte[] readBuffer = new byte[16 * 1024];
            StreamingWavParser parser = new();
            long responseBytes = 0;
            double firstResponseByteMs = 0;
            double firstPlayableAudioMs = 0;

            while (true)
            {
                int read = await input.ReadAsync(readBuffer, cancellationToken);
                if (read == 0)
                    break;

                if (responseBytes == 0)
                    firstResponseByteMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                byte[]? pcm = parser.ExtractPcm(responseBytes, readBuffer.AsSpan(0, read), audioBuffer);
                responseBytes += read;
                if (pcm is not null)
                {
                    if (firstPlayableAudioMs == 0)
                    {
                        firstPlayableAudioMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        await onFirstAudio(new StreamingTtsFirstAudio(
                            Math.Round(responseHeadersMs, 3),
                            Math.Round(firstResponseByteMs, 3),
                            Math.Round(firstPlayableAudioMs, 3)));
                    }
                    await audioBuffer.WriteAsync(pcm, cancellationToken);
                }
            }

            if (!parser.HasFormat || audioBuffer.AudioBytes == 0 || firstPlayableAudioMs == 0)
                throw new InvalidDataException("GPT-SoVITS returned a WAV header without playable PCM audio.");

            audioBuffer.Complete();
            return new StreamingTtsResult(
                Math.Round(responseHeadersMs, 3),
                Math.Round(firstResponseByteMs, 3),
                Math.Round(firstPlayableAudioMs, 3),
                Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
                audioBuffer.AudioBytes);
        }
        catch (Exception ex)
        {
            audioBuffer.Complete(ex);
            throw;
        }
    }

    private sealed class WavStreamProbe
    {
        private readonly MemoryStream _header = new();
        private long? _pcmStartOffset;

        public bool Observe(long bytesBeforeRead, ReadOnlySpan<byte> bytes)
        {
            if (_pcmStartOffset is { } start)
                return bytesBeforeRead + bytes.Length > start;

            const int maxHeaderBytes = 64 * 1024;
            int bytesToCopy = (int)Math.Min(bytes.Length, maxHeaderBytes - _header.Length);
            if (bytesToCopy > 0)
                _header.Write(bytes[..bytesToCopy]);

            TryFindPcmStartOffset();
            return _pcmStartOffset is { } pcmStart && bytesBeforeRead + bytes.Length > pcmStart;
        }

        private void TryFindPcmStartOffset()
        {
            ReadOnlySpan<byte> data = _header.GetBuffer().AsSpan(0, checked((int)_header.Length));
            if (data.Length < 12)
                return;
            if (!data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
                return;

            int offset = 12;
            while (offset <= data.Length - 8)
            {
                ReadOnlySpan<byte> chunkId = data.Slice(offset, 4);
                uint declaredSize = BitConverter.ToUInt32(data.Slice(offset + 4, 4));
                int chunkDataStart = offset + 8;
                if (chunkId.SequenceEqual("data"u8))
                {
                    _pcmStartOffset = chunkDataStart;
                    return;
                }

                long next = chunkDataStart + (long)declaredSize + (declaredSize & 1);
                if (next > data.Length || next > 64 * 1024)
                    return;
                offset = checked((int)next);
            }
        }
    }

    private sealed class StreamingWavParser
    {
        private readonly MemoryStream _header = new();
        private long? _pcmStartOffset;
        private PcmAudioFormat? _format;

        public bool HasFormat => _format is not null;

        public byte[]? ExtractPcm(long bytesBeforeRead, ReadOnlySpan<byte> bytes, StreamingPcmBuffer destination)
        {
            if (_pcmStartOffset is null)
            {
                const int maxHeaderBytes = 64 * 1024;
                int bytesToCopy = (int)Math.Min(bytes.Length, maxHeaderBytes - _header.Length);
                if (bytesToCopy > 0)
                    _header.Write(bytes[..bytesToCopy]);
                TryParseHeader(destination);
            }

            if (_pcmStartOffset is not { } pcmStart || bytesBeforeRead + bytes.Length <= pcmStart)
                return null;

            int pcmOffset = (int)Math.Max(0, pcmStart - bytesBeforeRead);
            return bytes[pcmOffset..].ToArray();
        }

        private void TryParseHeader(StreamingPcmBuffer destination)
        {
            ReadOnlySpan<byte> data = _header.GetBuffer().AsSpan(0, checked((int)_header.Length));
            if (data.Length < 12)
                return;
            if (!data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
                throw new InvalidDataException("GPT-SoVITS did not return a PCM WAV stream.");

            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            int offset = 12;
            while (offset <= data.Length - 8)
            {
                ReadOnlySpan<byte> chunkId = data.Slice(offset, 4);
                uint declaredSize = BitConverter.ToUInt32(data.Slice(offset + 4, 4));
                int chunkDataStart = offset + 8;
                if (chunkId.SequenceEqual("fmt "u8))
                {
                    if (declaredSize < 16 || chunkDataStart + 16 > data.Length)
                        return;
                    ushort audioFormat = BitConverter.ToUInt16(data.Slice(chunkDataStart, 2));
                    if (audioFormat != 1)
                        throw new InvalidDataException("Only PCM GPT-SoVITS streams are supported.");
                    channels = BitConverter.ToUInt16(data.Slice(chunkDataStart + 2, 2));
                    sampleRate = checked((int)BitConverter.ToUInt32(data.Slice(chunkDataStart + 4, 4)));
                    bitsPerSample = BitConverter.ToUInt16(data.Slice(chunkDataStart + 14, 2));
                }
                else if (chunkId.SequenceEqual("data"u8))
                {
                    if (sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0)
                        throw new InvalidDataException("The streamed WAV data chunk appeared before a valid format chunk.");
                    _format = new PcmAudioFormat(sampleRate, channels, bitsPerSample);
                    _pcmStartOffset = chunkDataStart;
                    destination.SetFormat(_format.Value);
                    return;
                }

                long next = chunkDataStart + (long)declaredSize + (declaredSize & 1);
                if (next > data.Length || next > 64 * 1024)
                    return;
                offset = checked((int)next);
            }
        }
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

    public void Dispose()
    {
        _httpClient.Dispose();
        _requestGate.Dispose();
    }
}
