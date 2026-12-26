using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Minecraft;

internal sealed record MinecraftDirectedChat(
    long EventId,
    string Username,
    string Message,
    bool IsWhisper,
    DateTimeOffset ReceivedAt);

internal sealed record MinecraftAgentTaskEvent(
    long EventId,
    string EventType,
    string GoalId,
    string TaskId,
    string StepId,
    string Skill,
    string Status,
    string Code,
    string Message,
    bool Retryable,
    DateTimeOffset ReceivedAt)
{
    public bool IsTerminal => EventType is "task_completed" or "task_failed" or "task_cancelled";
}

internal sealed record MinecraftPlayerSighting(string Username, double? Distance, double? X, double? Y, double? Z);

internal sealed record MinecraftAgentBridgeSnapshot(
    bool BridgeRunning,
    bool Connected,
    string Status,
    string BotUsername,
    string BaseUrl,
    string WorldSummary,
    string LastError)
{
    public bool DeveloperMode { get; init; }

    /// <summary>A task (player's or the teammate brain's) is running on the bot.</summary>
    public bool Busy { get; init; }
    public string CurrentTask { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, int> Inventory { get; init; } = new Dictionary<string, int>();
    /// <summary>The player the teammate is with (nearest or configured).</summary>
    public string Owner { get; init; } = string.Empty;
    public IReadOnlyList<MinecraftPlayerSighting> Players { get; init; } = [];
    public string CodeVersion { get; init; } = string.Empty;

    public static MinecraftAgentBridgeSnapshot Stopped { get; } =
        new(false, false, "bridge_not_running", string.Empty, "http://127.0.0.1:31877/", string.Empty, string.Empty);
}

/// <summary>Something the teammate noticed in the world (player hurt, nightfall, a monster…), from the bridge.</summary>
internal sealed record MinecraftTeammateEvent(long EventId, string Kind, string Priority, string Message, DateTimeOffset At);

/// <summary>
/// Keeps teammate remarks natural: at most one every 20 s (8 s for urgent ones such as the
/// player being attacked), low-priority remarks only after a minute of quiet, and nothing
/// older than 20 s (the moment has passed).
/// </summary>
internal sealed class MinecraftTeammateTalkPolicy
{
    private DateTimeOffset? _lastSpokenAt;

    public bool ShouldSpeak(MinecraftTeammateEvent teammateEvent, DateTimeOffset now)
    {
        if (teammateEvent.Kind == "autonomy" || now - teammateEvent.At > TimeSpan.FromSeconds(20))
            return false;
        TimeSpan gap = teammateEvent.Priority switch
        {
            "high" => TimeSpan.FromSeconds(8),
            "low" => TimeSpan.FromSeconds(60),
            _ => TimeSpan.FromSeconds(20),
        };
        return _lastSpokenAt is not DateTimeOffset last || now - last >= gap;
    }

    public void MarkSpoken(DateTimeOffset at) => _lastSpokenAt = at;
}

internal sealed class MinecraftAgentClient : IDisposable, Brain.ITeammateWorld
{
    private readonly string _controlFilePath;
    private readonly string[] _characterAliases;
    private readonly Func<MinecraftDirectedChat, CancellationToken, Task> _onDirectedChat;
    private readonly Func<MinecraftAgentTaskEvent, CancellationToken, Task>? _onTaskEvent;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly object _gate = new();
    private Task? _pollTask;
    private CancellationTokenSource? _chatCancellation;
    private BridgeControl? _control;
    private int? _observedProcessId;
    private long _lastEventId;
    private MinecraftAgentBridgeSnapshot _snapshot = MinecraftAgentBridgeSnapshot.Stopped;

    public MinecraftAgentClient(
        string projectRoot,
        string characterDisplayName,
        Func<MinecraftDirectedChat, CancellationToken, Task> onDirectedChat,
        Func<MinecraftAgentTaskEvent, CancellationToken, Task>? onTaskEvent = null)
    {
        _controlFilePath = Path.Combine(projectRoot, ".runtime", "minecraft-agent-bridge", "control.json");
        _characterAliases = BuildAliases(characterDisplayName);
        _onDirectedChat = onDirectedChat;
        _onTaskEvent = onTaskEvent;
        _httpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
    }

    public event EventHandler<MinecraftAgentBridgeSnapshot>? SnapshotChanged;

    /// <summary>Raised on the polling thread for each teammate event; handlers must not block.</summary>
    public event EventHandler<MinecraftTeammateEvent>? TeammateEvent;

    public MinecraftAgentBridgeSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    public void Start()
    {
        lock (_gate)
            _pollTask ??= Task.Run(() => PollLoopAsync(_lifetimeCancellation.Token));
    }

    public async Task SendChatAsync(string text, CancellationToken cancellationToken)
    {
        foreach (string segment in SplitChat(text, 180))
        {
            JsonObject body = new()
            {
                ["type"] = "say",
                ["message"] = segment,
            };
            await PostAsync("api/action", body, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ExecuteActionAsync(string action, string? player, CancellationToken cancellationToken)
    {
        if (action is not ("follow" or "look_at" or "stop"))
            throw new ArgumentOutOfRangeException(nameof(action), "Minecraft action is not allowlisted.");
        JsonObject body = new() { ["type"] = action };
        if (!string.IsNullOrWhiteSpace(player))
            body["player"] = player;
        if (action == "follow")
            body["range"] = 3;
        return PostAsync("api/action", body, cancellationToken);
    }

    public Task ExecuteGreenActionAsync(string action, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (action is not ("collect" or "craft" or "equip_best" or "attack_hostile" or "guard" or "set_auto_eat" or "set_self_defense"))
            throw new ArgumentOutOfRangeException(nameof(action), "Minecraft Green action is not allowlisted.");
        JsonObject body = new() { ["type"] = action };
        foreach ((string key, JsonNode? value) in arguments)
            body[key] = value?.DeepClone();
        return PostAsync("api/action", body, cancellationToken);
    }

    public Task ExecutePlanAsync(MinecraftGoalPlan plan, string requestedBy, CancellationToken cancellationToken)
    {
        if (plan.Steps.Count is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(plan), "Minecraft plan must contain 1–8 steps.");
        JsonArray steps = [];
        foreach (MinecraftGoalStep step in plan.Steps)
        {
            JsonObject item = new()
            {
                ["stepId"] = step.StepId,
                ["skill"] = step.Skill,
                ["args"] = step.Arguments.DeepClone(),
            };
            steps.Add(item);
        }
        JsonObject body = new()
        {
            ["type"] = "execute_plan",
            ["goal"] = new JsonObject
            {
                ["intent"] = plan.Intent,
                ["summary"] = plan.Summary,
                ["requestedBy"] = requestedBy,
            },
            ["steps"] = steps,
        };
        return PostAsync("api/action", body, cancellationToken);
    }

    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Minecraft bridge poll failed: {exception.Message}");
                Publish(new MinecraftAgentBridgeSnapshot(
                    false,
                    false,
                    "bridge_unavailable",
                    string.Empty,
                    _control?.BaseUrl ?? MinecraftAgentBridgeSnapshot.Stopped.BaseUrl,
                    string.Empty,
                    exception.Message));
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        BridgeControl? control = LoadControl();
        if (control is null)
        {
            CancelDirectedChat();
            _control = null;
            _observedProcessId = null;
            _lastEventId = 0;
            Publish(MinecraftAgentBridgeSnapshot.Stopped);
            return;
        }

        bool newBridgeProcess = _observedProcessId != control.ProcessId;
        _control = control;
        long requestedEventId = newBridgeProcess ? 0 : _lastEventId;
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, $"api/state?sinceEventId={requestedEventId}", null, control);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement state = document.RootElement.GetProperty("state");
        string status = ReadString(state, "status");
        bool connected = ReadBoolean(state, "connected");
        string lastError = ReadString(state, "lastError");
        string botUsername = state.TryGetProperty("bot", out JsonElement bot) && bot.ValueKind == JsonValueKind.Object
            ? ReadString(bot, "username")
            : string.Empty;
        string worldSummary = BuildWorldSummary(state);

        Dictionary<string, int> inventory = new(StringComparer.Ordinal);
        if (state.TryGetProperty("inventory", out JsonElement inventoryList) && inventoryList.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in inventoryList.EnumerateArray())
            {
                string name = ReadString(item, "technicalName");
                if (name.Length > 0 && item.TryGetProperty("count", out JsonElement count) && count.TryGetInt32(out int amount))
                    inventory[name] = inventory.GetValueOrDefault(name) + amount;
            }
        }
        List<MinecraftPlayerSighting> players = [];
        if (state.TryGetProperty("nearbyPlayers", out JsonElement playerList) && playerList.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement player in playerList.EnumerateArray())
            {
                JsonElement position = player.TryGetProperty("position", out JsonElement p) && p.ValueKind == JsonValueKind.Object ? p : default;
                players.Add(new MinecraftPlayerSighting(
                    ReadString(player, "username"),
                    ReadNullableDouble(player, "distance"),
                    position.ValueKind == JsonValueKind.Object ? ReadNullableDouble(position, "x") : null,
                    position.ValueKind == JsonValueKind.Object ? ReadNullableDouble(position, "y") : null,
                    position.ValueKind == JsonValueKind.Object ? ReadNullableDouble(position, "z") : null));
            }
        }
        bool busy = state.TryGetProperty("currentAction", out JsonElement currentAction) && currentAction.ValueKind == JsonValueKind.Object;
        string owner = state.TryGetProperty("teammate", out JsonElement teammate) && teammate.ValueKind == JsonValueKind.Object
            ? ReadString(teammate, "owner")
            : string.Empty;
        Publish(new MinecraftAgentBridgeSnapshot(true, connected, status, botUsername, control.BaseUrl, worldSummary, lastError)
        {
            DeveloperMode = ReadBoolean(state, "developerMode"),
            Busy = busy,
            CurrentTask = busy ? $"{ReadString(currentAction, "type")} {ReadString(currentAction, "phase")}".Trim() : string.Empty,
            Inventory = inventory,
            Owner = owner.Length > 0 ? owner : players.Where(item => item.Distance is not null).OrderBy(item => item.Distance).Select(item => item.Username).FirstOrDefault() ?? string.Empty,
            Players = players,
        });
        JsonElement events = state.TryGetProperty("events", out JsonElement eventList) ? eventList : default;
        long newestEventId = events.ValueKind == JsonValueKind.Array
            ? events.EnumerateArray().Select(item => ReadInt64(item, "id")).DefaultIfEmpty(0).Max()
            : 0;
        if (newBridgeProcess)
        {
            CancelDirectedChat();
            _observedProcessId = control.ProcessId;
            _lastEventId = state.TryGetProperty("eventCursor", out JsonElement cursor) && cursor.ValueKind == JsonValueKind.Object
                ? Math.Max(newestEventId, ReadInt64(cursor, "latestEventId"))
                : newestEventId;
            return;
        }
        if (events.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement item in events.EnumerateArray().OrderBy(item => ReadInt64(item, "id")))
        {
            long eventId = ReadInt64(item, "id");
            if (eventId <= _lastEventId)
                continue;
            _lastEventId = eventId;
            string type = ReadString(item, "type");
            DateTimeOffset at = DateTimeOffset.TryParse(ReadString(item, "at"), out DateTimeOffset parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            if (type.StartsWith("task_", StringComparison.Ordinal) &&
                item.TryGetProperty("data", out JsonElement taskData) &&
                taskData.ValueKind == JsonValueKind.Object &&
                _onTaskEvent is not null)
            {
                try
                {
                    await _onTaskEvent(new MinecraftAgentTaskEvent(
                        eventId,
                        type,
                        ReadString(taskData, "goalId"),
                        ReadString(taskData, "taskId"),
                        ReadString(taskData, "stepId"),
                        ReadString(taskData, "skill"),
                        ReadString(taskData, "status"),
                        ReadString(taskData, "code"),
                        ReadString(item, "message"),
                        ReadBoolean(taskData, "retryable"),
                        at), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"Minecraft task event failed: {exception}");
                }
                continue;
            }
            if (type == "teammate" &&
                item.TryGetProperty("data", out JsonElement teammateData) &&
                teammateData.ValueKind == JsonValueKind.Object)
            {
                TeammateEvent?.Invoke(this, new MinecraftTeammateEvent(
                    eventId,
                    ReadString(teammateData, "kind"),
                    ReadString(teammateData, "priority"),
                    ReadString(item, "message"),
                    at));
                continue;
            }
            if (type is not ("chat" or "whisper") ||
                !item.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Object)
                continue;
            string username = ReadString(data, "username");
            string message = ReadString(data, "message");
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(message))
                continue;
            bool whisper = type == "whisper";
            string? directedMessage = ExtractDirectedMessage(message, botUsername, whisper);
            if (string.IsNullOrWhiteSpace(directedMessage))
                continue;
            DispatchDirectedChat(new MinecraftDirectedChat(eventId, username, directedMessage, whisper, at), cancellationToken);
        }
    }

    // Polling must never wait for model generation. A newer directed message
    // supersedes pending language processing, so stop cannot queue behind it.
    private void DispatchDirectedChat(MinecraftDirectedChat chat, CancellationToken cancellationToken)
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate)
        {
            _chatCancellation?.Cancel();
            _chatCancellation = source;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                source.Token.ThrowIfCancellationRequested();
                await _onDirectedChat(chat, source.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception exception) { Debug.WriteLine($"Minecraft directed chat failed: {exception}"); }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_chatCancellation, source)) _chatCancellation = null;
                    source.Dispose();
                }
            }
        });
    }

    private void CancelDirectedChat()
    {
        lock (_gate) _chatCancellation?.Cancel();
    }

    private string? ExtractDirectedMessage(string rawMessage, string botUsername, bool whisper)
    {
        string message = rawMessage.Trim();
        if (whisper)
            return message;
        IEnumerable<string> aliases = _characterAliases.Prepend(botUsername).Where(value => !string.IsNullOrWhiteSpace(value));
        foreach (string alias in aliases.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (string prefix in new[] { $"@{alias}", alias })
            {
                if (!message.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string remainder = message[prefix.Length..].TrimStart(' ', '\t', ':', '：', ',', '，');
                return remainder.Length > 0 ? remainder : null;
            }
        }
        return null;
    }

    private async Task PostAsync(string relativePath, JsonObject body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BridgeControl control = _control ?? throw new InvalidOperationException("Minecraft Agent Bridge is not running.");
        using HttpRequestMessage request = CreateRequest(HttpMethod.Post, relativePath, body, control);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(responseText);
                string error = ReadString(document.RootElement, "error");
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? response.ReasonPhrase : error);
            }
            catch (JsonException)
            {
                response.EnsureSuccessStatusCode();
            }
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, JsonObject? body, BridgeControl control)
    {
        Uri uri = new(new Uri(control.BaseUrl, UriKind.Absolute), relativePath);
        HttpRequestMessage request = new(method, uri);
        request.Headers.Add("X-Bridge-Token", control.Token);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    private BridgeControl? LoadControl()
    {
        if (!File.Exists(_controlFilePath))
            return null;
        using FileStream stream = new(_controlFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        string baseUrl = ReadString(root, "baseUrl");
        string token = ReadString(root, "token");
        int processId = (int)ReadInt64(root, "processId");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidDataException("Minecraft bridge control file contains a non-loopback URL.");
        if (token.Length < 32 || processId <= 0)
            throw new InvalidDataException("Minecraft bridge control file is incomplete.");
        return new BridgeControl(uri.ToString(), token, processId);
    }

    private void Publish(MinecraftAgentBridgeSnapshot snapshot)
    {
        bool changed;
        lock (_gate)
        {
            changed = _snapshot != snapshot;
            _snapshot = snapshot;
        }
        if (changed)
            SnapshotChanged?.Invoke(this, snapshot);
    }

    private static IReadOnlyList<string> SplitChat(string text, int maximumCharacters)
    {
        string normalized = string.Join(' ', text.Replace('\0', ' ').Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (normalized.StartsWith('/'))
            normalized = $"／{normalized[1..]}";
        List<string> result = [];
        while (normalized.Length > maximumCharacters)
        {
            int split = normalized.LastIndexOfAny(['。', '！', '？', '，', ' ', '.', '!', '?', ','], maximumCharacters - 1);
            if (split < maximumCharacters / 2)
                split = maximumCharacters;
            result.Add(normalized[..split].Trim());
            normalized = normalized[split..].TrimStart();
        }
        if (normalized.Length > 0)
            result.Add(normalized);
        return result;
    }

    private static string[] BuildAliases(string displayName) => displayName switch
    {
        "三月七" => ["三月七", "三月", "小三月", "March7", "March7_AI"],
        "流萤" => ["流萤", "Firefly", "Firefly_AI"],
        _ => [displayName],
    };

    private static double? ReadNullableDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
            ? number
            : null;

    private static string BuildWorldSummary(JsonElement state)
    {
        List<string> parts = [];
        if (state.TryGetProperty("bot", out JsonElement bot) && bot.ValueKind == JsonValueKind.Object)
        {
            string dimension = ReadString(bot, "dimension");
            string health = ReadNumberText(bot, "health");
            string food = ReadNumberText(bot, "food");
            string position = bot.TryGetProperty("position", out JsonElement positionElement) && positionElement.ValueKind == JsonValueKind.Object
                ? $"({ReadNumberText(positionElement, "x")}, {ReadNumberText(positionElement, "y")}, {ReadNumberText(positionElement, "z")})"
                : "未知";
            parts.Add($"位置 {position}，维度 {dimension}，生命 {health}，饱食 {food}");
        }
        if (state.TryGetProperty("currentAction", out JsonElement action) && action.ValueKind == JsonValueKind.Object)
        {
            parts.Add($"当前任务 {ReadString(action, "type")} / {ReadString(action, "phase")}".TrimEnd(' ', '/'));
        }
        if (state.TryGetProperty("inventory", out JsonElement inventory) && inventory.ValueKind == JsonValueKind.Array)
        {
            string items = string.Join("、", inventory.EnumerateArray().Take(20).Select(item =>
                $"{ReadString(item, "technicalName")}×{ReadNumberText(item, "count")}"));
            parts.Add(string.IsNullOrWhiteSpace(items) ? "背包为空" : $"背包：{items}");
        }
        if (state.TryGetProperty("world", out JsonElement world) && world.ValueKind == JsonValueKind.Object)
        {
            if (world.TryGetProperty("selfDefense", out JsonElement defense) && defense.ValueKind == JsonValueKind.Object)
                parts.Add($"常驻自卫 {(defense.TryGetProperty("enabled", out JsonElement defenseEnabled) && defenseEnabled.ValueKind == JsonValueKind.True ? "开启" : "关闭")}");
            if (world.TryGetProperty("nearbyResources", out JsonElement resources) && resources.ValueKind == JsonValueKind.Array)
            {
                string values = string.Join("、", resources.EnumerateArray().Take(16).Select(item =>
                    $"{ReadString(item, "name")}×{ReadNumberText(item, "count")}"));
                if (!string.IsNullOrWhiteSpace(values)) parts.Add($"附近资源：{values}");
            }
            if (world.TryGetProperty("nearbyHostiles", out JsonElement hostiles) && hostiles.ValueKind == JsonValueKind.Array)
            {
                string values = string.Join("、", hostiles.EnumerateArray().Take(12).Select(item =>
                    $"{ReadString(item, "name")}({ReadNumberText(item, "distance")}格)"));
                parts.Add(string.IsNullOrWhiteSpace(values) ? "附近没有识别到敌对生物" : $"附近敌对生物：{values}");
            }
        }
        if (state.TryGetProperty("skillCatalog", out JsonElement skills) && skills.ValueKind == JsonValueKind.Array)
        {
            string values = string.Join("、", skills.EnumerateArray().Take(20).Select(item => ReadString(item, "id"))
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (!string.IsNullOrWhiteSpace(values))
                parts.Add($"当前可用技能：{values}");
        }
        return string.Join("；", parts).Replace('\0', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string ReadNumberText(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText()
            : "?";

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True;

    private static long ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetInt64(out long result) ? result : 0;

    public void Dispose()
    {
        _lifetimeCancellation.Cancel();
        _httpClient.Dispose();
        _lifetimeCancellation.Dispose();
    }

    private sealed record BridgeControl(string BaseUrl, string Token, int ProcessId);
}
