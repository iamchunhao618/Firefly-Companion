namespace Firefly.GameCaptureProbe.Observer;

public sealed class GameSessionStateReducer
{
    private readonly Queue<string> _recentEvents = new();
    private bool _deathLatched;
    private int _deathCount;
    private GameSessionState _state = new(
        "unknown",
        "unknown",
        Array.Empty<string>(),
        0,
        false,
        false,
        null,
        string.Empty);

    public GameSessionState Current => _state;

    public GameSessionState Apply(GameObserverResult result)
    {
        GameObservation observation = result.Observation;
        if (observation.PlayerState.Dead == true && !_deathLatched && observation.Confidence >= 0.5)
        {
            _deathCount++;
            _deathLatched = true;
            AddEvent($"player_dead #{_deathCount}");
        }
        else if (observation.PlayerState.Dead == false)
        {
            _deathLatched = false;
        }

        foreach (string visibleEvent in observation.VisibleEvents.Take(6))
            AddEvent(visibleEvent);

        DateTimeOffset? lastMajorEvent = observation.Salience >= 0.75
            ? result.ObservedAt
            : _state.LastMajorEventAt;
        _state = new GameSessionState(
            Limit(observation.SceneType, 80),
            Limit(observation.SceneSummary, 400),
            _recentEvents.ToArray(),
            _deathCount,
            observation.DialogueVisible,
            observation.Cutscene,
            lastMajorEvent,
            result.ObservationId);
        return _state;
    }

    private void AddEvent(string value)
    {
        string normalized = Limit(value.Trim(), 200);
        if (normalized.Length == 0)
            return;
        if (_recentEvents.LastOrDefault()?.Equals(normalized, StringComparison.OrdinalIgnoreCase) == true)
            return;
        _recentEvents.Enqueue(normalized);
        while (_recentEvents.Count > 20)
            _recentEvents.Dequeue();
    }

    private static string Limit(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum];
}
