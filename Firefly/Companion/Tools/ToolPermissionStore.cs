using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Firefly.Companion.Tools;

internal sealed class ToolPermissionStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, bool> _permissions;

    public ToolPermissionStore(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        _permissions = Load();
    }

    public string Path => _path;

    public ToolPermissionState Get(string toolName)
    {
        lock (_gate)
        {
            return _permissions.TryGetValue(toolName, out bool allowed)
                ? allowed ? ToolPermissionState.Allowed : ToolPermissionState.Denied
                : ToolPermissionState.Unknown;
        }
    }

    public void Set(string toolName, bool allowed)
    {
        lock (_gate)
        {
            _permissions[toolName] = allowed;
            Save();
        }
    }

    public IReadOnlyDictionary<string, ToolPermissionState> Snapshot(IEnumerable<ICompanionTool> tools)
    {
        Dictionary<string, ToolPermissionState> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (ICompanionTool tool in tools)
            result[tool.Name] = tool.RequiresPermission ? Get(tool.Name) : ToolPermissionState.Allowed;
        return result;
    }

    private Dictionary<string, bool> Load()
    {
        try
        {
            if (!File.Exists(_path))
                return new(StringComparer.OrdinalIgnoreCase) { [ToolNames.Time] = true };
            string json = File.ReadAllText(_path);
            Dictionary<string, bool>? values = JsonSerializer.Deserialize<Dictionary<string, bool>>(json);
            return values is null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(values, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase) { [ToolNames.Time] = true };
        }
    }

    private void Save()
    {
        try
        {
            string? directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            string temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_permissions, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _path, true);
        }
        catch
        {
            // Permission persistence failure must not grant access or break chat.
        }
    }
}
