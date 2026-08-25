using System;
using System.Collections.Generic;

namespace Firefly.Companion.Tools;

internal static class ToolNames
{
    public const string Time = "time";
    public const string WebSearch = "web_search";
    public const string Calendar = "calendar";
    public const string Weather = "weather";
}

internal enum ToolPermissionState
{
    Unknown,
    Allowed,
    Denied
}

internal sealed record ToolRequest(
    string ToolName,
    IReadOnlyDictionary<string, string> Arguments,
    string Reason);

internal sealed record ToolResult(
    string ToolName,
    bool Success,
    string PayloadJson,
    string? Error,
    DateTimeOffset Timestamp,
    TimeSpan Duration)
{
    public static ToolResult Failure(string toolName, string error, TimeSpan duration) =>
        new(toolName, false, "{}", error, DateTimeOffset.UtcNow, duration);
}

internal sealed record ToolRouteDecision(
    bool NeedsTool,
    ToolRequest? Request,
    string Reason)
{
    public static ToolRouteDecision None(string reason) => new(false, null, reason);
}

internal sealed record ToolPermissionRequest(
    string ToolName,
    string DisplayName,
    string Description,
    string DataDisclosure);

internal sealed record ToolCallDiagnostic(
    DateTimeOffset Timestamp,
    string ToolName,
    string Status,
    string Reason,
    string? Error,
    TimeSpan Duration)
{
    public string DisplayText =>
        $"{Timestamp.ToLocalTime():MM-dd HH:mm:ss} · {ToolName} · {Status}\n{Reason}" +
        (string.IsNullOrWhiteSpace(Error) ? string.Empty : $"\n{Error}");
}

internal sealed record ToolInspectorSnapshot(
    IReadOnlyDictionary<string, ToolPermissionState> Permissions,
    IReadOnlyList<ToolCallDiagnostic> Calls,
    ToolResult? LastResult);

internal sealed record ToolPreparation(
    ToolRouteDecision Route,
    ToolResult? Result,
    string? ExternalContext);
