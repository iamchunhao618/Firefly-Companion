using System.Text.Json.Serialization;

namespace Firefly.GameCaptureProbe.Observer;

public sealed record GamePlayerState(
    [property: JsonPropertyName("health")] string Health,
    [property: JsonPropertyName("dead")] bool? Dead);

public sealed record GameObservation(
    [property: JsonPropertyName("scene_type")] string SceneType,
    [property: JsonPropertyName("scene_summary")] string SceneSummary,
    [property: JsonPropertyName("visible_events")] IReadOnlyList<string> VisibleEvents,
    [property: JsonPropertyName("player_state")] GamePlayerState PlayerState,
    [property: JsonPropertyName("dialogue_visible")] bool DialogueVisible,
    [property: JsonPropertyName("cutscene")] bool Cutscene,
    [property: JsonPropertyName("salience")] double Salience,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("uncertainty")] IReadOnlyList<string> Uncertainty);

public sealed record GameObserverResult(
    string ObservationId,
    DateTimeOffset ObservedAt,
    GameObservation Observation,
    double TimeToHeadersMilliseconds,
    double TotalMilliseconds,
    int SourceFrameCount);

public sealed record GameSessionState(
    string CurrentScene,
    string CurrentActivity,
    IReadOnlyList<string> RecentEvents,
    int DeathCount,
    bool DialogueVisible,
    bool Cutscene,
    DateTimeOffset? LastMajorEventAt,
    string LastObservationId);
