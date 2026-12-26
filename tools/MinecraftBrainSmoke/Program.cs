using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Firefly.Companion.LLM;
using Firefly.Companion.Minecraft;
using Firefly.Companion.Minecraft.Brain;

// Drives the teammate brain through whole shared-goal lifecycles with a fake bridge,
// a fake planning model and a fake clock.

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
    if (!condition)
        failures++;
}

const string IronSet = """
    {"title":"做一套铁装","why":"晚上怪越来越多","pitch":"我们一起做套铁甲吧",
     "milestones":[{"title":"做铁头盔","skill":"craft","target":"iron_helmet","count":1},
                   {"title":"做铁胸甲","skill":"craft","target":"iron_chestplate","count":1},
                   {"title":"穿上","skill":"equip_best","target":"armor","count":1}]}
    """;

// ---------------------------------------------------------------- parsing and replies
Check(TeammateBrain.ParseDraft(IronSet) is { Milestones.Count: 3 } draft && draft.Milestones[0].Target == "iron_helmet", "a drafted goal is parsed");
TeammateBrain.GoalDraft? unsafeDraft = TeammateBrain.ParseDraft("""
    {"title":"炸个坑","milestones":[{"title":"做 TNT","skill":"craft","target":"tnt","count":4},{"title":"钻石剑","skill":"craft","target":"diamond_sword","count":1},{"title":"放火","skill":"ignite","target":"x","count":1}]}
    """);
Check(unsafeDraft is null, "milestones outside the safe skills and allowlists are dropped");
Check(TeammateBrain.ParseDraft("我觉得可以做铁装") is null, "prose instead of JSON is rejected");
Check(TeammateBrain.ClassifyReply("好啊，一起！") == "accept" && TeammateBrain.ClassifyReply("算了，下次吧") == "decline" &&
      TeammateBrain.ClassifyReply("不错，走吧") == "accept" && TeammateBrain.ClassifyReply("你看那边有只羊") is null,
    "proposal answers are understood (不错 is not a no)");
Check(TeammateBrain.FallbackGoal(new Dictionary<string, int>())?.Title == "做一套石制工具" &&
      TeammateBrain.FallbackGoal(new Dictionary<string, int> { ["stone_pickaxe"] = 1 })?.Title == "升级铁质工具" &&
      TeammateBrain.FallbackGoal(new Dictionary<string, int> { ["iron_pickaxe"] = 1 })?.Title == "做一套铁装",
    "without the model, the next goal follows the tech ladder");
MinecraftGoalPlan plan = TeammateBrain.ToPlan(new TeamMilestone("做铁胸甲", "craft", "iron_chestplate", 1));
Check(plan.Steps[0].Skill == "craft" && plan.Steps[0].Arguments["autoAcquire"]?.GetValue<bool>() == true,
    "a craft milestone lets the bridge gather the materials itself");

// ---------------------------------------------------------------- proposal → agreement → milestones → done
{
    Harness h = new(IronSet);
    await h.Run(TimeSpan.FromSeconds(30));
    Check(h.Board.Proposal is null && h.Said.Count == 0, "no proposal while the idle time is short");
    await h.Run(TimeSpan.FromSeconds(40));
    Check(h.Board.Proposal?.Title == "做一套铁装" && h.Said.Any(line => line.Contains("提议")), $"idle for a minute → proposes a goal in character ({h.Brain.LastDecision})");
    TeammateChatOutcome yes = await h.Brain.OnPlayerChatAsync("Alex", "好啊，一起做！", default);
    Check(yes.Handled && h.Board.Active?.Status == TeamGoalStatus.Active, "the player agrees → the goal becomes active");
    await h.Run(TimeSpan.FromSeconds(12));
    Check(h.World.Plans.Count == 1 && h.World.Plans[0].Steps[0].Arguments["item"]?.ToString() == "iron_helmet" && h.Brain.BrainTaskRunning,
        "the first milestone runs through the safe skill bridge");
    h.World.Busy = true;
    await h.Run(TimeSpan.FromSeconds(30));
    await h.Complete();
    Check(h.Board.Active?.DoneCount == 1 && h.Said.Last().Contains("下一步"), "milestone done → reports progress and names the next step");
    await h.Run(TimeSpan.FromSeconds(12));
    Check(h.World.Plans.Count == 2 && h.World.Plans[1].Steps[0].Arguments["item"]?.ToString() == "iron_chestplate", "then starts the next milestone by itself");

    // the player gives an order: it yields, and resumes afterwards
    h.Brain.OnPlayerCommandStarted();
    h.World.Busy = true;
    await h.Run(TimeSpan.FromSeconds(20));
    Check(!h.Brain.BrainTaskRunning && h.World.Plans.Count == 2, "a player command takes priority over the shared goal");
    h.World.Busy = false;
    await h.Run(TimeSpan.FromSeconds(15));
    Check(h.World.Plans.Count == 2, "it waits a bit after the player's task before resuming");
    await h.Run(TimeSpan.FromSeconds(30));
    Check(h.World.Plans.Count == 3 && h.World.Plans[2].Steps[0].Arguments["item"]?.ToString() == "iron_chestplate", "and then resumes the same milestone");

    // failure twice → paused and asks for help; "继续" resumes
    await h.Fail("附近找不到铁矿");
    await h.Run(TimeSpan.FromSeconds(12));
    Check(h.World.Plans.Count == 4, "a failed milestone is retried once");
    await h.Fail("附近找不到铁矿");
    Check(h.Board.Active?.Status == TeamGoalStatus.Paused && h.Said.Last().Contains("卡住"), "a second failure pauses the goal and asks the player");
    await h.Run(TimeSpan.FromMinutes(2));
    Check(h.World.Plans.Count == 4, "a paused goal does not restart on its own");
    TeammateChatOutcome resume = await h.Brain.OnPlayerChatAsync("Alex", "我帮你找到铁了，继续吧", default);
    Check(resume.Handled && h.Board.Active?.Status == TeamGoalStatus.Active, "\"继续\" resumes the goal");
    await h.Run(TimeSpan.FromSeconds(15));
    await h.Complete();
    await h.Run(TimeSpan.FromSeconds(12));
    await h.Complete();
    Check(h.Board.Goals.Last().Status == TeamGoalStatus.Done && h.Board.Library.Any(item => item.Title == "做一套铁装") && h.Said.Last().Contains("完成"),
        "all milestones done → celebrates, and the plan joins the learned library");
    Check(h.Brain.BuildContext().Contains("一起完成过：做一套铁装"), "finished goals become shared context for conversation");
}

// ---------------------------------------------------------------- declined, unanswered, player goals, places, check-ins
{
    Harness h = new(IronSet);
    await h.Run(TimeSpan.FromSeconds(70));
    TeammateChatOutcome no = await h.Brain.OnPlayerChatAsync("Alex", "算了，下次吧", default);
    Check(no.Handled && h.Board.Goals.Last().Status == TeamGoalStatus.Declined, "the player declines → the idea is dropped");
    int proposals = h.Board.Goals.Count;
    await h.Run(TimeSpan.FromMinutes(10));
    Check(h.Board.Goals.Count == proposals, "no new proposal for a while after a no");
    Check(h.Said.Any(line => line.Contains("随口聊")), "but it still chats now and then");
}
{
    Harness h = new(IronSet);
    await h.Run(TimeSpan.FromSeconds(70));
    await h.Run(TimeSpan.FromSeconds(70));
    Check(h.Board.Active?.Status == TeamGoalStatus.Active && h.Said.Any(line => line.Contains("先开始")), "no answer → starts anyway and says so");
}
{
    Harness h = new("""{"title":"做把铁剑","why":"玩家想要","pitch":"","milestones":[{"title":"做铁剑","skill":"craft","target":"iron_sword","count":1}]}""");
    TeammateChatOutcome goal = await h.Brain.OnPlayerChatAsync("Alex", "我们一起做一把铁剑吧", default);
    Check(goal.Handled && h.Board.Active is { Origin: "player", Title: "做把铁剑" }, "the player can set a shared goal in words");
    h.World.Players = [new MinecraftPlayerSighting("Alex", 3, 120.4, 64, -33.6)];
    TeammateChatOutcome home = await h.Brain.OnPlayerChatAsync("Alex", "这里就是我们的家", default);
    Check(home.Handled && h.Board.Places.Any(place => place.Name == "家" && place.X == 120 && place.Z == -34), "\"这里是家\" remembers the place");
}
{
    Harness h = new("not json at all");
    await h.Run(TimeSpan.FromSeconds(70));
    Check(h.Board.Proposal?.Title == "升级铁质工具", "a broken model answer falls back to the tech ladder (stone pickaxe → iron tools)");
}
{
    Harness h = new(IronSet);
    h.World.Connected = false;
    await h.Run(TimeSpan.FromMinutes(5));
    Check(h.Board.Goals.Count == 0 && h.Said.Count == 0, "nothing happens while the bot is not in a world");
}

// ---------------------------------------------------------------- optional: the real planning model
if (Environment.GetEnvironmentVariable("BRAIN_LIVE") == "1")
{
    Firefly.Companion.CompanionSettings settings = Firefly.Companion.CompanionSettings.Load();
    ILLMProvider real = new OpenAICompatibleProvider(settings);
    foreach ((string label, Dictionary<string, int> inventory) in new[]
    {
        ("empty inventory", new Dictionary<string, int>()),
        ("stone tools", new Dictionary<string, int> { ["stone_pickaxe"] = 1, ["stone_sword"] = 1, ["cobblestone"] = 20 }),
        ("iron tools", new Dictionary<string, int> { ["iron_pickaxe"] = 1, ["iron_sword"] = 1, ["coal"] = 6, ["iron_ingot"] = 3 }),
    })
    {
        Harness live = new(real) { };
        live.World.InventoryOverride = inventory;
        await live.Run(TimeSpan.FromSeconds(70));
        TeamGoal? proposal = live.Board.Proposal;
        Console.WriteLine($"      DeepSeek, {label}: {proposal?.Title} ← {proposal?.Why} :: {string.Join(" → ", proposal?.Milestones.Select(item => $"{item.Skill}:{item.Target}×{item.Count}") ?? [])}");
        Check(proposal is { Milestones.Count: > 0 } && proposal.Milestones.All(item => item.Skill is "craft" or "collect" or "place_workstation" or "equip_best"), $"the real model drafts a valid goal ({label})");
    }
    Harness asked = new(real);
    TeammateChatOutcome night = await asked.Brain.OnPlayerChatAsync("Alex", "我们一起准备一下过夜要用的东西吧", default);
    Console.WriteLine($"      DeepSeek, player asks to prepare for the night: {asked.Board.Active?.Title} :: {string.Join(" → ", asked.Board.Active?.Milestones.Select(item => $"{item.Skill}:{item.Target}×{item.Count}") ?? [])}");
    Check(night.Handled && asked.Board.Active is { Milestones.Count: > 0 }, "the real model turns a player's wish into a shared goal");
}

Console.WriteLine(failures == 0 ? "minecraft-brain: all checks passed" : $"minecraft-brain: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

internal sealed class Harness
{
    private DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private long _eventId;

    public Harness(string modelAnswer) : this(new FakeModel(modelAnswer))
    {
    }

    public Harness(ILLMProvider model)
    {
        World = new FakeWorld();
        Board = new TeamBoard(null);
        Brain = new TeammateBrain(World, Board, model, (direction, _) =>
        {
            Said.Add(direction);
            return Task.FromResult<string?>("（说了）");
        }, clock: () => _now);
    }

    public FakeWorld World { get; }
    public TeamBoard Board { get; }
    public TeammateBrain Brain { get; }
    public List<string> Said { get; } = [];

    public async Task Run(TimeSpan span)
    {
        DateTimeOffset end = _now + span;
        while (_now < end)
        {
            _now += TimeSpan.FromSeconds(3);
            await Brain.TickAsync(default);
        }
    }

    public Task Complete() => Finish("task_completed", "完成");
    public Task Fail(string reason) => Finish("task_failed", reason);

    private async Task Finish(string type, string message)
    {
        World.Busy = false;
        await Brain.OnTaskEventAsync(new MinecraftAgentTaskEvent(++_eventId, type, "g", "t", "s", "craft", type, "", message, false, _now), default);
    }
}

internal sealed class FakeWorld : ITeammateWorld
{
    public bool Connected { get; set; } = true;
    public bool Busy { get; set; }
    public IReadOnlyList<MinecraftPlayerSighting> Players { get; set; } = [new("Alex", 4, 0, 64, 0)];
    public List<MinecraftGoalPlan> Plans { get; } = [];
    public Dictionary<string, int>? InventoryOverride { get; set; }

    public MinecraftAgentBridgeSnapshot Snapshot => new(true, Connected, Connected ? "ready" : "disconnected", "March7_AI", "http://127.0.0.1/", "白天，附近有橡木", string.Empty)
    {
        Busy = Busy,
        Owner = "Alex",
        Players = Players,
        Inventory = InventoryOverride ?? new Dictionary<string, int> { ["stone_pickaxe"] = 1 },
    };

    public Task ExecutePlanAsync(MinecraftGoalPlan plan, string requestingPlayer, CancellationToken cancellationToken)
    {
        Plans.Add(plan);
        Busy = true;
        return Task.CompletedTask;
    }
}

internal sealed class FakeModel(string answer) : ILLMProvider
{
    public async IAsyncEnumerable<string> StreamChatAsync(IReadOnlyList<ChatMessage> messages, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return answer;
    }
}
