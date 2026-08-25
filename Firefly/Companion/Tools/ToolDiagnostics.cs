using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Firefly.Companion.Tools;

internal sealed class ToolDiagnostics
{
    private readonly object _gate = new();
    private readonly List<ToolCallDiagnostic> _calls = [];
    private readonly string _logPath;

    public ToolDiagnostics(string projectRoot)
    {
        _logPath = System.IO.Path.Combine(projectRoot, "logs", "tool-calls.jsonl");
    }

    public ToolResult? LastResult { get; private set; }

    public event EventHandler? Changed;

    public void Record(ToolCallDiagnostic diagnostic, ToolResult? result = null)
    {
        lock (_gate)
        {
            _calls.Insert(0, diagnostic);
            if (_calls.Count > 100)
                _calls.RemoveRange(100, _calls.Count - 100);
            if (result is not null)
                LastResult = result;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_logPath)!);
                File.AppendAllText(_logPath, JsonSerializer.Serialize(new
                {
                    timestamp = diagnostic.Timestamp,
                    tool = diagnostic.ToolName,
                    status = diagnostic.Status,
                    reason = diagnostic.Reason,
                    error = diagnostic.Error,
                    duration_ms = diagnostic.Duration.TotalMilliseconds,
                    success = result?.Success
                }) + Environment.NewLine);
            }
            catch
            {
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ToolCallDiagnostic> Snapshot()
    {
        lock (_gate)
            return _calls.ToArray();
    }
}
