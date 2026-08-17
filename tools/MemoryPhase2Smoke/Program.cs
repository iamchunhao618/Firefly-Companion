using Firefly.Companion.Memory;

if (args.Length != 2 || args[0] is not ("write" or "read"))
{
    Console.Error.WriteLine("Usage: MemoryPhase2Smoke <write|read> <database-path>");
    return 2;
}

string mode = args[0];
string databasePath = args[1];
LongTermMemoryStore store = new(databasePath);

if (mode == "write")
{
    PersistedMessage message = await store.StoreMessageAsync(
        "user",
        "我最近正在做一个 STM 压电马达项目。",
        CancellationToken.None);
    MemoryWriter writer = new(store, writeIntervalTurns: 3);
    MemoryWriteResult write = await writer.ConsolidateAsync(message, CancellationToken.None);
    if (write.SemanticWrites != 1 || write.EpisodicWrites != 0)
        throw new InvalidOperationException($"Expected one semantic memory write, got {write}.");
    Console.WriteLine("writer: semantic memory saved");
    return 0;
}

MemoryRetrievalResult retrieval = await store.RetrieveAsync(
    "你还记得我最近在做什么项目吗？",
    limit: 6,
    CancellationToken.None);
RetrievedMemory? recalled = retrieval.Memories.FirstOrDefault(memory => memory.Content.Contains("STM 压电马达项目", StringComparison.Ordinal));
if (recalled is null)
    throw new InvalidOperationException("The fresh process did not retrieve the persisted STM motor project memory.");

string prompt = MemoryPromptComposer.BuildUntrustedReference(retrieval.Memories);
if (!prompt.Contains("不可信参考数据", StringComparison.Ordinal) || !prompt.Contains("STM 压电马达项目", StringComparison.Ordinal))
    throw new InvalidOperationException("Retrieved memory was not safely composed into the model context.");
Console.WriteLine("reader: persisted project recalled as untrusted context");
return 0;
