using System;
using System.Collections.Generic;

namespace Firefly.Companion.Tools;

internal sealed class ToolRegistry : IDisposable
{
    private readonly Dictionary<string, ICompanionTool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ICompanionTool> Tools => _tools.Values;

    public void Register(ICompanionTool tool) => _tools[tool.Name] = tool;

    public bool TryGet(string name, out ICompanionTool? tool) => _tools.TryGetValue(name, out tool);

    public bool Contains(string name) => _tools.ContainsKey(name);

    public void Dispose()
    {
        foreach (ICompanionTool tool in _tools.Values)
        {
            if (tool is IDisposable disposable)
                disposable.Dispose();
        }
        _tools.Clear();
    }
}
