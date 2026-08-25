using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Events;

internal interface IEventRandomSource
{
    double NextDouble();
}

internal sealed class SecureEventRandomSource : IEventRandomSource
{
    public double NextDouble() => RandomNumberGenerator.GetInt32(0, 1_000_000) / 1_000_000d;
}

internal sealed class EventPolicy
{
    private readonly EventStore _store;
    private readonly IEventRandomSource _random;

    public EventPolicy(EventStore store, IEventRandomSource? random = null)
    {
        _store = store;
        _random = random ?? new SecureEventRandomSource();
    }

    public async Task<EventPolicyDecision> EvaluateAsync(
        EventCandidate candidate,
        EventEvaluationContext context,
        EventPolicySettings rawSettings,
        bool bypassProbability,
        CancellationToken cancellationToken)
    {
        EventPolicySettings settings = rawSettings.Normalize();
        if (!settings.Enabled)
            return EventPolicyDecision.Reject("主动事件已在用户设置中关闭");
        if (!context.IsPetVisible)
            return EventPolicyDecision.Reject("桌宠当前隐藏；不会主动唤醒窗口");
        if (context.IsSessionBusy)
            return EventPolicyDecision.Reject("普通对话、视觉或语音流程正在运行");
        if (IsQuietHours(context.Now.ToLocalTime().TimeOfDay, settings.QuietHoursStart, settings.QuietHoursEnd))
            return EventPolicyDecision.Reject($"当前位于静默时间 {settings.QuietHoursStart:HH:mm}–{settings.QuietHoursEnd:HH:mm}");
        if (candidate.Type == CompanionEventTypes.MemoryCallback && context.Relationship.Familiarity < 0.18)
            return EventPolicyDecision.Reject("熟悉度不足，不主动回顾长期记忆");
        if (candidate.Type == CompanionEventTypes.Absence && context.Relationship.Familiarity < 0.25)
            return EventPolicyDecision.Reject("熟悉度不足，不因一段时间未互动而主动问候");

        DateTimeOffset localNow = context.Now.ToLocalTime();
        DateTimeOffset localDayStart = new(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, localNow.Offset);
        int sentToday = await _store.CountSentSinceAsync(localDayStart.ToUniversalTime(), cancellationToken);
        if (sentToday >= settings.MaxEventsPerDay)
            return EventPolicyDecision.Reject($"今日已达到 {settings.MaxEventsPerDay} 条主动事件上限");

        DateTimeOffset? lastSent = await _store.GetLastSentAtAsync(cancellationToken);
        if (lastSent is not null && context.Now - lastSent < TimeSpan.FromHours(settings.MinimumIntervalHours))
            return EventPolicyDecision.Reject($"距离上一条主动事件不足 {settings.MinimumIntervalHours:0.#} 小时");

        if (!bypassProbability && _random.NextDouble() > candidate.DispatchProbability)
            return EventPolicyDecision.Reject($"通过所有安全策略，但本次低频抽样未命中（概率 {candidate.DispatchProbability:P0}）");

        return EventPolicyDecision.Allow("频率、静默时间、关系门槛与低频抽样均已通过");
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
}
