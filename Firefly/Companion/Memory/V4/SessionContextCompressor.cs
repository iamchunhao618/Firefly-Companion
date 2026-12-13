using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Firefly.Companion.LLM;

namespace Firefly.Companion.Memory.V4;

/// <summary>
/// Folds the oldest turns of the working context into a rolling summary.
/// The prompt forbids free invention: only what was actually said.
/// </summary>
internal sealed class SessionContextCompressor
{
    private readonly ILLMProvider _llm;

    public SessionContextCompressor(ILLMProvider llm) => _llm = llm;

    public async Task<string> SummarizeAsync(
        string previousSummary,
        IReadOnlyList<ChatMessage> turns,
        string characterName,
        CancellationToken cancellationToken)
    {
        StringBuilder transcript = new();
        foreach (ChatMessage turn in turns)
            transcript.AppendLine($"{(turn.Role == "user" ? "用户" : characterName)}：{turn.Content}");
        List<ChatMessage> messages =
        [
            new("system", $$"""
                你在为桌面伙伴「{{characterName}}」整理本次会话较早部分的摘要，供之后的对话参考。
                规则：只写对话里真实出现过的内容，不推测、不补充、不评价；保留称呼、约定、
                用户提到的具体事实和情绪、正在进行的话题与未完成的事；省略寒暄。
                用第三人称（「用户」「{{characterName}}」），不超过 300 字，不用 Markdown。
                如果已有摘要，把新内容合并进去，删除已经不重要的细节。
                """),
            new("user", $"已有摘要：{(string.IsNullOrWhiteSpace(previousSummary) ? "（无）" : previousSummary)}\n\n需要并入的较早对话：\n{transcript}"),
        ];
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        StringBuilder reply = new();
        await foreach (string token in _llm.StreamChatAsync(messages, timeout.Token))
            reply.Append(token);
        string summary = reply.ToString().Trim();
        return summary.Length > 600 ? summary[..600] : summary;
    }
}
