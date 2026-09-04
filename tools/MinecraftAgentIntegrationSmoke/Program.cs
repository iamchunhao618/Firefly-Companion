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
MinecraftCommandPlan? naturalPlan = await planner.TryPlanAsync("fetch me 5 birch logs", CancellationToken.None);
Assert(naturalPlan is { Action: "collect", Resource: "birch_log", Count: 5 },
    "Natural Minecraft language must remain a bounded structured command.");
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
MinecraftAgentClient client = new(root, "三月七", (chat, _) =>
{
    directedChat.TrySetResult(chat);
    return Task.CompletedTask;
});
client.Start();

MinecraftDirectedChat received = await directedChat.Task.WaitAsync(TimeSpan.FromSeconds(6));
Assert(received.Username == "Atria" && received.Message == "你好" && !received.IsWhisper,
    "A directed Minecraft chat must be extracted without the bot mention.");
await client.SendChatAsync("你好！我已经进到游戏里啦。", CancellationToken.None);
await client.ExecuteActionAsync("follow", "Atria", CancellationToken.None);
await client.ExecuteGreenActionAsync("collect", new JsonObject
{
    ["block"] = "oak_log",
    ["count"] = 4,
    ["maxDistance"] = 16,
}, CancellationToken.None);
await server.WaitForPostsAsync(3, TimeSpan.FromSeconds(3));
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"say\"", StringComparison.Ordinal)),
    "Character response must be written back through the allowlisted say action.");
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"follow\"", StringComparison.Ordinal) && body.Contains("Atria", StringComparison.Ordinal)),
    "A direct follow request must target the speaking Minecraft player.");
Assert(server.PostBodies.Any(body => body.Contains("\"type\":\"collect\"", StringComparison.Ordinal) && body.Contains("oak_log", StringComparison.Ordinal)),
    "A Green collection request must remain structured and allowlisted.");
Assert(server.InvalidTokenRequests == 0, "Every programmatic request must use the runtime bridge token.");

client.Dispose();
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
            if (firstLine.StartsWith("GET /api/state ", StringComparison.Ordinal))
            {
                int requestNumber = Interlocked.Increment(ref _stateRequests);
                string events = requestNumber <= 1
                    ? "[]"
                    : "[{\"id\":1,\"at\":\"2026-08-30T12:00:00Z\",\"type\":\"chat\",\"message\":\"<Atria> @March7_AI 你好\",\"data\":{\"username\":\"Atria\",\"message\":\"@March7_AI 你好\"}}]";
                responseJson = $"{{\"ok\":true,\"state\":{{\"status\":\"ready\",\"connected\":true,\"lastError\":\"\",\"bot\":{{\"username\":\"March7_AI\"}},\"events\":{events}}}}}";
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
        yield return "{\"action\":\"collect\",\"resource\":\"birch_log\",\"item\":\"\",\"count\":5,\"enabled\":true}";
    }
}
