using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion;

internal sealed class LatencyLogger
{
    private readonly string _path;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _sequence;

    public LatencyLogger(string rootDirectory)
    {
        _path = Path.Combine(rootDirectory, "logs", "companion-latency.jsonl");
    }

    public async Task WriteAsync(
        Guid turnId,
        string stage,
        string eventName,
        double elapsedMs,
        IReadOnlyDictionary<string, object?>? details = null)
    {
        var row = new
        {
            sequence = Interlocked.Increment(ref _sequence),
            timestamp = DateTimeOffset.Now,
            timestamp_utc = DateTimeOffset.UtcNow,
            session_id = AppSetting.SessionId,
            turn_id = turnId,
            stage,
            event_name = eventName,
            elapsed_ms = Math.Round(elapsedMs, 3),
            details
        };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string line = JsonSerializer.Serialize(row) + Environment.NewLine;
            await _writeLock.WaitAsync();
            try
            {
                await File.AppendAllTextAsync(_path, line);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // Logging must never break the conversation path.
        }
    }
}
