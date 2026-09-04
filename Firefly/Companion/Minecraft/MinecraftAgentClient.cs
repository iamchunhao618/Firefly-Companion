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

internal sealed record MinecraftAgentBridgeSnapshot(
    bool BridgeRunning,
    bool Connected,
    string Status,
    string BotUsername,
    string BaseUrl,
    string WorldSummary,
    string LastError)
{
    public static MinecraftAgentBridgeSnapshot Stopped { get; } =
        new(false, false, "bridge_not_running", string.Empty, "http://127.0.0.1:31877/", string.Empty, string.Empty);
}

internal sealed class MinecraftAgentClient : IDisposable
{
    private readonly string _controlFilePath;
    private readonly string[] _characterAliases;
    private readonly Func<MinecraftDirectedChat, CancellationToken, Task> _onDirectedChat;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly object _gate = new();
    private Task? _pollTask;
    private BridgeControl? _control;
    private int? _observedProcessId;
    private long _lastEventId;
    private MinecraftAgentBridgeSnapshot _snapshot = MinecraftAgentBridgeSnapshot.Stopped;

    public MinecraftAgentClient(
        string projectRoot,
        string characterDisplayName,
        Func<MinecraftDirectedChat, CancellationToken, Task> onDirectedChat)
    {
        _controlFilePath = Path.Combine(projectRoot, ".runtime", "minecraft-agent-bridge", "control.json");
        _characterAliases = BuildAliases(characterDisplayName);
        _onDirectedChat = onDirectedChat;
        _httpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
    }

    public event EventHandler<MinecraftAgentBridgeSnapshot>? SnapshotChanged;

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
        if (action is not ("collect" or "craft" or "equip_best" or "attack_hostile" or "guard" or "set_auto_eat"))
            throw new ArgumentOutOfRangeException(nameof(action), "Minecraft Green action is not allowlisted.");
        JsonObject body = new() { ["type"] = action };
        foreach ((string key, JsonNode? value) in arguments)
            body[key] = value?.DeepClone();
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
                    File.Exists(_controlFilePath),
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
            _control = null;
            _observedProcessId = null;
            _lastEventId = 0;
            Publish(MinecraftAgentBridgeSnapshot.Stopped);
            return;
        }

        bool newBridgeProcess = _observedProcessId != control.ProcessId;
        _control = control;
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, "api/state", null, control);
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

        Publish(new MinecraftAgentBridgeSnapshot(true, connected, status, botUsername, control.BaseUrl, worldSummary, lastError));
        JsonElement events = state.TryGetProperty("events", out JsonElement eventList) ? eventList : default;
        long newestEventId = events.ValueKind == JsonValueKind.Array
            ? events.EnumerateArray().Select(item => ReadInt64(item, "id")).DefaultIfEmpty(0).Max()
            : 0;
        if (newBridgeProcess)
        {
            _observedProcessId = control.ProcessId;
            _lastEventId = newestEventId;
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
            if (type is not ("chat" or "whisper") ||
                !item.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string username = ReadString(data, "username");
            string message = ReadString(data, "message");
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(message))
                continue;
            bool whisper = type == "whisper";
            string? directedMessage = ExtractDirectedMessage(message, botUsername, whisper);
            if (string.IsNullOrWhiteSpace(directedMessage))
                continue;
            DateTimeOffset at = DateTimeOffset.TryParse(ReadString(item, "at"), out DateTimeOffset parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            try
            {
                await _onDirectedChat(
                    new MinecraftDirectedChat(eventId, username, directedMessage, whisper, at),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Minecraft directed chat failed: {exception}");
            }
        }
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
