using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Game;

/// <summary>
/// What the character remembers of the current play session: a rolling "story so far"
/// summary plus the last few moments with their age. Without it the commentary only ever
/// saw the newest screenshot and forgot everything older than a few minutes.
/// </summary>
internal sealed class GameStoryMemory
{
    private const int MaxMoments = 60;
    private readonly object _gate = new();
    private readonly List<Moment> _moments = [];
    private readonly Func<string, string, CancellationToken, Task<string>>? _summarize;
    private readonly int _summaryEvery;
    private readonly TimeSpan _summaryAtLeastEvery;
    private int _unsummarized;
    private DateTimeOffset _lastSummaryAt;
    private Task? _summaryTask;

    /// <param name="summarize">(previous story, new moments) → updated story; null keeps a plain event list.</param>
    public GameStoryMemory(
        Func<string, string, CancellationToken, Task<string>>? summarize,
        DateTimeOffset startedAt,
        int summaryEvery = 8,
        TimeSpan? summaryAtLeastEvery = null)
    {
        _summarize = summarize;
        _summaryEvery = Math.Max(2, summaryEvery);
        _summaryAtLeastEvery = summaryAtLeastEvery ?? TimeSpan.FromMinutes(4);
        StartedAt = startedAt;
        _lastSummaryAt = startedAt;
    }

    private sealed record Moment(DateTimeOffset At, string Scene, string Summary, IReadOnlyList<string> Events, double Salience, bool Spoken);

    public DateTimeOffset StartedAt { get; }
    public string StorySoFar { get; private set; } = string.Empty;
    public int MomentCount { get { lock (_gate) return _moments.Count; } }
    public int SummaryFailures { get; private set; }

    public void Add(GameObserverResult result)
    {
        GameObservation observation = result.Observation;
        if (observation.Confidence < 0.2 || string.IsNullOrWhiteSpace(observation.SceneSummary) && observation.VisibleEvents.Count == 0)
            return;
        lock (_gate)
        {
            _moments.Add(new Moment(result.ObservedAt, observation.SceneType, Clip(observation.SceneSummary, 160),
                observation.VisibleEvents.Take(3).Select(item => Clip(item, 80)).ToList(), observation.Salience, false));
            if (_moments.Count > MaxMoments)
                _moments.RemoveRange(0, _moments.Count - MaxMoments);
            _unsummarized++;
        }
    }

    /// <summary>Records what the character said so the story includes her own reactions.</summary>
    public void AddSpoken(DateTimeOffset at, string text)
    {
        lock (_gate)
        {
            _moments.Add(new Moment(at, "companion", $"（你说：{Clip(text, 80)}）", [], 0, true));
            if (_moments.Count > MaxMoments)
                _moments.RemoveRange(0, _moments.Count - MaxMoments);
        }
    }

    /// <summary>Starts a background summary when enough has happened; never blocks the caller.</summary>
    public void MaybeSummarize(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_summarize is null)
            return;
        lock (_gate)
        {
            if (_summaryTask is { IsCompleted: false })
                return;
            bool enough = _unsummarized >= _summaryEvery || (_unsummarized >= 3 && now - _lastSummaryAt >= _summaryAtLeastEvery);
            if (!enough)
                return;
            string fresh = Render(_moments.TakeLast(_unsummarized + 4).ToList(), now, includeSpoken: true);
            int taken = _unsummarized;
            _unsummarized = 0;
            _lastSummaryAt = now;
            string previous = StorySoFar;
            _summaryTask = Task.Run(async () =>
            {
                try
                {
                    string updated = (await _summarize(previous, fresh, cancellationToken).ConfigureAwait(false)).Trim();
                    if (updated.Length > 0)
                        StorySoFar = Clip(updated, 600);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception)
                {
                    // keep the old story; the recent moments still carry the context
                    SummaryFailures++;
                    lock (_gate)
                        _unsummarized += taken;
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Context block for commentary and for answering the user during play.</summary>
    public string BuildContext(DateTimeOffset now, int recent = 6)
    {
        List<Moment> moments;
        lock (_gate)
            moments = _moments.TakeLast(recent).ToList();
        StringBuilder text = new();
        text.AppendLine($"session_length: 已经陪着玩了{Describe(now - StartedAt)}");
        if (StorySoFar.Length > 0)
            text.AppendLine($"story_so_far: {StorySoFar}");
        if (moments.Count > 0)
            text.AppendLine("recent_moments（越靠后越新）:\n" + Render(moments, now, includeSpoken: true));
        return text.ToString().TrimEnd();
    }

    /// <summary>One sentence for long-term memory when the session ends; empty when too little happened.</summary>
    public string BuildEpisode(string windowName, DateTimeOffset endedAt)
    {
        TimeSpan length = endedAt - StartedAt;
        if (length < TimeSpan.FromMinutes(5) || MomentCount < 3)
            return string.Empty;
        string what = StorySoFar.Length > 0 ? StorySoFar : string.Join("；", _moments.Where(item => !item.Spoken).TakeLast(5).Select(item => item.Summary));
        return Clip($"用户在 {endedAt.ToLocalTime():M月d日} 玩了{Describe(length)}「{windowName}」，我在旁边陪着看。{what}", 400);
    }

    private static string Render(IReadOnlyList<Moment> moments, DateTimeOffset now, bool includeSpoken) =>
        string.Join("\n", moments
            .Where(item => includeSpoken || !item.Spoken)
            .Select(item => $"- {Describe(now - item.At)}前 [{item.Scene}] {item.Summary}" +
                            (item.Events.Count > 0 ? "；" + string.Join("、", item.Events) : string.Empty)));

    internal static string Describe(TimeSpan span) => span.TotalSeconds switch
    {
        < 60 => $"{Math.Max(1, Math.Round(span.TotalSeconds))}秒",
        < 3600 => $"{Math.Round(span.TotalMinutes)}分钟",
        _ => $"{span.TotalHours:0.#}小时",
    };

    private static string Clip(string text, int maximum)
    {
        string flat = text.Replace('\n', ' ').Trim();
        return flat.Length <= maximum ? flat : flat[..maximum] + "…";
    }
}
