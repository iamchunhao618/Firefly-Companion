using Firefly.Companion.Memory;
using Microsoft.Data.Sqlite;

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: MemoryIntegrityRepair <firefly-memory.sqlite3>");
    return 2;
}

string databasePath = Path.GetFullPath(args[0]);
if (!File.Exists(databasePath))
{
    Console.Error.WriteLine($"database not found: {databasePath}");
    return 2;
}

string backupDirectory = Path.Combine(Path.GetDirectoryName(databasePath)!, "backups");
Directory.CreateDirectory(backupDirectory);
string backupPath = Path.Combine(
    backupDirectory,
    $"{Path.GetFileNameWithoutExtension(databasePath)}-pre-memory-v3-{DateTime.Now:yyyyMMdd-HHmmss}.sqlite3");

await using (SqliteConnection source = new($"Data Source={databasePath};Mode=ReadOnly"))
await using (SqliteConnection destination = new($"Data Source={backupPath};Mode=ReadWriteCreate"))
{
    await source.OpenAsync();
    await destination.OpenAsync();
    source.BackupDatabase(destination);
}

using LongTermMemoryStore store = new(databasePath);
MemoryIntegrityReport report = await new MemoryIntegrityService(store)
    .RunOnceAsync(CancellationToken.None);
MemoryRetrievalResult preferenceRecall = await store.RetrieveAsync(
    "你知道我喜欢喝什么吗？",
    4,
    CancellationToken.None);
MemoryRetrievalResult unrelatedRecall = await store.RetrieveAsync(
    "明天的天气和气温怎么样？",
    4,
    CancellationToken.None);

Console.WriteLine($"backup={backupPath}");
Console.WriteLine($"already_applied={report.AlreadyApplied}");
Console.WriteLine($"messages_scanned={report.MessagesScanned}");
Console.WriteLine($"invalid_episodic_removed={report.InvalidEpisodicRemoved}");
Console.WriteLine($"semantic_facts_recovered={report.SemanticFactsRecovered}");
Console.WriteLine($"episodic_events_recovered={report.EpisodicEventsRecovered}");
Console.WriteLine($"preference_recall_ok={preferenceRecall.Memories.Any(item => item.Content.Contains("冰美式", StringComparison.Ordinal))}");
Console.WriteLine($"unrelated_recall_count={unrelatedRecall.Memories.Count}");
return 0;
