using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Firefly.Companion.Game;

internal enum GameCommentaryMode
{
    Quiet,
    Normal,
    Chatty,
}

internal sealed record GameCompanionOptions(
    GameCommentaryMode CommentaryMode,
    bool BlockSpoilers,
    bool BlockBackseatGaming,
    bool CustomFrequencyEnabled = false,
    int TargetIntervalSeconds = 30,
    int MinimumIntervalSeconds = 20,
    int MaximumPerTenMinutes = 20,
    double MinimumScore = 0.42,
    bool ExperimentalAlwaysRespond = false,
    bool ExperimentalDisableStaleRejection = false,
    bool TalkDuringCutscenes = true,
    double VisionIntervalSeconds = 0,
    int VisionConcurrency = 2)
{
    /// <summary>Seconds between vision requests: explicit setting, else by commentary mode.</summary>
    public double EffectiveVisionIntervalSeconds => VisionIntervalSeconds > 0
        ? Math.Clamp(VisionIntervalSeconds, 1, 120)
        : CommentaryMode switch
        {
            GameCommentaryMode.Quiet => 15,
            GameCommentaryMode.Chatty => 5,
            _ => 8,
        };
}

internal sealed record GameCapturedPixels(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    int Width,
    int Height,
    byte[] BgraPixels);

internal sealed record GameFrameAnalysis(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    double MeanAbsoluteDifference,
    double HistogramDistance,
    double HashDistance,
    double SceneChangeScore,
    bool IsBaseline);

internal sealed record GameSamplingDecision(
    bool Selected,
    string Reason,
    string Activity);

internal sealed record GameTemporalFrame(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    int Width,
    int Height,
    byte[] BgraPixels,
    GameFrameAnalysis Analysis,
    string SelectionReason);

internal sealed record GamePlayerState(
    [property: JsonPropertyName("health")] string Health,
    [property: JsonPropertyName("dead")] bool? Dead);

internal sealed record GameObservation(
    [property: JsonPropertyName("scene_type")] string SceneType,
    [property: JsonPropertyName("scene_summary")] string SceneSummary,
    [property: JsonPropertyName("visible_events")] IReadOnlyList<string> VisibleEvents,
    [property: JsonPropertyName("player_state")] GamePlayerState PlayerState,
    [property: JsonPropertyName("dialogue_visible")] bool DialogueVisible,
    [property: JsonPropertyName("cutscene")] bool Cutscene,
    [property: JsonPropertyName("salience")] double Salience,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("uncertainty")] IReadOnlyList<string> Uncertainty);

internal sealed record GameObserverResult(
    string ObservationId,
    DateTimeOffset ObservedAt,
    GameObservation Observation,
    double TimeToHeadersMilliseconds,
    double TotalMilliseconds,
    int SourceFrameCount,
    long OldestFrameId,
    long NewestFrameId);

internal sealed record GameSessionState(
    string CurrentScene,
    string CurrentActivity,
    IReadOnlyList<string> RecentEvents,
    int DeathCount,
    bool DialogueVisible,
    bool Cutscene,
    DateTimeOffset? LastMajorEventAt,
    string LastObservationId)
{
    public static GameSessionState Empty { get; } = new(
        "unknown",
        "unknown",
        Array.Empty<string>(),
        0,
        false,
        false,
        null,
        string.Empty);
}

internal sealed record GameCommentaryDecision(
    string CandidateId,
    bool Accepted,
    double Score,
    string Reason,
    string Recommendation,
    string EventSignature,
    DateTimeOffset? NextAllowedAt);

internal sealed record GameCommentaryRequest(
    string SessionId,
    string ObservationId,
    string CandidateId,
    string UserPrompt,
    string UntrustedGameContext);

internal sealed record GameCompanionSnapshot(
    string SessionId,
    string WindowName,
    bool IsRunning,
    bool IsPaused,
    long CapturedFrames,
    long AnalyzedFrames,
    long SelectedFrames,
    double CaptureFramesPerSecond,
    double AnalysisFramesPerSecond,
    long VisionCalls,
    string CurrentScene,
    int DeathCount,
    double LastSalience,
    double LastPolicyScore,
    string LastDecision,
    DateTimeOffset? NextCommentaryAllowedAt)
{
    public GameCompanionHealth Health { get; init; } = GameCompanionHealth.Empty;
}

/// <summary>Long-run health of a companion session (shown in the inspector and logged).</summary>
internal sealed record GameCompanionHealth(
    DateTimeOffset? LastFrameAt,
    long VisionSucceeded,
    long VisionFailed,
    long VisionSuperseded,
    double AverageVisionMilliseconds,
    int VisionInFlight,
    DateTimeOffset? BreakerOpenUntil,
    int CaptureRefreshes,
    int CommentaryCount,
    string Story)
{
    public static GameCompanionHealth Empty { get; } = new(null, 0, 0, 0, 0, 0, null, 0, 0, string.Empty);

    public string DisplayText =>
        $"视觉 成功 {VisionSucceeded} / 失败 {VisionFailed} / 过时 {VisionSuperseded} · 平均 {AverageVisionMilliseconds / 1000:0.0}s · 进行中 {VisionInFlight}" +
        (BreakerOpenUntil is DateTimeOffset until && until > DateTimeOffset.UtcNow ? $" · 熔断到 {until.ToLocalTime():HH:mm:ss}" : string.Empty) +
        $"\n最近一帧 {(LastFrameAt is DateTimeOffset frame ? $"{(DateTimeOffset.UtcNow - frame).TotalSeconds:0}s 前" : "无")} · 捕获刷新 {CaptureRefreshes} 次 · 评论 {CommentaryCount} 条";
}
