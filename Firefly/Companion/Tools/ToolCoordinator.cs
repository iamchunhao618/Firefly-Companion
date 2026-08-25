using System;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools;

internal sealed class ToolCoordinator : IDisposable
{
    private readonly ToolRegistry _registry;
    private readonly ToolPermissionStore _permissions;
    private readonly ToolDiagnostics _diagnostics;
    private readonly ToolRouter _router = new();
    private readonly ToolExecutor _executor;

    public ToolCoordinator(ToolRegistry registry, ToolPermissionStore permissions, ToolDiagnostics diagnostics)
    {
        _registry = registry;
        _permissions = permissions;
        _diagnostics = diagnostics;
        _executor = new(registry, permissions, diagnostics);
    }

    public event EventHandler? InspectorChanged
    {
        add => _diagnostics.Changed += value;
        remove => _diagnostics.Changed -= value;
    }

    public async Task<ToolPreparation> PrepareAsync(
        string userText,
        Func<ToolPermissionRequest, CancellationToken, Task<bool>> requestPermission,
        CancellationToken cancellationToken,
        Func<ToolRouteDecision, Task>? onToolStart = null)
    {
        ToolRouteDecision route = _router.Route(userText);
        if (!route.NeedsTool || route.Request is null)
            return new(route, null, null);
        if (onToolStart is not null)
            await onToolStart(route);
        ToolResult result = await _executor.ExecuteAsync(route.Request, requestPermission, cancellationToken);
        return new(route, result, ToolContextComposer.Build(route, result));
    }

    public ToolInspectorSnapshot GetSnapshot() => new(
        _permissions.Snapshot(_registry.Tools),
        _diagnostics.Snapshot(),
        _diagnostics.LastResult);

    public ToolPermissionState GetPermission(string toolName) => _permissions.Get(toolName);

    public bool IsAvailable(string toolName) => _registry.Contains(toolName);

    public void SetPermission(string toolName, bool allowed)
    {
        _permissions.Set(toolName, allowed);
        _diagnostics.Record(new(
            DateTimeOffset.UtcNow,
            toolName,
            allowed ? "permission_allowed" : "permission_denied",
            "用户在设置中修改工具权限",
            null,
            TimeSpan.Zero));
    }

    public void Dispose() => _registry.Dispose();
}
