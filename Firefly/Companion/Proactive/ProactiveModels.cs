using Firefly.Companion.Events;
using Firefly.Companion.LLM;
using System;
using System.Collections.Generic;

namespace Firefly.Companion.Proactive;

/// <summary>What the user is doing in the foreground, coarse enough to keep window titles private.</summary>
internal enum ActivityCategory
{
    Unknown,
    Work,
    Coding,
    Reading,
    Browsing,
    Video,
    Music,
    Game,
    Chat,
    Meeting,
    Companion,
}

internal sealed record ForegroundInfo(string ProcessName, string Title, bool IsFullscreen, ActivityCategory Category);

/// <summary>One raw observation of the desktop (system idle time and foreground window).</summary>
internal sealed record ActivitySample(DateTimeOffset At, TimeSpan Idle, ForegroundInfo? Foreground);

/// <summary>Derived presence: away / just returned / how long the user has been at the computer.</summary>
internal sealed record ActivityState(
    TimeSpan Idle,
    bool IsAway,
    TimeSpan? ReturnedAfter,
    TimeSpan ActiveStreak,
    ForegroundInfo? Foreground,
    ActivityCategory? PreviousCategory,
    TimeSpan CurrentCategoryFor)
{
    public static ActivityState Unknown { get; } = new(TimeSpan.Zero, false, null, TimeSpan.Zero, null, null, TimeSpan.Zero);
    public ActivityCategory Category => Foreground?.Category ?? ActivityCategory.Unknown;
}

/// <summary>A remembered plan or experience the character could follow up on.</summary>
internal sealed record MemoryHook(string NodeId, string Kind, string Content, DateTimeOffset OccurredAt, double Importance);

/// <summary>Everything the engine knows at one tick. All times are UTC except <see cref="LocalNow"/>.</summary>
internal sealed record ProactiveContext(
    DateTimeOffset Now,
    DateTimeOffset LocalNow,
    ActivityState Activity,
    bool PetVisible,
    bool SessionBusy,
    string ActiveMode,
    DateTimeOffset? LastUserTurnAt,
    DateTimeOffset? LastCompanionSpokeAt,
    IReadOnlyList<ChatMessage> RecentHistory,
    string AffectMode,
    double Mood,
    DateTimeOffset? LastInteractionAt,
    IReadOnlyList<MemoryHook> MemoryHooks,
    IReadOnlyList<CompanionEventRecord> DuePresets);

/// <summary>A reason to start talking, with the stage direction the character receives.</summary>
internal sealed record InitiativeCandidate(
    string Intent,
    double Score,
    string Direction,
    string? RetrievalQuery,
    string Reason,
    string DedupKey,
    bool AsksQuestion,
    bool BypassesGap = false,
    string? PresetEventId = null,
    string? MemoryNodeId = null);

internal sealed record ProactiveDecision(bool Allowed, string Reason, InitiativeCandidate? Candidate, IReadOnlyList<string> Considered)
{
    public static ProactiveDecision Reject(string reason, IReadOnlyList<string>? considered = null) =>
        new(false, reason, null, considered ?? []);
}

/// <summary>What happened when the character tried to speak.</summary>
internal sealed record InitiativeDelivery(bool Delivered, bool Skipped, string Content, string Reason)
{
    public static InitiativeDelivery Busy { get; } = new(false, false, string.Empty, "另一轮对话正在进行");
}

/// <summary>User-facing knobs, read from user-settings.json on every tick.</summary>
internal sealed record ProactiveSettings(
    int Level,
    bool Voice,
    bool ActivityAwareness,
    bool ShareWindowTitles,
    TimeOnly QuietStart,
    TimeOnly QuietEnd)
{
    public static ProactiveSettings Default { get; } = new(2, true, true, false, new TimeOnly(23, 30), new TimeOnly(8, 0));

    public ProactiveSettings Normalize() => this with { Level = Math.Clamp(Level, 0, 4) };
}

/// <summary>An initiative that is waiting for the user's reaction.</summary>
internal sealed record OpenThread(
    string EventId,
    string Intent,
    string Content,
    DateTimeOffset At,
    bool AsksQuestion,
    bool FollowUpSent);

/// <summary>Engine memory that survives restarts (stored as JSON in the events database).</summary>
internal sealed record ProactiveState
{
    public DateTimeOffset? LastInitiativeAt { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public int ConsecutiveIgnored { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public string DayKey { get; init; } = "";
    public int CountToday { get; init; }
    public string LastGreetingDay { get; init; } = "";
    public Dictionary<string, DateTimeOffset> IntentLastFired { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> KeyLastFired { get; init; } = new(StringComparer.Ordinal);
    public List<string> RecentContents { get; init; } = [];
    public OpenThread? Thread { get; init; }
    public int Engaged { get; init; }
    public int Ignored { get; init; }

    public double BackoffMultiplier(double factor, double maximum) =>
        Math.Min(maximum, Math.Pow(Math.Max(1, factor), Math.Max(0, ConsecutiveIgnored)));
}

/// <summary>One line of the engine's reasoning, shown in Event Lab and written to logs/proactive.jsonl.</summary>
internal sealed record ProactiveDiagnostic(DateTimeOffset At, bool Spoke, string Intent, string Reason, IReadOnlyList<string> Considered)
{
    public string DisplayText =>
        $"{At.ToLocalTime():MM-dd HH:mm:ss} · {(Spoke ? "开口" : "未开口")} · {Intent}\n{Reason}" +
        (Considered.Count == 0 ? string.Empty : "\n候选：" + string.Join("；", Considered));
}

internal static class InitiativeIntents
{
    public const string Greeting = "greeting";
    public const string WelcomeBack = "welcome_back";
    public const string FocusBreak = "focus_break";
    public const string ActivityCuriosity = "activity_curiosity";
    public const string ConversationLull = "conversation_lull";
    public const string MemoryFollowUp = "memory_followup";
    public const string CharacterShare = "character_share";
    public const string Lunch = "time_lunch";
    public const string Evening = "time_evening";
    public const string LateNight = "time_late_night";
    public const string FollowUpNudge = "followup_nudge";
    public const string Preset = CompanionEventTypes.Preset;

    public static string Label(string intent) => intent switch
    {
        Greeting => "开场问候",
        WelcomeBack => "欢迎回来",
        FocusBreak => "专注后休息",
        ActivityCuriosity => "好奇当前活动",
        ConversationLull => "话题延续",
        MemoryFollowUp => "计划跟进",
        CharacterShare => "角色分享",
        Lunch => "午饭时间",
        Evening => "傍晚收尾",
        LateNight => "深夜关心",
        FollowUpNudge => "轻声追问",
        Preset => "预设互动",
        _ => intent,
    };
}

internal static class InitiativeText
{
    /// <summary>The model's way of declining to start a conversation ("[SKIP]", "［SKIP］", "跳过").</summary>
    public static bool LooksLikeSkip(string text)
    {
        string head = text.TrimStart().TrimStart('［', '[', '【', '(', '（').TrimStart();
        return head.StartsWith("SKIP", StringComparison.OrdinalIgnoreCase) || head.StartsWith("跳过", StringComparison.Ordinal);
    }
}
