using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Firefly.Companion.Minecraft;

/// <summary>
/// Resolves common, unambiguous Minecraft commands locally so routine controls
/// do not wait for a remote model. Ambiguous requests deliberately fall through
/// to the natural-language planner.
/// </summary>
internal static partial class MinecraftFastGoalParser
{
    private static readonly (string Name, string[] Terms)[] CollectTargets =
    [
        ("oak_log", ["oak logs", "oak log", "橡木原木", "橡木"]),
        ("spruce_log", ["spruce logs", "spruce log", "云杉原木", "云杉木"]),
        ("birch_log", ["birch logs", "birch log", "白桦原木", "白桦木"]),
        ("cherry_log", ["cherry logs", "cherry log", "樱花原木", "樱花木"]),
        ("any_iron_ore", ["iron ore", "铁矿石", "铁矿"]),
        ("any_coal_ore", ["coal ore", "煤矿石", "煤矿"]),
        ("any_diamond_ore", ["diamond ore", "钻石矿石", "钻石矿"]),
        ("cobblestone", ["cobblestone", "圆石"]),
        ("stone", ["stone", "石头"]),
        ("dirt", ["dirt", "泥土"]),
        ("sand", ["sand", "sands", "沙子"]),
        ("gravel", ["gravel", "沙砾"]),
        ("any_log", ["logs", "log", "wood", "原木", "木头"]),
    ];

    private static readonly (string Name, string[] Terms)[] CraftTargets =
    [
        ("crafting_table", ["crafting table", "workbench", "工作台"]),
        ("iron_pickaxe", ["iron pickaxe", "铁镐"]),
        ("stone_pickaxe", ["stone pickaxe", "石镐"]),
        ("wooden_pickaxe", ["wooden pickaxe", "木镐"]),
        ("iron_axe", ["iron axe", "铁斧"]),
        ("stone_axe", ["stone axe", "石斧"]),
        ("wooden_axe", ["wooden axe", "木斧"]),
        ("iron_sword", ["iron sword", "铁剑"]),
        ("stone_sword", ["stone sword", "石剑"]),
        ("wooden_sword", ["wooden sword", "木剑"]),
        ("wooden_shovel", ["wooden shovel", "wooden spade", "木铲", "木锹"]),
        ("stone_shovel", ["stone shovel", "石铲", "石锹"]),
        ("iron_shovel", ["iron shovel", "铁铲", "铁锹"]),
        ("oak_planks", ["oak planks", "橡木木板"]),
        ("stick", ["sticks", "stick", "木棍"]),
        ("furnace", ["furnace", "熔炉"]),
        ("torch", ["torches", "torch", "火把"]),
        ("chest", ["chest", "箱子"]),
        ("shield", ["shield", "盾牌"]),
    ];

    public static MinecraftGoalPlan? TryParse(string userMessage, string speakingPlayer, bool developerMode = false)
    {
        // Only compose independently understood clauses. Pronouns ("give it")
        // and ambiguous chains still use the single-goal or model interpreter.
        string[] clauses = Regex.Split(userMessage.Trim(), @"\s+(?:and then|and|then)\s+|然后|再", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (clauses.Length == 2)
        {
            MinecraftGoalPlan? first = TryParseSingle(clauses[0], speakingPlayer, developerMode);
            MinecraftGoalPlan? second = TryParseSingle(clauses[1], speakingPlayer, developerMode);
            if (first is { RequiresClarification: false, Steps.Count: 1 } && second is { RequiresClarification: false, Steps.Count: 1 } &&
                IsComposable(first.Steps[0].Skill) && IsComposable(second.Steps[0].Skill))
                return new MinecraftGoalPlan("execute", first.Summary + "，然后" + second.Summary, string.Empty,
                    [first.Steps[0] with { StepId = "fast-step-1" }, second.Steps[0] with { StepId = "fast-step-2" }]);
        }
        return TryParseSingle(userMessage, speakingPlayer, developerMode);
    }

    private static bool IsComposable(string skill) => skill is "craft" or "collect" or "give_item" or "place_workstation" or "equip_best" or "attack_hostile" or "set_auto_eat" or "set_self_defense";

    private static MinecraftGoalPlan? TryParseSingle(string userMessage, string speakingPlayer, bool developerMode)
    {
        string message = userMessage.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(message) || LooksInformational(message) ||
            ContainsAny(message, "don't", "not", "never", "不要", "别", "不用"))
            return null;

        if (!ContainsAny(message, "and", "then", "然后", "之后", "再"))
        {
        if (ContainsAny(message, "disable self defense", "turn off self defense", "关闭自卫", "停止自卫"))
            return Single("set_self_defense", "关闭常驻自卫", new JsonObject { ["enabled"] = false });
        if (ContainsAny(message, "defend yourself", "protect yourself", "enable self defense", "自卫", "保护自己"))
            return Single("set_self_defense", "开启常驻自卫", new JsonObject { ["enabled"] = true, ["radius"] = developerMode ? 24 : 12 });

        if (ContainsAny(message, "follow me", "come with me", "跟着我", "跟随我"))
            return Single("follow", "立即跟随玩家", new JsonObject());
        if (ContainsAny(message, "look at me", "face me", "看着我", "看向我"))
            return Single("look_at", "看向玩家", new JsonObject());
        if (ContainsAny(message, "guard me", "protect me", "保护我", "护卫我"))
            return Single("guard", "护卫玩家", new JsonObject { ["player"] = speakingPlayer, ["radius"] = 12 });
        if (ContainsAny(message, "equip best", "best equipment", "最好的装备", "整理装备"))
            return Single("equip_best", "整理最佳装备", new JsonObject());
        if (ContainsAny(message, "attack hostile", "fight mobs", "kill mobs", "清理敌怪", "攻击敌怪", "打怪"))
            return Single("attack_hostile", "攻击附近敌对生物", new JsonObject { ["radius"] = 12 });
        if (ContainsAny(message, "enable auto eat", "turn on auto eat", "开启自动进食", "打开自动进食"))
            return Single("set_auto_eat", "开启自动进食", new JsonObject { ["enabled"] = true });
        if (ContainsAny(message, "disable auto eat", "turn off auto eat", "关闭自动进食", "停止自动进食"))
            return Single("set_auto_eat", "关闭自动进食", new JsonObject { ["enabled"] = false });
        }

        int namedCraftTargets = 0;
        foreach (var target in CraftTargets)
            if (ContainsAny(message, target.Terms)) namedCraftTargets++;
        if (namedCraftTargets > 1) return null;
        string? craftItem = FindTarget(message, CraftTargets);
        bool requestsCraft = ContainsAny(message, "make", "craft", "build me", "制作", "合成", "做", "造一个");
        bool requestsPlace = ContainsAny(message, "place", "put it down", "set it down", "放下", "放置", "摆下");
        bool requestsDelivery = ContainsAny(message, "give", "hand me", "bring me", "交给", "给我", "递给");
        if (requestsDelivery && !developerMode)
            return new MinecraftGoalPlan("clarify", "交付物品需要 Developer Mode", "请先在 Minecraft 控制页开启 Developer Mode，再让我交付背包物品。", []);
        if (craftItem is not null && (requestsCraft || requestsPlace || requestsDelivery))
        {
            if (ContainsAny(message, "collect", "gather", "fetch", "mine", "chop", "采集", "收集", "挖", "砍")) return null;
            if (requestsPlace && !developerMode && craftItem is not ("crafting_table" or "furnace"))
                return null;
            List<MinecraftGoalStep> steps = [];
            if (requestsCraft)
            {
                steps.Add(new MinecraftGoalStep("craft-item", "craft", new JsonObject
                {
                    ["item"] = craftItem,
                    ["count"] = ReadCount(message, developerMode ? 64 : 16),
                    ["autoAcquire"] = true,
                }));
            }
            if (requestsPlace && (developerMode || craftItem is "crafting_table" or "furnace"))
            {
                steps.Add(new MinecraftGoalStep("place-workstation", "place_workstation", new JsonObject
                {
                    ["item"] = craftItem,
                }));
            }
            // Mixed place + delivery counts need the full planner, not a guessed split.
            if (requestsPlace && requestsDelivery) return null;
            if (requestsDelivery)
                steps.Add(new MinecraftGoalStep("give-item", "give_item", new JsonObject
                {
                    ["item"] = craftItem, ["count"] = ReadCount(message, 64), ["player"] = speakingPlayer,
                }));
            if (steps.Count > 0)
                return new MinecraftGoalPlan("execute", requestsDelivery ? $"{(requestsCraft ? "制作并" : "")}交付 {craftItem}" : requestsPlace ? $"准备并放置 {craftItem}" : $"制作 {craftItem}", string.Empty, steps);
        }

        string? collectTarget = FindTarget(message, CollectTargets);
        if (collectTarget is not null && !collectTarget.StartsWith("any_", StringComparison.Ordinal) && developerMode)
        {
            if (requestsPlace && !requestsCraft && !requestsDelivery)
            {
                if (ReadCount(message, 128) > 1) return null;
                return Single("place_workstation", $"放置 {collectTarget}", new JsonObject { ["item"] = collectTarget });
            }
            if (requestsDelivery && !ContainsAny(message, "collect", "gather", "fetch", "mine", "chop", "采集", "收集", "挖", "砍"))
                return Single("give_item", $"交付 {collectTarget}", new JsonObject { ["item"] = collectTarget, ["count"] = ReadCount(message, 64), ["player"] = speakingPlayer });
        }
        if (requestsDelivery) return null; // Preserve multi-step collection + delivery intent.
        if (collectTarget is not null && ContainsAny(message,
            "collect", "gather", "fetch", "get", "mine", "chop", "harvest", "give me",
            "采集", "收集", "挖", "砍", "找些", "给我"))
        {
            int count = ReadCount(message, developerMode ? 128 : 32);
            return Single("collect", $"采集 {collectTarget} × {count}", new JsonObject
            {
                ["block"] = collectTarget,
                ["count"] = count,
                ["maxDistance"] = developerMode ? 64 : 32,
            });
        }

        return null;
    }

    private static MinecraftGoalPlan Single(string skill, string summary, JsonObject arguments) =>
        new("execute", summary, string.Empty, [new MinecraftGoalStep("fast-step-1", skill, arguments)]);

    private static string? FindTarget(string message, IEnumerable<(string Name, string[] Terms)> targets)
    {
        foreach ((string name, string[] terms) in targets)
        {
            if (ContainsAny(message, terms))
                return name;
        }
        return null;
    }

    private static bool ContainsAny(string message, params string[] terms)
    {
        foreach (string term in terms)
        {
            if (term[0] <= 127
                ? Regex.IsMatch(message, @"(?<![a-z0-9_])" + Regex.Escape(term) + @"(?![a-z0-9_])", RegexOptions.CultureInvariant)
                : message.Contains(term, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static int ReadCount(string message, int maximum)
    {
        Match digits = CountRegex().Match(message);
        if (digits.Success && int.TryParse(digits.Value, out int numeric))
            return Math.Clamp(numeric, 1, maximum);
        (string Word, int Value)[] words =
        [
            ("sixteen", 16), ("fifteen", 15), ("fourteen", 14), ("thirteen", 13),
            ("twelve", 12), ("eleven", 11), ("ten", 10), ("nine", 9), ("eight", 8),
            ("seven", 7), ("six", 6), ("five", 5), ("four", 4), ("three", 3), ("two", 2), ("one", 1),
            ("十六", 16), ("十五", 15), ("十四", 14), ("十三", 13), ("十二", 12), ("十一", 11),
            ("十", 10), ("九", 9), ("八", 8), ("七", 7), ("六", 6), ("五", 5), ("四", 4),
            ("三", 3), ("两", 2), ("二", 2), ("一", 1),
        ];
        foreach ((string word, int value) in words)
        {
            if (ContainsAny(message, word))
                return Math.Min(value, maximum);
        }
        return 1;
    }

    private static bool LooksInformational(string message) => ContainsAny(message,
        "how do i", "how do you", "how to", "what is", "recipe for", "怎么做", "如何做", "是什么", "配方是什么");

    [GeneratedRegex(@"(?<!\d)\d{1,3}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex CountRegex();
}
