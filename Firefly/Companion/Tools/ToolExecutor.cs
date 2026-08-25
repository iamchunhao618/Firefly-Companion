using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Tools;

internal sealed class ToolExecutor
{
    private readonly ToolRegistry _registry;
    private readonly ToolPermissionStore _permissions;
    private readonly ToolDiagnostics _diagnostics;

    public ToolExecutor(ToolRegistry registry, ToolPermissionStore permissions, ToolDiagnostics diagnostics)
    {
        _registry = registry;
        _permissions = permissions;
        _diagnostics = diagnostics;
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolRequest request,
        Func<ToolPermissionRequest, CancellationToken, Task<bool>> requestPermission,
        CancellationToken cancellationToken)
    {
        if (!_registry.TryGet(request.ToolName, out ICompanionTool? tool) || tool is null)
        {
            ToolResult unavailable = ToolResult.Failure(request.ToolName, "此工具当前未配置或未启用。", TimeSpan.Zero);
            _diagnostics.Record(new(DateTimeOffset.UtcNow, request.ToolName, "unavailable", request.Reason, unavailable.Error, TimeSpan.Zero), unavailable);
            return unavailable;
        }

        if (tool.RequiresPermission)
        {
            ToolPermissionState state = _permissions.Get(tool.Name);
            if (state == ToolPermissionState.Unknown)
            {
                bool allowed = await requestPermission(
                    new(tool.Name, tool.DisplayName, tool.Description, tool.DataDisclosure),
                    cancellationToken);
                _permissions.Set(tool.Name, allowed);
                state = allowed ? ToolPermissionState.Allowed : ToolPermissionState.Denied;
            }
            if (state != ToolPermissionState.Allowed)
            {
                ToolResult denied = ToolResult.Failure(tool.Name, "用户未授权使用此工具。可在设置中重新允许。", TimeSpan.Zero);
                _diagnostics.Record(new(DateTimeOffset.UtcNow, tool.Name, "permission_denied", request.Reason, denied.Error, TimeSpan.Zero), denied);
                return denied;
            }
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            ToolResult result = await tool.ExecuteAsync(request, cancellationToken);
            stopwatch.Stop();
            result = result with { Duration = stopwatch.Elapsed };
            _diagnostics.Record(new(
                DateTimeOffset.UtcNow,
                tool.Name,
                result.Success ? "success" : "failed",
                request.Reason,
                result.Error,
                stopwatch.Elapsed), result);
            return result;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            ToolResult timeout = ToolResult.Failure(tool.Name, $"工具请求超时：{ex.Message}", stopwatch.Elapsed);
            _diagnostics.Record(new(DateTimeOffset.UtcNow, tool.Name, "timeout", request.Reason, timeout.Error, stopwatch.Elapsed), timeout);
            return timeout;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            ToolResult failed = ToolResult.Failure(tool.Name, ex.Message, stopwatch.Elapsed);
            _diagnostics.Record(new(DateTimeOffset.UtcNow, tool.Name, "failed", request.Reason, ex.Message, stopwatch.Elapsed), failed);
            return failed;
        }
    }
}
