using Firefly.Companion.Events;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Firefly.Companion.Proactive;

/// <summary>
/// Each generator looks at the context and proposes at most one reason to talk, with a score
/// in [0, 1] and a stage direction. Generators never decide whether the moment is right;
/// <see cref="ProactivePolicy"/> does.
/// </summary>
internal static class IntentGenerators
{
    public static IReadOnlyList<InitiativeCandidate> Generate(
        ProactiveContext context,
        ProactiveState state,
        ProactiveSettings settings,
        ProactiveConfig config)
    {
        List<InitiativeCandidate> candidates = [];
        void Add(InitiativeCandidate? candidate)
        {
            if (candidate is null)
                return;
            IntentTuning tuning = config.Tuning(candidate.Intent);
            if (tuning.Enabled)
                candidates.Add(candidate with { Score = Math.Clamp(candidate.Score * tuning.Weight, 0, 1) });
        }

        Add(Preset(context));
        Add(FollowUpNudge(context, state, settings, config));
        Add(Greeting(context, state));
        Add(WelcomeBack(context));
        Add(LateNight(context, config));
        Add(Meal(context));
        Add(FocusBreak(context, config));
        Add(ActivityCuriosity(context, settings));
        Add(MemoryFollowUp(context, state));
        Add(ConversationLull(context, config));
        Add(CharacterShare(context, state, config));
        return candidates.OrderByDescending(candidate => candidate.Score).ToList();
    }

    // ------------------------------------------------------------------ generators

    private static InitiativeCandidate? Preset(ProactiveContext context)
    {
        CompanionEventRecord? due = context.DuePresets.OrderBy(item => item.ScheduledFor ?? item.CreatedAt).FirstOrDefault();
        if (due is null)
            return null;
        string intent = ReadPresetIntent(due.PayloadJson) ?? due.TriggerReason;
        return new InitiativeCandidate(
            InitiativeIntents.Preset,
            1.0,
            $"用户之前安排了一次小互动，现在到时间了。互动意图：{intent}",
            intent,
            $"用户排程的预设互动「{due.TriggerReason}」已到期",
            $"preset:{due.Id}",
            AsksQuestion: true,
            BypassesGap: true,
            PresetEventId: due.Id);
    }

    private static InitiativeCandidate? FollowUpNudge(ProactiveContext context, ProactiveState state, ProactiveSettings settings, ProactiveConfig config)
    {
        if (state.Thread is not OpenThread thread || !thread.AsksQuestion || thread.FollowUpSent)
            return null;
        if (!config.LevelProfile(settings.Level).FollowUpNudge)
            return null;
        TimeSpan waited = context.Now - thread.At;
        if (waited < TimeSpan.FromMinutes(config.FollowUpAfterMinutes) ||
            waited > TimeSpan.FromMinutes(config.ReplyWindowMinutes))
            return null;
        if (context.Activity.Idle > TimeSpan.FromSeconds(45))
            return null; // only when the user is clearly at the computer
        return new InitiativeCandidate(
            InitiativeIntents.FollowUpNudge,
            0.6,
            $"你几分钟前主动说了「{Clip(thread.Content, 80)}」，用户还没有回应，但人在电脑前。不要重复原话或再问一遍，" +
            "可以换个更轻松的说法补一句，或者表示不回也没关系、等他有空再聊。",
            null,
            "上一次主动发言没有得到回应，用户仍在电脑前",
            $"nudge:{thread.EventId}",
            AsksQuestion: false,
            BypassesGap: true);
    }

    private static InitiativeCandidate? Greeting(ProactiveContext context, ProactiveState state)
    {
        string today = DayKey(context.LocalNow);
        if (state.LastGreetingDay == today)
            return null;
        if (context.LastUserTurnAt is DateTimeOffset lastTurn && DayKey(lastTurn.ToOffset(context.LocalNow.Offset)) == today)
            return null; // already talked today
        if (context.Activity.IsAway || context.Activity.Idle > TimeSpan.FromMinutes(2))
            return null;
        string period = PeriodOfDay(context.LocalNow);
        string gap = context.LastInteractionAt is DateTimeOffset last
            ? (context.Now - last).TotalDays switch
            {
                >= 14 => "你们已经两周多没聊天了，可以自然地表示好久不见，但不要责备或表现得委屈。",
                >= 3 => "你们几天没聊了，可以自然地说一句好几天没见。",
                _ => string.Empty,
            }
            : "这可能是你们最早的几次见面之一。";
        return new InitiativeCandidate(
            InitiativeIntents.Greeting,
            0.85,
            $"用户今天第一次出现在电脑前，现在是{period}（{context.LocalNow:HH:mm}）。像朋友见面一样打个招呼，可以顺口问一句今天打算做什么。{gap}",
            "用户 今天 计划",
            $"今天第一次见到用户（{period}）",
            $"greeting:{today}",
            AsksQuestion: true,
            BypassesGap: true);
    }

    private static InitiativeCandidate? WelcomeBack(ProactiveContext context)
    {
        if (context.Activity.ReturnedAfter is not TimeSpan away)
            return null;
        if (away > TimeSpan.FromHours(10))
            return null; // that is a new day / a greeting, not "welcome back"
        string length = DescribeDuration(away);
        double score = Math.Clamp(0.6 + away.TotalMinutes / 240, 0.6, 0.85);
        return new InitiativeCandidate(
            InitiativeIntents.WelcomeBack,
            score,
            $"用户离开电脑{length}，刚刚回来。自然地说一句「回来啦」之类的话，可以好奇地问刚才去做什么，但不要盘问。",
            null,
            $"用户离开{length}后回到电脑前",
            $"welcome_back:{context.Now:yyyyMMddHHmm}",
            AsksQuestion: true,
            BypassesGap: true);
    }

    private static InitiativeCandidate? LateNight(ProactiveContext context, ProactiveConfig config)
    {
        int hour = context.LocalNow.Hour;
        if (hour is < 0 or >= 4 || hour == 0 && context.LocalNow.Minute < 30)
            return null;
        if (context.Activity.Idle > TimeSpan.FromMinutes(1) || context.Activity.ActiveStreak < TimeSpan.FromMinutes(10))
            return null;
        return new InitiativeCandidate(
            InitiativeIntents.LateNight,
            0.7,
            $"已经深夜 {context.LocalNow:HH:mm} 了，用户还在电脑前忙。像朋友一样关心一句，可以带点吐槽，但不要说教或命令他去睡。",
            null,
            "深夜仍在使用电脑",
            $"late_night:{DayKey(context.LocalNow.AddHours(-6))}:{hour}",
            AsksQuestion: false);
    }

    private static InitiativeCandidate? Meal(ProactiveContext context)
    {
        TimeSpan time = context.LocalNow.TimeOfDay;
        (string intent, string meal)? slot = time switch
        {
            _ when time >= new TimeSpan(11, 40, 0) && time < new TimeSpan(13, 0, 0) => (InitiativeIntents.Lunch, "午饭"),
            _ when time >= new TimeSpan(17, 50, 0) && time < new TimeSpan(19, 10, 0) => (InitiativeIntents.Evening, "晚饭"),
            _ => null,
        };
        if (slot is null || context.Activity.Idle > TimeSpan.FromMinutes(2) || context.Activity.ActiveStreak < TimeSpan.FromMinutes(20))
            return null;
        if (context.Activity.Category is ActivityCategory.Meeting or ActivityCategory.Game)
            return null;
        return new InitiativeCandidate(
            slot.Value.intent,
            0.55,
            $"现在 {context.LocalNow:HH:mm}，差不多是{slot.Value.meal}时间，用户还在电脑前。随口问一句吃了没、打算吃什么，或者分享你想吃的东西；不要像闹钟一样提醒。",
            "用户 喜欢吃",
            $"{slot.Value.meal}时间仍在电脑前",
            $"{slot.Value.intent}:{DayKey(context.LocalNow)}",
            AsksQuestion: true);
    }

    private static InitiativeCandidate? FocusBreak(ProactiveContext context, ProactiveConfig config)
    {
        TimeSpan streak = context.Activity.ActiveStreak;
        if (streak < TimeSpan.FromMinutes(config.FocusBreakMinutes))
            return null;
        if (context.Activity.Category is not (ActivityCategory.Work or ActivityCategory.Coding or ActivityCategory.Reading or ActivityCategory.Browsing or ActivityCategory.Unknown))
            return null;
        double extra = (streak.TotalMinutes - config.FocusBreakMinutes) / 30;
        return new InitiativeCandidate(
            InitiativeIntents.FocusBreak,
            Math.Clamp(0.6 + 0.08 * extra, 0.6, 0.85),
            $"用户已经连续在电脑前忙了{DescribeDuration(streak)}。轻松地提醒一下喝口水、站起来活动活动或者看看远处，可以带一点关心或吐槽；不要说教，也不要显得是定时提醒。",
            null,
            $"连续活跃{DescribeDuration(streak)}",
            $"focus_break:{context.Now:yyyyMMddHH}",
            AsksQuestion: false);
    }

    private static InitiativeCandidate? ActivityCuriosity(ProactiveContext context, ProactiveSettings settings)
    {
        if (!settings.ActivityAwareness || context.Activity.Foreground is not ForegroundInfo foreground)
            return null;
        ActivityCategory category = foreground.Category;
        if (category is not (ActivityCategory.Game or ActivityCategory.Video or ActivityCategory.Music))
            return null;
        if (context.Activity.PreviousCategory == category)
            return null;
        // let the new activity settle for a minute, but react while it is still new
        if (context.Activity.CurrentCategoryFor < TimeSpan.FromMinutes(1) || context.Activity.CurrentCategoryFor > TimeSpan.FromMinutes(8))
            return null;
        string what = category switch
        {
            ActivityCategory.Game => "开始玩游戏",
            ActivityCategory.Video => "开始看视频",
            _ => "开始听音乐",
        };
        string detail = settings.ShareWindowTitles && foreground.Title.Length > 0
            ? $"窗口标题是「{Clip(foreground.Title, 60)}」（仅供参考，可能不准）。"
            : "你不知道具体是什么。";
        string suggestion = category switch
        {
            ActivityCategory.Game => "好奇地问问在玩什么、玩得怎么样；可以表示想在旁边看他玩。",
            ActivityCategory.Video => "好奇地问问在看什么，或者表示想一起看。",
            _ => "随口问问在听什么歌。",
        };
        return new InitiativeCandidate(
            InitiativeIntents.ActivityCuriosity,
            0.6,
            $"用户刚刚{what}。{detail}{suggestion}只说一两句，不要打扰太久。",
            null,
            $"前台切换到{category}",
            $"curiosity:{category}:{context.Now:yyyyMMddHH}",
            AsksQuestion: true);
    }

    private static InitiativeCandidate? MemoryFollowUp(ProactiveContext context, ProactiveState state)
    {
        if (context.Activity.Idle > TimeSpan.FromMinutes(2) || context.Activity.Category is ActivityCategory.Meeting or ActivityCategory.Game)
            return null;
        MemoryHook? hook = context.MemoryHooks
            .Where(item => context.Now - item.OccurredAt >= TimeSpan.FromHours(20) && context.Now - item.OccurredAt <= TimeSpan.FromDays(21))
            .Where(item => !state.KeyLastFired.TryGetValue($"memory:{item.NodeId}", out DateTimeOffset fired) || context.Now - fired > TimeSpan.FromDays(10))
            .OrderByDescending(item => item.Importance)
            .ThenByDescending(item => item.OccurredAt)
            .FirstOrDefault();
        if (hook is null)
            return null;
        double days = (context.Now - hook.OccurredAt).TotalDays;
        string when = days < 1.5 ? "昨天" : $"大约{Math.Round(days)}天前";
        return new InitiativeCandidate(
            InitiativeIntents.MemoryFollowUp,
            Math.Clamp(0.5 + hook.Importance * 0.3, 0.5, 0.8),
            $"你记得用户{when}提到过：「{Clip(hook.Content, 120)}」。如果从时间上看这件事应该已经发生或有进展，自然地问问怎么样了；如果还没到时候，可以表示惦记或期待。" +
            "说得像你自己想起来的，不要说「我记录到」之类的话；如果感觉这件事不适合再提，只输出 [SKIP]。",
            hook.Content,
            $"跟进{when}的记忆：{Clip(hook.Content, 40)}",
            $"memory:{hook.NodeId}",
            AsksQuestion: true,
            MemoryNodeId: hook.NodeId);
    }

    private static InitiativeCandidate? ConversationLull(ProactiveContext context, ProactiveConfig config)
    {
        if (context.LastUserTurnAt is not DateTimeOffset lastTurn)
            return null;
        TimeSpan silent = context.Now - lastTurn;
        if (silent < TimeSpan.FromMinutes(config.LullMinMinutes) || silent > TimeSpan.FromMinutes(config.LullMaxMinutes))
            return null;
        if (context.LastCompanionSpokeAt is DateTimeOffset spoke && spoke > lastTurn + TimeSpan.FromSeconds(90))
            return null; // the character already spoke up after the user's last message
        if (context.Activity.Idle > TimeSpan.FromMinutes(1))
            return null;
        int userLines = context.RecentHistory.Count(message => message.Role == "user");
        if (userLines < 2)
            return null; // not much of a conversation to continue
        string lastUser = context.RecentHistory.LastOrDefault(message => message.Role == "user")?.Content ?? string.Empty;
        return new InitiativeCandidate(
            InitiativeIntents.ConversationLull,
            0.5 + Math.Min(0.15, userLines * 0.03),
            $"你们刚才在聊天，用户已经安静了{DescribeDuration(silent)}，但人还在电脑前。顺着刚才的话题自然地补一句：一个相关的想法、一点回忆或者一个相关的小问题。不要重复刚才说过的话，不要逼他回答。",
            Clip(lastUser, 120),
            $"对话停顿{DescribeDuration(silent)}",
            $"lull:{lastTurn:yyyyMMddHHmm}",
            AsksQuestion: true,
            BypassesGap: true); // part of a conversation the user is already having
    }

    private static InitiativeCandidate? CharacterShare(ProactiveContext context, ProactiveState state, ProactiveConfig config)
    {
        DateTimeOffset? lastContact = Max(context.LastUserTurnAt, context.LastCompanionSpokeAt);
        // during focused work a friend waits longer before starting a chat, and it scores lower
        bool focused = context.Activity.Category is ActivityCategory.Coding or ActivityCategory.Work or ActivityCategory.Reading;
        double waitMinutes = config.ShareAfterMinutes * (focused ? 2 : 1);
        if (lastContact is DateTimeOffset contact && context.Now - contact < TimeSpan.FromMinutes(waitMinutes))
            return null;
        if (context.Activity.Idle > TimeSpan.FromMinutes(1) || context.Activity.Category is ActivityCategory.Meeting or ActivityCategory.Game or ActivityCategory.Video)
            return null;
        string avoid = state.RecentContents.Count == 0
            ? string.Empty
            : "最近几次你主动说过：" + string.Join(" / ", state.RecentContents.TakeLast(3).Select(item => $"「{Clip(item, 40)}」")) + "，这次换个完全不同的话题。";
        string tone = context.Mood switch
        {
            >= 0.45 => "你现在心情不错，",
            <= 0 => "你现在有点闷，",
            _ => string.Empty,
        };
        return new InitiativeCandidate(
            InitiativeIntents.CharacterShare,
            focused ? 0.4 : context.Mood >= 0.3 ? 0.5 : 0.42,
            $"{tone}已经有一阵没说话了，用户在电脑前。以你自己的身份主动开个话头：分享一件你自己的小事或突然想到的念头，或者抛一个很容易接的轻松问题（二选一、今天的小推荐之类）。{avoid}",
            null,
            "安静了一段时间，角色主动开个话头",
            $"share:{context.Now:yyyyMMddHH}",
            AsksQuestion: true);
    }

    // ------------------------------------------------------------------ helpers

    internal static string DayKey(DateTimeOffset local) => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string PeriodOfDay(DateTimeOffset local) => local.Hour switch
    {
        < 5 => "凌晨",
        < 9 => "早上",
        < 12 => "上午",
        < 14 => "中午",
        < 18 => "下午",
        < 23 => "晚上",
        _ => "深夜",
    };

    internal static string DescribeDuration(TimeSpan span) => span.TotalMinutes switch
    {
        < 2 => "一小会儿",
        < 50 => $"大约{Math.Round(span.TotalMinutes)}分钟",
        < 90 => "差不多一个小时",
        _ => $"大约{Math.Round(span.TotalHours * 2) / 2:0.#}个小时",
    };

    private static string? ReadPresetIntent(string payload)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("preset_intent", out JsonElement intent) ? intent.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    internal static string Clip(string text, int maximum)
    {
        string flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= maximum ? flat : flat[..maximum] + "…";
    }
}
