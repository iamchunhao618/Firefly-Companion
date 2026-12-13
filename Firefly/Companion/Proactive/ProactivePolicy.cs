using System;
using System.Collections.Generic;
using System.Linq;

namespace Firefly.Companion.Proactive;

/// <summary>
/// Decides whether this is a good moment to talk and which reason wins. Global gates first
/// (availability, interruptibility, quiet hours, daily cap, the level's gap stretched by
/// ignore backoff), then per-intent cooldowns and the level's score threshold.
/// </summary>
internal static class ProactivePolicy
{
    public static ProactiveDecision Decide(
        ProactiveContext context,
        ProactiveState state,
        ProactiveSettings settings,
        ProactiveConfig config,
        IReadOnlyList<InitiativeCandidate> candidates)
    {
        List<string> considered = candidates
            .Select(candidate => $"{InitiativeIntents.Label(candidate.Intent)} {candidate.Score:F2}")
            .ToList();
        ProactiveDecision Reject(string reason) => ProactiveDecision.Reject(reason, considered);

        if (settings.Level <= 0)
            return Reject("主动性等级为 0（关闭）");
        if (!context.PetVisible)
            return Reject("桌宠当前隐藏");
        if (context.SessionBusy)
            return Reject("正在对话、说话或处理视觉请求");
        if (context.ActiveMode != "none")
            return Reject($"{context.ActiveMode} 模式运行中，由该模式自己的陪伴逻辑负责开口");
        if (state.SnoozedUntil is DateTimeOffset snoozed && snoozed > context.Now)
            return Reject($"用户要求安静，到 {snoozed.ToLocalTime():HH:mm} 为止");
        if (context.Activity.IsAway)
            return Reject($"用户不在电脑前（已空闲 {IntentGenerators.DescribeDuration(context.Activity.Idle)}）");
        if (context.Activity.Category == ActivityCategory.Meeting)
            return Reject("用户似乎在开会");
        if (candidates.Count == 0)
            return Reject("没有合适的话题");

        ProactiveLevelProfile level = config.LevelProfile(settings.Level);
        bool quiet = IsQuietHours(context.LocalNow.TimeOfDay, settings.QuietStart, settings.QuietEnd);
        string today = IntentGenerators.DayKey(context.LocalNow);
        int countToday = state.DayKey == today ? state.CountToday : 0;
        double backoff = state.BackoffMultiplier(config.IgnoreBackoffFactor, config.IgnoreBackoffMax);
        TimeSpan gap = TimeSpan.FromMinutes(level.MinGapMinutes * backoff);
        TimeSpan sinceInitiative = state.LastInitiativeAt is DateTimeOffset last ? context.Now - last : TimeSpan.MaxValue;
        bool fullscreen = context.Activity.Foreground?.IsFullscreen == true &&
                          context.Activity.Category is ActivityCategory.Game or ActivityCategory.Video;

        if (state.LastAttemptAt is DateTimeOffset attempt && context.Now - attempt < TimeSpan.FromMinutes(config.RetryAfterSkipMinutes) &&
            (state.LastInitiativeAt is null || attempt > state.LastInitiativeAt))
            return Reject("刚刚尝试过但角色选择不开口，稍后再看");
        if (context.LastUserTurnAt is DateTimeOffset userTurn && context.Now - userTurn < TimeSpan.FromMinutes(config.AfterUserTurnMinutes))
            return Reject("用户刚刚说过话，正常对话中不插话");
        if (state.Thread is not null && candidates.All(candidate => candidate.Intent != InitiativeIntents.FollowUpNudge))
            return Reject("上一次主动发言还在等待回应");

        List<string> blocked = [];
        foreach (InitiativeCandidate candidate in candidates)
        {
            string label = InitiativeIntents.Label(candidate.Intent);
            if (quiet && !(candidate.Intent == InitiativeIntents.LateNight && config.LateNightOverridesQuietHours) &&
                candidate.Intent != InitiativeIntents.Preset)
            {
                blocked.Add($"{label}：静默时间");
                continue;
            }
            if (countToday >= level.DailyCap && candidate.Intent != InitiativeIntents.Preset)
            {
                blocked.Add($"{label}：今日已达 {level.DailyCap} 次上限");
                continue;
            }
            if (fullscreen && candidate.Intent != InitiativeIntents.ActivityCuriosity && candidate.Intent != InitiativeIntents.Preset)
            {
                blocked.Add($"{label}：全屏游戏 / 视频中");
                continue;
            }
            TimeSpan required = candidate.BypassesGap ? TimeSpan.FromMinutes(Math.Min(level.MinGapMinutes, 8)) : gap;
            if (sinceInitiative < required)
            {
                blocked.Add($"{label}：距上次主动不足 {required.TotalMinutes:0} 分钟" + (backoff > 1 ? $"（因被忽略放宽 ×{backoff:0.0}）" : string.Empty));
                continue;
            }
            IntentTuning tuning = config.Tuning(candidate.Intent);
            if (state.IntentLastFired.TryGetValue(candidate.Intent, out DateTimeOffset fired) &&
                context.Now - fired < TimeSpan.FromMinutes(tuning.CooldownMinutes))
            {
                blocked.Add($"{label}：冷却中");
                continue;
            }
            if (state.KeyLastFired.ContainsKey(candidate.DedupKey))
            {
                blocked.Add($"{label}：同一件事已经说过");
                continue;
            }
            if (candidate.Score < level.ScoreThreshold && candidate.Intent != InitiativeIntents.Preset)
            {
                blocked.Add($"{label}：分数 {candidate.Score:F2} 低于当前等级门槛 {level.ScoreThreshold:F2}");
                continue;
            }
            return new ProactiveDecision(true, $"选择「{label}」：{candidate.Reason}", candidate, considered);
        }
        return Reject(string.Join("；", blocked));
    }

    internal static bool IsQuietHours(TimeSpan localTime, TimeOnly start, TimeOnly end)
    {
        TimeSpan startTime = start.ToTimeSpan();
        TimeSpan endTime = end.ToTimeSpan();
        if (startTime == endTime)
            return false;
        return startTime < endTime
            ? localTime >= startTime && localTime < endTime
            : localTime >= startTime || localTime < endTime;
    }

    /// <summary>"别打扰我" pauses, "可以说话了" resumes; null when the text is neither.</summary>
    internal static bool? ReadSnoozeRequest(string userText, ProactiveConfig config)
    {
        if (config.UnsnoozePhrases.Any(phrase => userText.Contains(phrase, StringComparison.Ordinal)))
            return false;
        if (config.SnoozePhrases.Any(phrase => userText.Contains(phrase, StringComparison.Ordinal)))
            return true;
        return null;
    }
}
