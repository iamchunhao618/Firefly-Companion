using System.Collections.Generic;
using System.Threading;

namespace Firefly.Companion.LLM;

internal sealed record ChatMessage(string Role, string Content);

internal interface ILLMProvider
{
    IAsyncEnumerable<string> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken);
}
