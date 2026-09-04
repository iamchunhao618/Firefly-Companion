using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Firefly.Companion.YouTube;

internal sealed class YouTubeCompanionDiagnostics
{
    private readonly string _path;
    private readonly object _gate = new();

    public YouTubeCompanionDiagnostics(string projectRoot)
    {
        string logs = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(logs);
        _path = Path.Combine(logs, "youtube-companion.jsonl");
    }

    public void Write(string sessionId, string eventName, object? data = null)
    {
        try
        {
            string line = JsonSerializer.Serialize(new
            {
                session_id = sessionId,
                timestamp = DateTimeOffset.UtcNow,
                event_name = eventName,
                data
            });
            lock (_gate) File.AppendAllText(_path, line + Environment.NewLine);
        }
        catch { }
    }
}
