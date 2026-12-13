using Firefly.Companion.Minecraft;
using Firefly.Companion.LLM;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

string root = Path.Combine(Path.GetTempPath(), "FireflyMinecraftIntegration", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, ".runtime", "minecraft-agent-bridge"));
MinecraftNaturalLanguageCommandPlanner planner = new(new FakePlannerProvider());
MinecraftGoalPlan? fastPlan = MinecraftFastGoalParser.TryParse("make a crafting table and place it down near me", "Atria");
Assert(fastPlan is { Steps.Count: 2 } &&
       fastPlan.Steps[0].Skill == "craft" &&
       fastPlan.Steps[1].Skill == "place_workstation",
    "Common craft-and-place language must use the immediate bounded plan path.");
MinecraftGoalPlan? fastCollection = MinecraftFastGoalParser.TryParse("mine 5 dirt for me", "Atria");
Assert(fastCollection is { Steps.Count: 1 } &&
       fastCollection.Steps[0].Skill == "collect" &&
       fastCollection.Steps[0].Arguments["block"]?.GetValue<string>() == "dirt" &&
       fastCollection.Steps[0].Arguments["count"]?.GetValue<int>() == 5,
    "Common collection language must use the immediate bounded plan path.");
MinecraftGoalPlan? naturalPlan = await planner.TryPlanAsync("fetch me 5 birch logs", "背包为空", "Atria", CancellationToken.None);
MinecraftGoalPlan? shovelPlan = MinecraftFastGoalParser.TryParse("make yourself a wooden shovel and mine 10 sands", "Atria", true);
Assert(shovelPlan is { Steps.Count: 2 } && shovelPlan.Steps[0].Arguments["item"]?.GetValue<string>() == "wooden_shovel" &&
       shovelPlan.Steps[0].Arguments["count"]?.GetValue<int>() == 1 && shovelPlan.Steps[1].Arguments["count"]?.GetValue<int>() == 10,
    "Craft-and-collect must preserve both operations and their separate quantities without a model call.");
Assert(MinecraftFastGoalParser.TryParse("defend yourself", "Atria") is { Steps.Count: 1 } selfDefense && selfDefense.Steps[0].Skill == "set_self_defense" && selfDefense.Steps[0].Arguments["enabled"]?.GetValue<bool>() == true,
    "Self defense must not wait for the language model or require a current enemy.");
Assert(MinecraftFastGoalParser.TryParse("关闭自卫", "Atria")?.Steps[0].Arguments["enabled"]?.GetValue<bool>() == false,
    "Disabling defense must not accidentally enable it or stop the foreground task.");
Assert(MinecraftFastGoalParser.TryParse("保护自己然后采集5个白桦原木", "Atria", true) is { Steps.Count: 2 } defensePlan && defensePlan.Steps[0].Skill == "set_self_defense" && defensePlan.Steps[1].Skill == "collect",
    "Defense can be configured before a collection step without becoming a perpetual foreground task.");
Assert(MinecraftFastGoalParser.TryParse("place a crafting table", "Atria") is { Steps.Count: 1 } placement && placement.Steps[0].Skill == "place_workstation",
    "The word crafting must not be mistaken for the verb craft.");
Assert(MinecraftFastGoalParser.TryParse("don't follow me", "Atria") is null, "Negative commands must not execute the positive action.");
Assert(MinecraftFastGoalParser.TryParse("make a wooden axe and give it to me", "Atria")?.RequiresClarification == true,
    "Disabled delivery must be explained, not silently omitted.");
Assert(MinecraftFastGoalParser.TryParse("make a wooden axe and give it to me", "Atria", true) is { Steps.Count: 2 } delivery && delivery.Steps[1].Skill == "give_item",
    "Developer craft-and-give must preserve both requested operations.");
Assert(MinecraftFastGoalParser.TryParse("collect 128 oak logs", "Atria", true)?.Steps[0].Arguments["count"]?.GetValue<int>() == 128,
    "Developer collection count must survive local parsing.");
Assert(naturalPlan is { Intent: "execute", Steps.Count: 1 } &&
       naturalPlan.Steps[0].Skill == "collect" &&
       naturalPlan.Steps[0].Arguments["block"]?.GetValue<string>() == "birch_log" &&
       naturalPlan.Steps[0].Arguments["count"]?.GetValue<int>() == 5,
    "Natural Minecraft language must become a bounded structured goal.");
MinecraftTeammateTalkPolicy talk = new();
DateTimeOffset talkNow = DateTimeOffset.UtcNow;
MinecraftTeammateEvent Teammate(string kind, string priority, double ageSeconds = 0) =>
    new(1, kind, priority, kind, talkNow.AddSeconds(-ageSeconds));
Assert(talk.ShouldSpeak(Teammate("nightfall", "normal"), talkNow), "A first teammate remark is allowed.");
talk.MarkSpoken(talkNow);
Assert(!talk.ShouldSpeak(Teammate("rare_ore", "normal"), talkNow.AddSeconds(10)), "Normal remarks keep a 20-second gap.");
Assert(talk.ShouldSpeak(Teammate("hostile_near_owner", "high"), talkNow.AddSeconds(10)), "Danger to the player may interrupt after 8 seconds.");
Assert(!talk.ShouldSpeak(Teammate("rain_start", "low"), talkNow.AddSeconds(30)), "Low-priority remarks wait for a minute of quiet.");
Assert(!talk.ShouldSpeak(Teammate("owner_hurt", "high", ageSeconds: 30), talkNow.AddSeconds(30)), "A remark about something 30 seconds ago is dropped.");
Assert(!talk.ShouldSpeak(Teammate("autonomy", "normal"), talkNow.AddMinutes(5)), "Toggle notifications are not spoken.");

await using FakeBridgeServer server = new();
await server.StartAsync();
await File.WriteAllTextAsync(
    Path.Combine(root, ".runtime", "minecraft-agent-bridge", "control.json"),
    JsonSerializer.Serialize(new
    {
        baseUrl = server.BaseUrl,
        token = FakeBridgeServer.Token,
        processId = Environment.ProcessId,
        startedAt = DateTimeOffset.UtcNow,
    }));

TaskCompletionSource<MinecraftDirectedChat> directedChat = new(TaskCreationOptions.RunContinuationsAsynchronously);
TaskCompletionSource<MinecraftAgentTaskEvent> taskCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
TaskCompletionSource<bool> chatCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
TaskCompletionSource<bool> stopReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
MinecraftAgentClient client = new(root, "三月七", async (chat, token) =>
{
    if (chat.Message == "stop") { stopReceived.TrySetResult(true); return; }
    directedChat.TrySetResult(chat);
    try { await Task.Delay(Timeout.Infinite, token); }
    catch (OperationCanceledException) { chatCancelled.TrySetResult(true); }
}, (taskEvent, _) =>
{
    if (taskEvent.EventType == "task_completed")
        taskCompleted.TrySetResult(taskEvent);
    return Task.CompletedTask;
});
client.Start();

MinecraftDirectedChat received = await directedChat.Task.WaitAsync(TimeSpan.FromSeconds(6));
Assert(received.Username == "Atria" && received.Message == "你好" && !received.IsWhisper,
    "A directed Minecraft chat must be extracted without the bot mention.");
MinecraftAgentTaskEvent completed = await taskCompleted.Task.WaitAsync(TimeSpan.FromSeconds(6));
Assert(completed.TaskId == "mc-test-1" && completed.Code == "OK",
    "Task completion must be delivered even while a model/chat handler is blocked.");
await stopReceived.Task.WaitAsync(TimeSpan.FromSeconds(4));
await chatCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
Assert(client.Snapshot.DeveloperMode, "The actual bridge mode must propagate to the desktop planner snapshot.");
await client.SendChatAsync("你好！我已经进到游戏里啦。", CancellationToken.None);
await client.ExecuteActionAsync("follow", "Atria", CancellationToken.None);
await client.ExecuteGreenActionAsync("collect", new JsonObject
{
    ["block"] = "oak_log",
    ["count"] = 4,
    ["maxDistance"] = 16,
}, CancellationToken.None);
await client.ExecutePlanAsync(new MinecraftGoalPlan(
    "execute",
    "收集木头并整理装备",
    string.Empty,
    [
        new MinecraftGoalStep("step-1", "collect", new JsonObject { ["block"] = "oak_log", ["count"] = 1, ["maxDistance"] = 16 }),
        new MinecraftGoalStep("step-2", "equip_best", new JsonObject()),
    ]), "Atria", CancellationToken.None);
await server.WaitForPostsAsync(4, TimeSpan.FromSeconds(3));
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"say\"", StringComparison.Ordinal)),
    "Character response must be written back through the allowlisted say action.");
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"follow\"", StringComparison.Ordinal) && body.Contains("Atria", StringComparison.Ordinal)),
    "A direct follow request must target the speaking Minecraft player.");
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"collect\"", StringComparison.Ordinal) && body.Contains("oak_log", StringComparison.Ordinal)),
    "A Green collection request must remain structured and allowlisted.");
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"execute_plan\"", StringComparison.Ordinal) && body.Contains("step-2", StringComparison.Ordinal)),
    "A multi-step goal must be submitted to the bridge as a typed plan.");
Assert(server.InvalidTokenRequests == 0, "Every programmatic request must use the runtime bridge token.");

client.Dispose();
await chatCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

TcpListener unusedPortProbe = new(IPAddress.Loopback, 0);
unusedPortProbe.Start();
int unavailablePort = ((IPEndPoint)unusedPortProbe.LocalEndpoint).Port;
unusedPortProbe.Stop();
await File.WriteAllTextAsync(
    Path.Combine(root, ".runtime", "minecraft-agent-bridge", "control.json"),
    JsonSerializer.Serialize(new
    {
        baseUrl = $"http://127.0.0.1:{unavailablePort}/",
        token = FakeBridgeServer.Token,
        processId = 999999,
        startedAt = DateTimeOffset.UtcNow.AddDays(-1),
    }));
using MinecraftAgentClient staleClient = new(root, "三月七", (_, _) => Task.CompletedTask);
staleClient.Start();
DateTimeOffset staleDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
while (staleClient.Snapshot.Status != "bridge_unavailable" && DateTimeOffset.UtcNow < staleDeadline)
    await Task.Delay(20);
Assert(staleClient.Snapshot.Status == "bridge_unavailable" && !staleClient.Snapshot.BridgeRunning,
    "A stale control file must not make the desktop menu open a dead URL instead of restarting the bridge.");

Directory.Delete(root, recursive: true);
Console.WriteLine("Minecraft Agent integration smoke passed: local control discovery, directed-chat routing, chat reply and allowlisted action.");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed class FakeBridgeServer : IAsyncDisposable
{
    public const string Token = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _loop;
    private int _stateRequests;

    public string BaseUrl { get; private set; } = string.Empty;
    public List<string> PostBodies { get; } = [];
    public int InvalidTokenRequests { get; private set; }

    public Task StartAsync()
    {
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}/";
        _loop = Task.Run(() => RunAsync(_cancellation.Token));
        return Task.CompletedTask;
    }

    public async Task WaitForPostsAsync(int count, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (PostBodies.Count < count && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20);
        if (PostBodies.Count < count)
            throw new TimeoutException($"Expected {count} bridge POSTs, observed {PostBodies.Count}.");
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient socket;
            try { socket = await _listener.AcceptTcpClientAsync(cancellationToken); }
            catch (OperationCanceledException) { break; }
            _ = Task.Run(() => HandleAsync(socket, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleAsync(TcpClient socket, CancellationToken cancellationToken)
    {
        using (socket)
        using (NetworkStream stream = socket.GetStream())
        {
            byte[] buffer = new byte[65536];
            int total = 0;
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
                if (read == 0) return;
                total += read;
                headerEnd = FindHeaderEnd(buffer, total);
            }
            string headers = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            string firstLine = headers.Split("\r\n", StringSplitOptions.None)[0];
            int contentLength = headers.Split("\r\n", StringSplitOptions.None)
                .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(line => int.Parse(line.Split(':', 2)[1].Trim()))
                .FirstOrDefault();
            int bodyStart = headerEnd + 4;
            while (total - bodyStart < contentLength)
                total += await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            string body = contentLength > 0 ? Encoding.UTF8.GetString(buffer, bodyStart, contentLength) : string.Empty;
            bool validToken = headers.Contains($"X-Bridge-Token: {Token}", StringComparison.OrdinalIgnoreCase);
            if (!validToken) InvalidTokenRequests++;

            string responseJson;
            if (firstLine.StartsWith("GET /api/state?", StringComparison.Ordinal) ||
                firstLine.StartsWith("GET /api/state ", StringComparison.Ordinal))
            {
                int requestNumber = Interlocked.Increment(ref _stateRequests);
                string events = requestNumber <= 1
                    ? "[]"
                    : "[{\"id\":1,\"at\":\"2026-08-30T12:00:00Z\",\"type\":\"chat\",\"message\":\"<Atria> @March7_AI 你好\",\"data\":{\"username\":\"Atria\",\"message\":\"@March7_AI 你好\"}},{\"id\":2,\"at\":\"2026-08-30T12:00:01Z\",\"type\":\"task_completed\",\"message\":\"采集完成\",\"data\":{\"schemaVersion\":2,\"goalId\":\"goal-test\",\"taskId\":\"mc-test-1\",\"stepId\":\"step-1\",\"skill\":\"collect\",\"status\":\"succeeded\",\"code\":\"OK\",\"retryable\":false}}]";
                if (requestNumber >= 3)
                    events = events[..^1] + ",{\"id\":3,\"type\":\"chat\",\"data\":{\"username\":\"Atria\",\"message\":\"@March7_AI stop\"}}]";
                responseJson = $"{{\"ok\":true,\"state\":{{\"status\":\"ready\",\"connected\":true,\"developerMode\":true,\"lastError\":\"\",\"bot\":{{\"username\":\"March7_AI\"}},\"events\":{events}}}}}";
            }
            else
            {
                lock (PostBodies) PostBodies.Add(body);
                responseJson = "{\"ok\":true,\"state\":{\"status\":\"ready\",\"connected\":true}}";
            }
            byte[] payload = Encoding.UTF8.GetBytes(responseJson);
            string responseHeaders = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHeaders), cancellationToken);
            await stream.WriteAsync(payload, cancellationToken);
        }
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (int index = 0; index <= length - 4; index++)
        {
            if (buffer[index] == 13 && buffer[index + 1] == 10 && buffer[index + 2] == 13 && buffer[index + 3] == 10)
                return index;
        }
        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _listener.Stop();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _cancellation.Dispose();
    }
}

internal sealed class FakePlannerProvider : ILLMProvider
{
    public async IAsyncEnumerable<string> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return "{\"intent\":\"execute\",\"summary\":\"收集白桦木\",\"clarification\":\"\",\"steps\":[{\"step_id\":\"step-1\",\"skill\":\"collect\",\"args\":{\"block\":\"birch_log\",\"count\":5,\"maxDistance\":16}}]}";
    }
}
