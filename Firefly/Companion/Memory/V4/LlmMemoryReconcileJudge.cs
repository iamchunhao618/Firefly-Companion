using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Firefly.Companion.LLM;

namespace Firefly.Companion.Memory.V4;

/// <summary>
/// Mem0-style write decision for ambiguous candidates, using the configured
/// fast LLM (DeepSeek by default). Only called when a candidate has close
/// neighbours, so most turns cost nothing extra.
/// </summary>
internal sealed class LlmMemoryReconcileJudge : IMemoryReconcileJudge
{
    private readonly ILLMProvider _llm;

    public LlmMemoryReconcileJudge(ILLMProvider llm) => _llm = llm;

    public async Task<MemoryReconcileDecision?> DecideAsync(
        string candidate,
        IReadOnlyList<MemoryNode> similar,
        CancellationToken cancellationToken)
    {
        StringBuilder existing = new();
        for (int i = 0; i < similar.Count; i++)
            existing.AppendLine($"[{i + 1}] ({similar[i].Kind}) {similar[i].Content}");
        List<ChatMessage> messages =
        [
            new("system", """
                你是长期记忆整理器，只输出一行 JSON，不要解释。
                给定一条新的候选记忆和几条已有记忆，选择一个操作：
                - ADD：新信息，与已有记忆都不同，应新增；
                - UPDATE：新信息更新或更正了某条已有记忆（例如换了工作、改了偏好），target 填被更新的编号；
                - INVALIDATE：新信息表明某条已有记忆不再成立，但新信息本身不值得存，target 填编号；
                - NOOP：已有记忆已经包含这条信息，target 填最接近的编号。
                输出格式：{"op":"ADD|UPDATE|INVALIDATE|NOOP","target":编号或null,"reason":"十个字以内"}
                """),
            new("user", $"候选记忆：{candidate}\n已有记忆：\n{existing}"),
        ];
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        StringBuilder reply = new();
        await foreach (string token in _llm.StreamChatAsync(messages, timeout.Token))
            reply.Append(token);

        string text = reply.ToString();
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;
        using JsonDocument json = JsonDocument.Parse(text[start..(end + 1)]);
        JsonElement root = json.RootElement;
        string op = root.TryGetProperty("op", out JsonElement opElement) ? opElement.GetString() ?? "" : "";
        int? target = root.TryGetProperty("target", out JsonElement targetElement) && targetElement.ValueKind == JsonValueKind.Number
            ? targetElement.GetInt32()
            : null;
        string reason = root.TryGetProperty("reason", out JsonElement reasonElement) ? reasonElement.GetString() ?? "" : "";
        string? targetId = target is int index && index >= 1 && index <= similar.Count ? similar[index - 1].Id : null;
        MemoryReconcileOperation? operation = op.ToUpperInvariant() switch
        {
            "ADD" => MemoryReconcileOperation.Add,
            "UPDATE" => MemoryReconcileOperation.Update,
            "INVALIDATE" => MemoryReconcileOperation.Invalidate,
            "NOOP" => MemoryReconcileOperation.Noop,
            _ => null,
        };
        if (operation is null || (operation != MemoryReconcileOperation.Add && targetId is null))
            return null;
        return new MemoryReconcileDecision(operation.Value, targetId, "llm: " + reason);
    }
}
