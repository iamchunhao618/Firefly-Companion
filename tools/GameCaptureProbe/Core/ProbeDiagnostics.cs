using System.Text.Json;

namespace Firefly.GameCaptureProbe.Core;

public sealed class ProbeDiagnostics : IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter _writer;

    public ProbeDiagnostics(string projectRoot)
    {
        string directory = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(directory);
        _writer = new StreamWriter(
            new FileStream(Path.Combine(directory, "game-capture-probe.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read),
            new System.Text.UTF8Encoding(false))
        {
            AutoFlush = true
        };
    }

    public void Write(string eventName, object data)
    {
        string line = JsonSerializer.Serialize(new
        {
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
