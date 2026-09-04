using System;
using System.IO;
using System.Text.Json;

namespace Firefly.Companion.Game;

internal sealed class GameCompanionDiagnostics : IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter _writer;

    public GameCompanionDiagnostics(string projectRoot)
    {
        string directory = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(directory);
        _writer = new StreamWriter(
            new FileStream(Path.Combine(directory, "game-companion.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read),
            new System.Text.UTF8Encoding(false))
        {
            AutoFlush = true
        };
    }

    public void Write(string eventName, string sessionId, object data)
    {
        string line = JsonSerializer.Serialize(new
        {
            session_id = sessionId,
            timestamp = DateTimeOffset.UtcNow,
            event_name = eventName,
            data
        });
        lock (_gate)
            _writer.WriteLine(line);
    }

    public void Dispose()
    {
        lock (_gate)
            _writer.Dispose();
    }
}
