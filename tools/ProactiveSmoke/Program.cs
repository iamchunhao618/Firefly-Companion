using Firefly.Companion.Events;
using Firefly.Companion.LLM;
using Firefly.Companion.Proactive;

// Simulates days of presence, conversation and silence against the real engine, policy and
// SQLite store, with a fake clock, fake desktop and fake voice. No LLM, no UI.

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
    if (!condition)
        failures++;
}

string root = Path.Combine(Path.GetTempPath(), "FireflyProactiveSmoke", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
TimeSpan offset = TimeSpan.FromHours(8);
ProactiveConfig config = new();

// ---------------------------------------------------------------- pure pieces
Check(config.Categorize("chrome", "【原神】新版本 - 哔哩哔哩", false) == ActivityCategory.Video, "browser on a video site is Video");
Check(config.Categorize("Zoom.exe", "Zoom Meeting", false) == ActivityCategory.Meeting, "zoom is a meeting");
Check(config.Categorize("feishu", "飞书 会议中", false) == ActivityCategory.Meeting, "a meeting title in a chat app is a meeting");
Check(config.Categorize("javaw", "Minecraft 1.21.4", false) == ActivityCategory.Game, "Minecraft (javaw) is a game");
Check(config.Categorize("SomeUnknownApp", "", true) == ActivityCategory.Game, "an unknown full-screen program counts as a game");
Check(config.Categorize("Code", "Program.cs - AIGF", false) == ActivityCategory.Coding, "VS Code is coding");
Check(InitiativeText.LooksLikeSkip("[SKIP]") && InitiativeText.LooksLikeSkip("［SKIP］") && InitiativeText.LooksLikeSkip(" SKIP") &&
      !InitiativeText.LooksLikeSkip("早上好呀") && !InitiativeText.LooksLikeSkip("[笑] 回来啦"), "[SKIP] detection");
Check(ProactivePolicy.ReadSnoozeRequest("我要专心写代码，先别说话", config) == true &&
      ProactivePolicy.ReadSnoozeRequest("我忙完了", config) == false &&
      ProactivePolicy.ReadSnoozeRequest("今天天气不错", config) is null, "snooze phrases");

string partialDir = Path.Combine(root, "partial");
Directory.CreateDirectory(Path.Combine(partialDir, "config"));
File.WriteAllText(Path.Combine(partialDir, "config", "proactive.json"), """
    { // comments and a partial file are fine
      "away_minutes": 5,
      "intents": { "character_share": { "enabled": false } },
    }
    """);
ProactiveConfig partial = ProactiveConfig.Load(partialDir);
Check(partial.AwayMinutes == 5 && !partial.Tuning(InitiativeIntents.CharacterShare).Enabled &&
      partial.Tuning(InitiativeIntents.Greeting).Enabled && partial.LevelProfile(2).DailyCap == 14,
    "partial config overrides only what it names");

string? repoRoot = AppContext.BaseDirectory;
while (repoRoot is not null && !File.Exists(Path.Combine(repoRoot, "config", "proactive.json")))
    repoRoot = Path.GetDirectoryName(repoRoot);
string? repoWarning = null;
ProactiveConfig shipped = repoRoot is null ? new ProactiveConfig() : ProactiveConfig.Load(repoRoot, warning => repoWarning = warning);
ProactiveConfig defaults = new();
Check(repoRoot is not null && repoWarning is null &&
      shipped.TickSeconds == defaults.TickSeconds && shipped.AwayMinutes == defaults.AwayMinutes &&
      shipped.LevelProfile(2) == defaults.LevelProfile(2) && shipped.LevelProfile(4) == defaults.LevelProfile(4) &&
      shipped.Intents.Count == defaults.Intents.Count && shipped.Categories.Count == defaults.Categories.Count,
    $"config/proactive.json parses and matches the code defaults ({repoWarning ?? "ok"})");

// activity tracker: away, return, streak
ActivityTracker tracker = new(() => config);
DateTimeOffset t0 = new(2026, 12, 14, 9, 0, 0, offset);
ForegroundInfo code = new("code", "x", false, ActivityCategory.Coding);
tracker.Update(new ActivitySample(t0, TimeSpan.FromSeconds(3), code));
ActivityState streak = tracker.Update(new ActivitySample(t0.AddMinutes(50), TimeSpan.FromSeconds(5), code));
Check(streak.ActiveStreak >= TimeSpan.FromMinutes(49) && !streak.IsAway, "active streak grows while the user is present");
ActivityState away = tracker.Update(new ActivitySample(t0.AddMinutes(80), TimeSpan.FromMinutes(25), code));
Check(away.IsAway && away.ActiveStreak == TimeSpan.Zero, "25 minutes without input is away");
ActivityState back = tracker.Update(new ActivitySample(t0.AddMinutes(81), TimeSpan.FromSeconds(10), code));
Check(back.ReturnedAfter is TimeSpan length && length.TotalMinutes is > 25 and < 27, $"return detected after {back.ReturnedAfter?.TotalMinutes:0.0} minutes");

// ---------------------------------------------------------------- simulated day
Sim sim = new(Path.Combine(root, "day.sqlite3"), new DateTimeOffset(2026, 12, 14, 9, 0, 0, offset));
await sim.Tick(); // 09:00, user at the computer
Check(sim.Spoken.LastOrDefault()?.Intent == InitiativeIntents.Greeting, $"first sight of the day -> greeting ({sim.LastReason})");
sim.Advance(TimeSpan.FromMinutes(1));
await sim.Tick();
Check(sim.Spoken.Count == 1, "no second initiative while the greeting waits for an answer");
sim.Advance(TimeSpan.FromMinutes(1));
sim.UserSays("早，今天要改记忆系统的 bug");
await sim.Tick();
ProactiveState afterReply = await sim.Engine.GetStateAsync(default);
Check(afterReply.Thread is null && afterReply.Engaged == 1, "a reply closes the thread as engaged");
Check((await sim.Store.GetRecentAsync(10, default)).Any(record => record.Status == CompanionEventStatuses.Replied), "Event Inbox shows the greeting as replied");

// working quietly until a focus break is due (balanced level: 90 minutes)
sim.Foreground = new ForegroundInfo("code", "MemoryGraphStore.cs", false, ActivityCategory.Coding);
for (int i = 0; i < 20 && sim.Spoken.Count == 1; i++)
{
    sim.Advance(TimeSpan.FromMinutes(5));
    await sim.Tick();
}
Check(sim.Spoken.Count == 2 && sim.Spoken[1].Intent == InitiativeIntents.FocusBreak,
    $"after ~90 minutes of coding -> focus break at {sim.Now:HH:mm} ({sim.Spoken.ElementAtOrDefault(1)?.Intent})");

// the user leaves for half an hour and comes back
sim.Advance(TimeSpan.FromMinutes(2));
sim.IdleFor(TimeSpan.FromMinutes(1));
await sim.Tick();
for (int i = 0; i < 6; i++)
{
    sim.Advance(TimeSpan.FromMinutes(5));
    sim.IdleFor(TimeSpan.FromMinutes(5 * (i + 1)));
    await sim.Tick();
}
int beforeReturn = sim.Spoken.Count;
Check(sim.Spoken.Count == 2, "nothing is said while the user is away");
ProactiveState whileAway = await sim.Engine.GetStateAsync(default);
Check(whileAway.ConsecutiveIgnored == 0, "leaving the computer does not count as ignoring the character");
sim.Advance(TimeSpan.FromMinutes(1));
sim.IdleFor(TimeSpan.FromSeconds(5));
await sim.Tick();
Check(sim.Spoken.Count == beforeReturn + 1 && sim.Spoken[^1].Intent == InitiativeIntents.WelcomeBack, $"coming back -> welcome back ({sim.LastReason})");

// silence while present counts as ignored and stretches the gap
sim.Advance(TimeSpan.FromMinutes(10));
await sim.Tick();
ProactiveState ignored = await sim.Engine.GetStateAsync(default);
Check(ignored.ConsecutiveIgnored == 1 && ignored.Thread is null, "no reply while present -> ignored once");

// meeting: never interrupt
sim.Foreground = new ForegroundInfo("zoom", "Zoom Meeting", false, ActivityCategory.Meeting);
int beforeMeeting = sim.Spoken.Count;
for (int i = 0; i < 12; i++)
{
    sim.Advance(TimeSpan.FromMinutes(5));
    await sim.Tick();
}
Check(sim.Spoken.Count == beforeMeeting, "an hour-long meeting gets no interruptions");

// snooze
sim.Foreground = new ForegroundInfo("code", "x", false, ActivityCategory.Coding);
sim.UserSays("我要专心一会，先别说话");
await sim.Engine.NotifyUserTurnAsync("我要专心一会，先别说话", default);
int beforeSnooze = sim.Spoken.Count;
for (int i = 0; i < 10; i++)
{
    sim.Advance(TimeSpan.FromMinutes(5));
    await sim.Tick();
}
Check(sim.Spoken.Count == beforeSnooze, "\"先别说话\" keeps the character quiet for the snooze period");
await sim.Engine.NotifyUserTurnAsync("我忙完了", default);
Check((await sim.Engine.GetStateAsync(default)).SnoozedUntil is null, "\"我忙完了\" ends the snooze");

// the character may decline ([SKIP])
sim.SkipNext = true;
sim.Advance(TimeSpan.FromMinutes(60));
DateTimeOffset skipAt = sim.Now;
await sim.Tick();
ProactiveState skipped = await sim.Engine.GetStateAsync(default);
Check(sim.Skipped == 1 && skipped.Thread is null && skipped.LastAttemptAt == skipAt, $"[SKIP] opens no thread ({sim.LastReason})");
sim.Advance(TimeSpan.FromMinutes(1));
await sim.Tick();
Check(sim.LastReason.Contains("选择不开口"), "after a [SKIP] the engine waits before trying again");

// conversation lull: a lively chat goes quiet while the user stays
Sim lull = new(Path.Combine(root, "lull.sqlite3"), new DateTimeOffset(2026, 12, 14, 15, 0, 0, offset));
lull.State = new ProactiveState { LastGreetingDay = "2026-12-14" };
await lull.Engine.Seed(lull.State);
lull.UserSays("我在看一部纪录片");
lull.Advance(TimeSpan.FromMinutes(1));
lull.UserSays("讲深海生物的，好神奇");
lull.Advance(TimeSpan.FromMinutes(1));
lull.UserSays("有一种鱼会发光");
lull.Advance(TimeSpan.FromMinutes(5));
await lull.Tick();
Check(lull.Spoken.LastOrDefault()?.Intent == InitiativeIntents.ConversationLull, $"lively chat then silence -> continues the topic ({lull.LastReason})");

// memory follow-up: a plan from three days ago
Sim memory = new(Path.Combine(root, "memory.sqlite3"), new DateTimeOffset(2026, 12, 17, 10, 0, 0, offset));
await memory.Engine.Seed(new ProactiveState { LastGreetingDay = "2026-12-17" });
memory.Hooks = [new MemoryHook("n1", "event", "对了，我下周三要去上海出差三天，有点紧张", memory.Now.AddDays(-3), 0.7)];
memory.LastUserTurn = memory.Now.AddHours(-2);
await memory.Tick();
Check(memory.Spoken.LastOrDefault()?.Intent == InitiativeIntents.MemoryFollowUp && memory.Spoken[^1].Direction.Contains("上海"),
    $"remembered plan -> follow-up ({memory.LastReason})");
memory.Advance(TimeSpan.FromDays(1));
memory.UserSays("挺顺利");
memory.Advance(TimeSpan.FromHours(3));
await memory.Tick();
Check(memory.Spoken.Count(item => item.Intent == InitiativeIntents.MemoryFollowUp) == 1, "the same memory is not followed up twice in a row");

// quiet hours, late night, full-screen game, preset
Sim night = new(Path.Combine(root, "night.sqlite3"), new DateTimeOffset(2026, 12, 14, 23, 45, 0, offset));
await night.Engine.Seed(new ProactiveState { LastGreetingDay = "2026-12-14", LastInitiativeAt = night.Now.AddHours(-3) });
night.LastUserTurn = night.Now.AddHours(-3);
night.Foreground = new ForegroundInfo("code", "x", false, ActivityCategory.Coding);
await night.Tick();
Check(night.Spoken.Count == 0 && night.LastReason.Contains("静默"), $"23:45 is quiet hours ({night.LastReason})");
for (int i = 0; i < 12 && night.Spoken.Count == 0; i++)
{
    night.Advance(TimeSpan.FromMinutes(5));
    await night.Tick();
}
Check(night.Spoken.LastOrDefault()?.Intent == InitiativeIntents.LateNight, $"still at the computer after 00:30 -> late-night care at {night.Now:HH:mm}");

Sim game = new(Path.Combine(root, "game.sqlite3"), new DateTimeOffset(2026, 12, 14, 20, 0, 0, offset));
await game.Engine.Seed(new ProactiveState { LastGreetingDay = "2026-12-14", LastInitiativeAt = game.Now.AddHours(-2) });
game.LastUserTurn = game.Now.AddHours(-1);
game.Foreground = new ForegroundInfo("code", "x", false, ActivityCategory.Coding);
await game.Tick();
game.Foreground = new ForegroundInfo("starrail", "崩坏：星穹铁道", true, ActivityCategory.Game);
game.Advance(TimeSpan.FromSeconds(30));
await game.Tick();
Check(game.Spoken.Count == 0, "the moment a game starts, wait for it to settle");
game.Advance(TimeSpan.FromSeconds(60));
await game.Tick();
Check(game.Spoken.LastOrDefault()?.Intent == InitiativeIntents.ActivityCuriosity, $"a game started a minute ago -> curious ({game.LastReason})");
game.UserSays("在玩星铁");
int afterCuriosity = game.Spoken.Count;
for (int i = 0; i < 18; i++)
{
    game.Advance(TimeSpan.FromMinutes(5));
    await game.Tick();
}
Check(game.Spoken.Count == afterCuriosity, "no other interruptions during 90 minutes of full-screen play");

Sim preset = new(Path.Combine(root, "preset.sqlite3"), new DateTimeOffset(2026, 12, 14, 16, 0, 0, offset));
await preset.Engine.Seed(new ProactiveState { LastGreetingDay = "2026-12-14", LastInitiativeAt = preset.Now.AddMinutes(-20) });
preset.LastUserTurn = preset.Now.AddMinutes(-30);
EventPresetDefinition water = EventPresetLibrary.Find("break_and_water")!;
await preset.Store.TryCreateAsync(EventPresetLibrary.CreateCandidate(water, preset.Now.AddMinutes(-1), preset.Now.AddMinutes(-5)), default);
await preset.Tick();
Check(preset.Spoken.LastOrDefault()?.Intent == InitiativeIntents.Preset, $"a due preset is delivered even inside the normal gap ({preset.LastReason})");
Check((await preset.Store.GetDuePendingAsync(preset.Now.ToUniversalTime(), 5, default)).Count == 0, "the delivered preset is no longer pending");

// ---------------------------------------------------------------- levels over a whole day
Dictionary<int, int> perLevel = [];
foreach (int level in new[] { 0, 1, 2, 3, 4 })
{
    Sim day = new(Path.Combine(root, $"level{level}.sqlite3"), new DateTimeOffset(2026, 12, 15, 9, 0, 0, offset)) { Level = level };
    day.Foreground = new ForegroundInfo("code", "x", false, ActivityCategory.Coding);
    // present 09:00-12:00 and 13:00-18:00, answers every other initiative
    while (day.Now.Hour < 18)
    {
        bool lunchBreak = day.Now.Hour == 12;
        day.IdleFor(lunchBreak ? TimeSpan.FromMinutes(day.Now.Minute + 1) : TimeSpan.FromSeconds(10));
        await day.Tick();
        if (day.PendingReply && day.Spoken.Count % 2 == 0)
            day.UserSays("嗯嗯");
        day.Advance(TimeSpan.FromMinutes(2));
    }
    perLevel[level] = day.Spoken.Count;
}
Console.WriteLine("      initiatives in one working day by level: " + string.Join(", ", perLevel.Select(pair => $"L{pair.Key}={pair.Value}")));
Check(perLevel[0] == 0, "level 0 never starts a conversation");
Check(perLevel[1] < perLevel[2] && perLevel[2] < perLevel[3] && perLevel[3] <= perLevel[4], "higher levels talk more");
Check(perLevel[2] is >= 4 and <= 14, $"balanced level: a handful of initiatives per working day ({perLevel[2]})");

Console.WriteLine(failures == 0 ? "proactive: all checks passed" : $"proactive: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

/// <summary>A fake desktop, clock and voice around a real engine and store.</summary>
internal sealed class Sim
{
    public Sim(string databasePath, DateTimeOffset start)
    {
        Now = start;
        Store = new EventStore(databasePath);
        Probe = new FakeProbe(this);
        Engine = new ProactiveEngine(
            Store,
            Probe,
            () => new ProactiveConfig(),
            (activity, _) => Task.FromResult(BuildContext(activity)),
            () => ProactiveSettings.Default with { Level = Level, QuietStart = new TimeOnly(23, 30), QuietEnd = new TimeOnly(8, 0) },
            (candidate, _, _) =>
            {
                if (SkipNext)
                {
                    SkipNext = false;
                    Skipped++;
                    return Task.FromResult(new InitiativeDelivery(false, true, string.Empty, "skip"));
                }
                Spoken.Add(candidate);
                string text = $"（{InitiativeIntents.Label(candidate.Intent)}）";
                History.Add(new ChatMessage("assistant", text));
                LastSpoke = Now;
                return Task.FromResult(new InitiativeDelivery(true, false, text, "ok"));
            },
            () => Now);
    }

    public DateTimeOffset Now { get; private set; }
    public EventStore Store { get; }
    public FakeProbe Probe { get; }
    public ProactiveEngine Engine { get; }
    public int Level { get; init; } = 2;
    public ForegroundInfo Foreground { get; set; } = new("explorer", "", false, ActivityCategory.Unknown);
    public TimeSpan Idle { get; private set; } = TimeSpan.FromSeconds(5);
    public DateTimeOffset? LastUserTurn { get; set; }
    public DateTimeOffset? LastSpoke { get; private set; }
    public List<ChatMessage> History { get; } = [];
    public List<InitiativeCandidate> Spoken { get; } = [];
    public IReadOnlyList<MemoryHook> Hooks { get; set; } = [];
    public bool SkipNext { get; set; }
    public int Skipped { get; private set; }
    public string LastReason { get; private set; } = "";
    public ProactiveState State { get; set; } = new();
    public bool PendingReply => Engine.GetStateAsync(default).Result.Thread is not null;

    public void Advance(TimeSpan span) => Now += span;
    public void IdleFor(TimeSpan span) => Idle = span;

    public void UserSays(string text)
    {
        Idle = TimeSpan.FromSeconds(2);
        LastUserTurn = Now;
        History.Add(new ChatMessage("user", text));
    }

    public async Task Tick()
    {
        ProactiveDiagnostic result = await Engine.TickAsync(false, default);
        LastReason = result.Reason;
    }

    private ProactiveContext BuildContext(ActivityState activity) => new(
        Now.ToUniversalTime(),
        Now,
        activity,
        PetVisible: true,
        SessionBusy: false,
        ActiveMode: "none",
        LastUserTurn?.ToUniversalTime(),
        LastSpoke?.ToUniversalTime() ?? LastUserTurn?.ToUniversalTime(),
        History.TakeLast(10).ToList(),
        "日常",
        0.35,
        LastUserTurn?.ToUniversalTime(),
        Hooks,
        Store.GetDuePendingAsync(Now.ToUniversalTime(), 5, default).Result);

    internal sealed class FakeProbe(Sim sim) : IActivityProbe
    {
        public ActivitySample Sample(DateTimeOffset now) => new(now, sim.Idle, sim.Foreground);
    }
}

internal static class EngineSeeding
{
    /// <summary>Starts a simulation from a given engine state (e.g. "already greeted today").</summary>
    public static Task Seed(this ProactiveEngine engine, ProactiveState state) => engine.SeedStateAsync(state, default);
}
