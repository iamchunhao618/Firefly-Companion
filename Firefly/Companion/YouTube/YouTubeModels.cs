using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Firefly.Companion.YouTube;

internal sealed record YouTubePlaybackState(
    string VideoId,
    string CanonicalUrl,
    string Title,
    string Channel,
    double CurrentTime,
    double Duration,
    bool Paused,
    bool Ended,
    bool Seeking,
    double PlaybackRate,
    bool Visible,
    DateTimeOffset CapturedAt);

internal sealed record YouTubeBridgeState(
    bool BridgeRunning,
    bool BrowserConnected,
    long Revision,
    string BaseUrl,
    YouTubePlaybackState? Playback)
{
    public static YouTubeBridgeState Stopped { get; } = new(false, false, 0, "http://127.0.0.1:31879/", null);
}

internal sealed record YouTubeTimelineEvent(
    [property: JsonPropertyName("event_id")] string EventId,
    [property: JsonPropertyName("start_seconds")] double StartSeconds,
    [property: JsonPropertyName("end_seconds")] double EndSeconds,
    [property: JsonPropertyName("reaction_at_seconds")] double ReactionAtSeconds,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("event_type")] string EventType,
    [property: JsonPropertyName("salience")] double Salience,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("dialogue_intensity")] double DialogueIntensity,
    [property: JsonPropertyName("reaction_angles")] IReadOnlyList<string> ReactionAngles,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags);

internal sealed record YouTubeTimeline(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("video_title")] string VideoTitle,
    [property: JsonPropertyName("video_summary")] string VideoSummary,
    [property: JsonPropertyName("events")] IReadOnlyList<YouTubeTimelineEvent> Events);

internal sealed record YouTubeCompanionSnapshot(
    bool IsRunning,
    bool IsPaused,
    bool BridgeRunning,
    bool BrowserConnected,
    string VideoTitle,
    double CurrentTime,
    double Duration,
    string AnalysisStatus,
    int TimelineEvents,
    int EvaluatedEvents,
    int CommentsSpoken,
    string LastDecision,
    string LastError);
