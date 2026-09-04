using Firefly.Companion.Events;
using Firefly.Companion.Memory;
using Firefly.Companion.Relationship;

string tempRoot = Path.Combine(Path.GetTempPath(), $"firefly-phase8-{Guid.NewGuid():N}");
Directory.CreateDirectory(tempRoot);
string database = Path.Combine(tempRoot, "events.sqlite3");

try
{
    DateTimeOffset now = new(2026, 8, 23, 12, 0, 0, TimeSpan.Zero);
    EventPolicySettings settings = EventPolicySettings.Default;
    EventEvaluator evaluator = new();
    using EventStore store = new(database);
    EventPolicy policy = new(store, new FixedRandomSource(0));

    RelationshipState fresh = RelationshipState.CreateNew(now);
    EventEvaluationContext freshContext = new(now, fresh, [], true, false);
    Assert(evaluator.Evaluate(freshContext, settings).Count == 0, "fresh user has no proactive candidate");

    RelationshipState established = (fresh with
    {
        Familiarity = 0.62,
        Trust = 0.55,
        Comfort = 0.6,
        LastInteractionAt = now - TimeSpan.FromDays(30),
        InteractionCount = 100,
        ActiveDays = 20
    }).Normalize();
    MemoryEventCandidate memory = new(
        "memory-1", "semantic", "用户 当前项目 STM 设计", "current_project",
        0.9, 0.85, Guid.CreateVersion7(), now - TimeSpan.FromDays(10),
        now - TimeSpan.FromDays(10), now - TimeSpan.FromDays(10));
    EventEvaluationContext context = new(now, established, [memory], true, false);
    IReadOnlyList<EventCandidate> candidates = evaluator.Evaluate(context, settings);
    Assert(candidates.Any(item => item.Type == CompanionEventTypes.MemoryCallback), "important memory callback candidate");
    Assert(candidates.Any(item => item.Type == CompanionEventTypes.Absence), "30 day absence candidate");

    EventCandidate callback = candidates.First(item => item.Type == CompanionEventTypes.MemoryCallback);
    EventPolicyDecision allowed = await policy.EvaluateAsync(callback, context, settings, false, CancellationToken.None);
    Assert(allowed.Allowed, "established callback passes policy");
    CompanionEventRecord? inserted = await store.TryCreateAsync(callback, CancellationToken.None);
    Assert(inserted is not null, "event inserted");
    Assert(await store.TryCreateAsync(callback, CancellationToken.None) is null, "dedup prevents duplicate");
    await store.MarkAsync(inserted!.Id, CompanionEventStatuses.Sent, "项目最近还顺利吗？", null, CancellationToken.None);

    EventPolicySettings disabled = settings with { Enabled = false };
    EventPolicyDecision disabledDecision = await policy.EvaluateAsync(
        candidates.First(item => item.Type == CompanionEventTypes.Absence), context, disabled, true, CancellationToken.None);
    Assert(!disabledDecision.Allowed && disabledDecision.Reason.Contains("关闭"), "disabled policy rejects");

    EventPolicySettings quiet = settings with
    {
        QuietHoursStart = new TimeOnly(0, 0),
        QuietHoursEnd = new TimeOnly(23, 59)
    };
    EventPolicyDecision quietDecision = await policy.EvaluateAsync(
        candidates.First(item => item.Type == CompanionEventTypes.Absence), context, quiet, true, CancellationToken.None);
    Assert(!quietDecision.Allowed && quietDecision.Reason.Contains("静默"), "quiet hours reject");

    IReadOnlyList<CompanionEventRecord> persisted = await store.GetRecentAsync(10, CancellationToken.None);
    Assert(persisted.Count == 1 && persisted[0].Status == CompanionEventStatuses.Sent, "event state persists");
    Assert(!persisted[0].DeliveredContent!.Contains("等你"), "test notification has no dependency language");

    using EventStore presetStore = new(Path.Combine(tempRoot, "preset-events.sqlite3"));
    EventPresetDefinition preset = EventPresetLibrary.All.First(item => item.Id == "break_and_water");
    DateTimeOffset scheduledFor = now + TimeSpan.FromHours(1);
    EventCandidate presetCandidate = EventPresetLibrary.CreateCandidate(preset, scheduledFor, now);
    CompanionEventRecord? queuedPreset = await presetStore.TryCreateAsync(presetCandidate, CancellationToken.None);
    Assert(queuedPreset is not null && queuedPreset.Type == CompanionEventTypes.Preset &&
           queuedPreset.ScheduledFor == scheduledFor,
        "preset is persisted as a scheduled pending event");
    Assert((await presetStore.GetDuePendingAsync(now, 10, CancellationToken.None)).Count == 0,
        "future preset is not due early");
    IReadOnlyList<CompanionEventRecord> duePresets = await presetStore.GetDuePendingAsync(
        scheduledFor + TimeSpan.FromMinutes(1),
        10,
        CancellationToken.None);
    Assert(duePresets.Count == 1 && duePresets[0].DedupKey == presetCandidate.DedupKey,
        "scheduled preset becomes due and retains its dedup key");

    bool displayed = false;
    DateTimeOffset dispatchTime = scheduledFor + TimeSpan.FromMinutes(1);
    EventEvaluationContext dispatchContext = new(dispatchTime, established, [], true, false);
    using (CompanionEventEngine engine = new(
        presetStore,
        _ => Task.FromResult(dispatchContext),
        () => settings with { MinimumIntervalHours = 0.25, MaxEventsPerDay = 3 },
        (record, _) => Task.FromResult(new ProactiveCompositionResult(true, "记得喝口水，顺便活动一下肩膀吧。", "test")),
        (_, _, _) => { displayed = true; return Task.CompletedTask; }))
    {
        await engine.CheckAsync(false, CancellationToken.None);
    }
    CompanionEventRecord? dispatchedPreset = await presetStore.GetAsync(queuedPreset!.Id, CancellationToken.None);
    Assert(displayed && dispatchedPreset?.Status == CompanionEventStatuses.Sent,
        "due preset passes the normal engine policy and dispatch pipeline");

    Console.WriteLine("Phase 8 Event Engine smoke tests passed.");
}
finally
{
    try { Directory.Delete(tempRoot, true); } catch { }
}

static void Assert(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"FAILED: {name}");
    Console.WriteLine($"PASS: {name}");
}

internal sealed class FixedRandomSource(double value) : IEventRandomSource
{
    public double NextDouble() => value;
}
