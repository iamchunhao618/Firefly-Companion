using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Firefly.Companion.Avatar;

internal sealed record AvatarBehaviorCommand(
    Guid TurnId,
    int SegmentId,
    string Source,
    AvatarBehavior Behavior,
    string Reason);

/// <summary>
/// Non-blocking JSONL diagnostics for every avatar decision and lifecycle event.
/// Logging is intentionally isolated from the UI/audio path: a full disk or a
/// malformed path can never interrupt a conversation.
/// </summary>
internal sealed class AvatarDiagnosticsLogger : IDisposable
{
    private readonly string _path;
    private readonly Channel<DiagnosticRow> _rows;
    private readonly Task _writer;
    private long _sequence;
    private bool _disposed;

    public AvatarDiagnosticsLogger(string rootDirectory)
    {
        _path = Path.Combine(rootDirectory, "logs", "avatar-behavior.jsonl");
        _rows = Channel.CreateUnbounded<DiagnosticRow>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _writer = Task.Run(WriteRowsAsync);
    }

    public void Record(
        Guid turnId,
        int segmentId,
        string source,
        string eventName,
        AvatarBehavior? behavior,
        string? expression,
        string reason,
        bool? accepted = null)
    {
        if (_disposed)
            return;

        _rows.Writer.TryWrite(new DiagnosticRow(
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.Now,
            DateTimeOffset.UtcNow,
            turnId,
            segmentId,
            source,
            eventName,
            behavior?.Emotion,
            behavior?.Intensity,
            behavior?.Action,
            expression,
            reason,
            accepted));
    }

    private async Task WriteRowsAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using FileStream stream = new(
                _path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                4096,
                useAsync: true);
            await using StreamWriter writer = new(stream);
            await foreach (DiagnosticRow row in _rows.Reader.ReadAllAsync())
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(row, JsonOptions));
                await writer.FlushAsync();
            }
        }
        catch
        {
            // Avatar diagnostics must never affect dialogue, audio, or rendering.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _rows.Writer.TryComplete();
        try
        {
            _writer.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Best-effort shutdown only.
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private sealed record DiagnosticRow(
        long Sequence,
        DateTimeOffset Timestamp,
        DateTimeOffset TimestampUtc,
        Guid TurnId,
        int SegmentId,
        string Source,
        string EventName,
        string? Emotion,
        double? Intensity,
        string? Action,
        string? Expression,
        string Reason,
        bool? Accepted);
}
