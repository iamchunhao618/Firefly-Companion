using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

internal sealed class MemoryDiagnosticsLogger : IDisposable
{
    private readonly string _path;
    private readonly Channel<Row> _rows = Channel.CreateUnbounded<Row>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _writer;
    private long _sequence;
    private bool _disposed;

    public MemoryDiagnosticsLogger(string rootDirectory)
    {
        _path = Path.Combine(rootDirectory, "logs", "memory-intelligence.jsonl");
        _writer = Task.Run(WriteAsync);
    }

    public void Record(string eventName, Guid? sourceMessageId, IReadOnlyDictionary<string, object?> details)
    {
        if (_disposed)
            return;
        _rows.Writer.TryWrite(new Row(
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.Now,
            DateTimeOffset.UtcNow,
            eventName,
            sourceMessageId,
            details));
    }

    private async Task WriteAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using FileStream stream = new(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, true);
            await using StreamWriter writer = new(stream);
            await foreach (Row row in _rows.Reader.ReadAllAsync())
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(row, JsonOptions));
                await writer.FlushAsync();
            }
        }
        catch
        {
            // Memory diagnostics are never allowed to break persistence or chat.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _rows.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private sealed record Row(
        long Sequence,
        DateTimeOffset Timestamp,
        DateTimeOffset TimestampUtc,
        string EventName,
        Guid? SourceMessageId,
        IReadOnlyDictionary<string, object?> Details);
}
