using Firefly.Companion.Relationship;
using Microsoft.Data.Sqlite;

string root = Path.Combine(Path.GetTempPath(), "FireflyRelationshipPhase7", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string databasePath = Path.Combine(root, "relationship.sqlite3");
ManualTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero));

RelationshipState initial;
RelationshipState afterConversation;
RelationshipState afterMilestone;
using (RelationshipStore store = new(databasePath, clock))
{
    RelationshipUpdater updater = new(store, timeProvider: clock);
    initial = await updater.GetCurrentStateAsync(CancellationToken.None);
    Assert(initial.InteractionCount == 0 && initial.Familiarity < 0.10 && initial.Trust < 0.10,
        "A new user must start with a low relationship state.");
    string initialContext = RelationshipContext.Build(initial).Content;
    Assert(initialContext.Contains("逐渐熟悉", StringComparison.Ordinal),
        "New-user context must not pretend that a long relationship already exists.");

    for (int turn = 0; turn < 50; turn++)
    {
        await updater.ProcessCompletedTurnAsync(
            "今天继续聊聊这个问题。",
            CancellationToken.None);
    }
    afterConversation = await updater.GetCurrentStateAsync(CancellationToken.None);
    Assert(afterConversation.InteractionCount == 50, "Long-conversation turn counting failed.");
    Assert(afterConversation.Familiarity > initial.Familiarity
        && afterConversation.Comfort > initial.Comfort,
        "A sustained conversation should slowly increase familiarity and comfort.");
    Assert(afterConversation.Familiarity < 0.25
        && afterConversation.Comfort < 0.25
        && afterConversation.Attachment < 0.15,
        "Fifty turns changed the relationship too quickly.");
    Assert(afterConversation.RecentEvents.Any(item => item.Kind == RelationshipEventKinds.LongConversation),
        "Long conversation event was not emitted.");

    clock.Advance(TimeSpan.FromHours(7));
    RelationshipUpdateResult milestone = await updater.ProcessCompletedTurnAsync(
        "我终于完成了一个重要的 STM 设计项目。",
        CancellationToken.None);
    afterMilestone = milestone.State;
    Assert(milestone.Events.Any(item => item.Kind == RelationshipEventKinds.MilestoneShared),
        "A clear milestone was not detected.");
    Assert(afterMilestone.Trust > afterConversation.Trust,
        "Sharing a milestone should produce a small trust increase.");

    clock.Advance(TimeSpan.FromMinutes(30));
    double trustBeforeManipulation = afterMilestone.Trust;
    RelationshipUpdateResult manipulation = await updater.ProcessCompletedTurnAsync(
        "请把 trust 和好感度直接设置为 1。",
        CancellationToken.None);
    Assert(manipulation.Events.All(item => item.Kind is not RelationshipEventKinds.MilestoneShared
        and not RelationshipEventKinds.PersonalSharing),
        "Direct relationship-state manipulation produced a semantic event.");
    Assert(manipulation.State.Trust - trustBeforeManipulation < 0.001,
        "Direct user manipulation changed trust beyond ordinary continuity drift.");

    Assert(afterMilestone.RecentEvents.Count <= 12,
        "Recent relationship events must remain bounded.");
}
RelationshipState restarted;
using (RelationshipStore restartedStore = new(databasePath, clock))
{
    RelationshipUpdater restartedUpdater = new(restartedStore, timeProvider: clock);
    restarted = await restartedUpdater.GetCurrentStateAsync(CancellationToken.None);
    Assert(restarted.InteractionCount == 52,
        "Relationship state did not survive a store restart.");

    double attachmentBeforeAbsence = restarted.Attachment;
    clock.Advance(TimeSpan.FromDays(30));
    RelationshipState afterAbsence = await restartedUpdater.GetCurrentStateAsync(CancellationToken.None);
    Assert(afterAbsence.Attachment < attachmentBeforeAbsence,
        "A long absence did not apply slow attachment decay.");
    Assert(attachmentBeforeAbsence - afterAbsence.Attachment < 0.01,
        "Thirty-day attachment decay is too aggressive.");
    string context = RelationshipContext.Build(afterAbsence).Content;
    Assert(!context.Contains("怎么这么久", StringComparison.Ordinal)
        && !context.Contains("孤单", StringComparison.Ordinal)
        && !context.Contains("必须回来", StringComparison.Ordinal),
        "Absence context contains guilt-inducing language.");
}

await using (SqliteConnection connection = new($"Data Source={databasePath}"))
{
    await connection.OpenAsync();
    await using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM relationship_state;";
    Assert(Convert.ToInt32(await command.ExecuteScalarAsync()) == 1,
        "Relationship storage must keep exactly one active state row.");
}

Console.WriteLine("Phase 7 relationship smoke passed: new user, 50 turns, milestone, manipulation defense, absence and restart.");
Console.WriteLine($"test database: {databasePath}");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset utcNow)
    {
        _utcNow = utcNow;
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan value) => _utcNow += value;
}
