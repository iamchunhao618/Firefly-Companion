using Firefly.Companion.Events;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Proactive;

/// <summary>
/// Proactive Interaction Engine. Every tick it samples presence, asks the generators for
/// reasons to talk, lets the policy pick one (or none), and has the character speak through
/// the normal voice pipeline. It then watches whether the user answers: an answer opens a
/// normal conversation and resets backoff; silence while the user is present counts as
/// ignored and stretches the next gap; the user leaving closes the thread without penalty.
/// </summary>
internal sealed class ProactiveEngine : IDisposable
{
    private const string StateKey = "engine";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly EventStore _store;
    private readonly IActivityProbe _probe;
    private readonly ActivityTracker _tracker;
    private readonly Func<ActivityState, CancellationToken, Task<ProactiveContext>> _contextProvider;
    private readonly Func<ProactiveSettings> _settingsProvider;
    private readonly Func<InitiativeCandidate, ProactiveSettings, CancellationToken, Task<InitiativeDelivery>> _deliver;
    private readonly Func<DateTimeOffset> _clock;
    private readonly string? _logPath;
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<ProactiveDiagnostic> _diagnostics = [];
    private ProactiveState? _state;
    private string? _lastLoggedReason;
    private Task? _loop;

    public ProactiveEngine(
        EventStore store,
        IActivityProbe probe,
        Func<ProactiveConfig> config,
        Func<ActivityState, CancellationToken, Task<ProactiveContext>> contextProvider,
        Func<ProactiveSettings> settingsProvider,
        Func<InitiativeCandidate, ProactiveSettings, CancellationToken, Task<InitiativeDelivery>> deliver,
        Func<DateTimeOffset>? clock = null,
        string? logPath = null)
    {
        _store = store;
        _probe = probe;
        Config = config;
        _tracker = new ActivityTracker(config);
        _contextProvider = contextProvider;
        _settingsProvider = settingsProvider;
        _deliver = deliver;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logPath = logPath;
    }

    public Func<ProactiveConfig> Config { get; }

    public event EventHandler? StateChanged;

    public ActivityState Activity => _tracker.Current;
    public DateTimeOffset? LastTickAt { get; private set; }
    public bool IsPaused { get; private set; }

    public void Start()
    {
        if (_loop is not null)
            return;
        _loop = RunAsync(_lifetime.Token);
    }

    public void Pause() => IsPaused = true;
    public void Resume() => IsPaused = false;

    public IReadOnlyList<ProactiveDiagnostic> Diagnostics
    {
        get
        {
            lock (_diagnostics)
                return _diagnostics.ToArray();
        }
    }

    public async Task<ProactiveState> GetStateAsync(CancellationToken cancellationToken)
    {
        if (_state is not null)
            return _state;
        string? json = await _store.GetStateAsync(StateKey, cancellationToken);
        try
        {
            _state = json is null ? new ProactiveState() : JsonSerializer.Deserialize<ProactiveState>(json, JsonOptions) ?? new ProactiveState();
        }
        catch (JsonException)
        {
            _state = new ProactiveState();
        }
        return _state;
    }

    /// <summary>Replaces the engine state (tests and Event Lab "reset").</summary>
    internal Task SeedStateAsync(ProactiveState state, CancellationToken cancellationToken) => SaveAsync(state, cancellationToken);

    private async Task SaveAsync(ProactiveState state, CancellationToken cancellationToken)
    {
        _state = state;
        await _store.SetStateAsync(StateKey, JsonSerializer.Serialize(state, JsonOptions), cancellationToken);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken); // let the voice service warm up
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(force: false, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // proactive behaviour is optional and must never take the companion down
                    Record(new ProactiveDiagnostic(_clock(), false, "error", $"主动引擎异常：{ex.Message}", []));
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(Config().TickSeconds, 5, 600)), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// One evaluation. <paramref name="force"/> (Event Lab "试一次") ignores the gap, cooldowns and
    /// score threshold, but never the availability gates (hidden, busy, away, meeting).
    /// </summary>
    public async Task<ProactiveDiagnostic> TickAsync(bool force, CancellationToken cancellationToken)
    {
        if (!await _tickLock.WaitAsync(0, cancellationToken))
            return new ProactiveDiagnostic(_clock(), false, "none", "上一次检查尚未结束", []);
        try
        {
            DateTimeOffset now = _clock();
            LastTickAt = now;
            ActivityState activity = _tracker.Update(_probe.Sample(now));
            ProactiveSettings settings = _settingsProvider().Normalize();
            ProactiveConfig config = Config();
            ProactiveContext context = await _contextProvider(activity, cancellationToken);
            ProactiveState state = await GetStateAsync(cancellationToken);

            state = await UpdateThreadAsync(context, state, config, cancellationToken);
            if (IsPaused && !force)
                return Record(new ProactiveDiagnostic(now, false, "none", "主动互动已暂停", []));

            IReadOnlyList<InitiativeCandidate> candidates = IntentGenerators.Generate(context, state, settings, config);
            ProactiveDecision decision = force
                ? ForceDecision(context, state, settings, config, candidates)
                : ProactivePolicy.Decide(context, state, settings, config, candidates);
            if (!decision.Allowed || decision.Candidate is not InitiativeCandidate chosen)
                return Record(new ProactiveDiagnostic(now, false, "none", decision.Reason, decision.Considered));

            return await DeliverAsync(chosen, decision, context, state, settings, cancellationToken);
        }
        finally
        {
            _tickLock.Release();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static ProactiveDecision ForceDecision(
        ProactiveContext context, ProactiveState state, ProactiveSettings settings, ProactiveConfig config,
        IReadOnlyList<InitiativeCandidate> candidates)
    {
        // run the policy with everything that is about timing relaxed
        ProactiveState relaxed = state with
        {
            LastInitiativeAt = null,
            LastAttemptAt = null,
            ConsecutiveIgnored = 0,
            SnoozedUntil = null,
            CountToday = 0,
            IntentLastFired = new(StringComparer.Ordinal),
            KeyLastFired = new(StringComparer.Ordinal),
            Thread = null,
        };
        ProactiveConfig permissive = config with
        {
            Levels = config.Levels.ToDictionary(pair => pair.Key, pair => pair.Value with { ScoreThreshold = 0 }),
        };
        ProactiveContext present = context with { LastUserTurnAt = null };
        IReadOnlyList<InitiativeCandidate> pool = candidates.Count > 0
            ? candidates
            : IntentGenerators.Generate(present, relaxed, settings, permissive);
        ProactiveDecision decision = ProactivePolicy.Decide(present, relaxed, settings with { Level = Math.Max(1, settings.Level) }, permissive, pool);
        if (decision.Allowed || pool.Count > 0)
            return decision;
        // nothing applies right now: fall back to a casual opener so "试一次" always has something
        InitiativeCandidate opener = new(
            InitiativeIntents.CharacterShare, 0.5,
            "Event Lab 里的手动测试：现在没有特别的事，以你自己的身份自然地开个话头，分享一件小事或抛一个容易接的轻松问题。",
            null, "手动触发", $"manual:{context.Now:yyyyMMddHHmmss}", AsksQuestion: true);
        return ProactivePolicy.Decide(present, relaxed, settings with { Level = Math.Max(1, settings.Level) }, permissive, [opener]);
    }

    private async Task<ProactiveDiagnostic> DeliverAsync(
        InitiativeCandidate chosen,
        ProactiveDecision decision,
        ProactiveContext context,
        ProactiveState state,
        ProactiveSettings settings,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = context.Now;
        CompanionEventRecord? record = chosen.PresetEventId is string presetId
            ? await _store.GetAsync(presetId, cancellationToken)
            : await _store.TryCreateAsync(new EventCandidate(
                chosen.Intent,
                (int)Math.Round(chosen.Score * 100),
                chosen.Reason,
                JsonSerializer.Serialize(new { intent = chosen.Intent, direction = chosen.Direction, score = chosen.Score }),
                $"{chosen.DedupKey}:{now:yyyyMMddHHmmss}",
                now), cancellationToken);

        InitiativeDelivery delivery = await _deliver(chosen, settings, cancellationToken);
        DateTimeOffset after = _clock();
        if (!delivery.Delivered)
        {
            if (record is not null)
                await _store.MarkAsync(record.Id, CompanionEventStatuses.Ignored, null,
                    delivery.Skipped ? "角色判断此刻不适合开口（[SKIP]）" : delivery.Reason, cancellationToken);
            ProactiveState retried = state with
            {
                LastAttemptAt = after,
                // a skipped reason is still "used" for its cooldown so it is not retried right away
                IntentLastFired = delivery.Skipped ? With(state.IntentLastFired, chosen.Intent, after) : state.IntentLastFired,
            };
            await SaveAsync(retried, cancellationToken);
            return Record(new ProactiveDiagnostic(now, false, chosen.Intent,
                delivery.Skipped ? $"{decision.Reason}；角色选择不开口" : $"{decision.Reason}；未能开口：{delivery.Reason}", decision.Considered));
        }

        if (record is not null)
            await _store.MarkAsync(record.Id, CompanionEventStatuses.Sent, delivery.Content, null, cancellationToken);
        string today = IntentGenerators.DayKey(context.LocalNow);
        List<string> recent = [.. state.RecentContents, delivery.Content];
        if (recent.Count > 6)
            recent.RemoveRange(0, recent.Count - 6);
        OpenThread? thread = state.Thread;
        if (chosen.Intent == InitiativeIntents.FollowUpNudge && thread is not null)
            thread = thread with { FollowUpSent = true };
        else
            thread = new OpenThread(record?.Id ?? string.Empty, chosen.Intent, delivery.Content, after, chosen.AsksQuestion, false);
        ProactiveState updated = state with
        {
            LastInitiativeAt = after,
            LastAttemptAt = after,
            DayKey = today,
            CountToday = (state.DayKey == today ? state.CountToday : 0) + 1,
            LastGreetingDay = chosen.Intent == InitiativeIntents.Greeting ? today : state.LastGreetingDay,
            IntentLastFired = With(state.IntentLastFired, chosen.Intent, after),
            KeyLastFired = Prune(With(state.KeyLastFired, chosen.DedupKey, after), after),
            RecentContents = recent,
            Thread = thread,
        };
        if (chosen.Intent == InitiativeIntents.WelcomeBack)
            _tracker.ConsumeReturn();
        await SaveAsync(updated, cancellationToken);
        return Record(new ProactiveDiagnostic(now, true, chosen.Intent, $"{decision.Reason}；说了：{IntentGenerators.Clip(delivery.Content, 60)}", decision.Considered));
    }

    /// <summary>Closes the open thread when the user answered, left, or let it pass.</summary>
    private async Task<ProactiveState> UpdateThreadAsync(ProactiveContext context, ProactiveState state, ProactiveConfig config, CancellationToken cancellationToken)
    {
        if (state.Thread is not OpenThread thread)
            return state;
        string? status = null;
        string? reason = null;
        int ignored = state.ConsecutiveIgnored;
        if (context.LastUserTurnAt is DateTimeOffset reply && reply > thread.At)
            return await CloseAsync(CompanionEventStatuses.Replied, null, state with { ConsecutiveIgnored = 0, Engaged = state.Engaged + 1 });
        if (context.Activity.IsAway)
        {
            status = CompanionEventStatuses.Expired;
            reason = "用户离开了电脑，不计为忽略";
        }
        else if (context.Now - thread.At > TimeSpan.FromMinutes(config.ReplyWindowMinutes))
        {
            // Only a user who kept using the computer after the character spoke has "ignored" it;
            // no input since then means they probably did not see or hear it.
            bool usedComputerSince = context.Activity.Idle + TimeSpan.FromSeconds(30) < context.Now - thread.At &&
                                     context.Activity.Idle < TimeSpan.FromMinutes(3);
            if (!thread.AsksQuestion)
            {
                // a remark ("喝口水吧") expects no answer; silence is not a rejection
                status = CompanionEventStatuses.Sent;
                reason = null;
            }
            else if (usedComputerSince)
            {
                status = CompanionEventStatuses.Ignored;
                reason = "用户在电脑前但没有回应";
                ignored++;
            }
            else
            {
                status = CompanionEventStatuses.Expired;
                reason = "说完之后用户没有操作电脑，可能没看到，不计为忽略";
            }
        }
        if (status is null)
            return state;
        return await CloseAsync(status, reason, state with
        {
            ConsecutiveIgnored = ignored,
            Ignored = state.Ignored + (status == CompanionEventStatuses.Ignored ? 1 : 0),
        });

        async Task<ProactiveState> CloseAsync(string newStatus, string? why, ProactiveState next)
        {
            if (thread.EventId.Length > 0)
                await _store.MarkAsync(thread.EventId, newStatus, null, why, cancellationToken);
            ProactiveState closed = next with { Thread = null };
            await SaveAsync(closed, cancellationToken);
            Record(new ProactiveDiagnostic(context.Now, false, thread.Intent,
                newStatus == CompanionEventStatuses.Replied ? "用户回应了上一次主动发言"
                : why is null ? "上一次主动发言（不需要回答）已结束" : $"上一次主动发言结束：{why}", []));
            return closed;
        }
    }

    /// <summary>Called after every real user turn: closes threads early and handles "别打扰我".</summary>
    public async Task NotifyUserTurnAsync(string userText, CancellationToken cancellationToken)
    {
        ProactiveState state = await GetStateAsync(cancellationToken);
        bool? snooze = ProactivePolicy.ReadSnoozeRequest(userText, Config());
        if (snooze is null)
            return;
        DateTimeOffset now = _clock();
        ProactiveState updated = state with
        {
            SnoozedUntil = snooze.Value ? now + TimeSpan.FromMinutes(Config().SnoozeMinutes) : null,
            Thread = snooze.Value ? null : state.Thread,
        };
        await SaveAsync(updated, cancellationToken);
        Record(new ProactiveDiagnostic(now, false, "snooze",
            snooze.Value ? $"用户要求安静，暂停主动开口到 {updated.SnoozedUntil!.Value.ToLocalTime():HH:mm}" : "用户表示可以说话了，恢复主动互动", []));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private ProactiveDiagnostic Record(ProactiveDiagnostic diagnostic)
    {
        lock (_diagnostics)
        {
            // collapse identical consecutive "not now" lines so the panel stays readable
            if (!diagnostic.Spoke && _diagnostics.Count > 0 && _diagnostics[0].Reason == diagnostic.Reason && !_diagnostics[0].Spoke)
                _diagnostics[0] = diagnostic;
            else
                _diagnostics.Insert(0, diagnostic);
            if (_diagnostics.Count > 80)
                _diagnostics.RemoveRange(80, _diagnostics.Count - 80);
        }
        bool changed = diagnostic.Spoke || diagnostic.Intent != "none" || diagnostic.Reason != _lastLoggedReason;
        if (changed)
            _lastLoggedReason = diagnostic.Reason;
        if (_logPath is not null && changed)
        {
            try
            {
                File.AppendAllText(_logPath, JsonSerializer.Serialize(new
                {
                    timestamp = diagnostic.At,
                    spoke = diagnostic.Spoke,
                    intent = diagnostic.Intent,
                    reason = diagnostic.Reason,
                    considered = diagnostic.Considered,
                }) + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
        return diagnostic;
    }

    private static Dictionary<string, DateTimeOffset> With(Dictionary<string, DateTimeOffset> source, string key, DateTimeOffset value) =>
        new(source, StringComparer.Ordinal) { [key] = value };

    private static Dictionary<string, DateTimeOffset> Prune(Dictionary<string, DateTimeOffset> source, DateTimeOffset now) =>
        source.Where(pair => now - pair.Value < TimeSpan.FromDays(14)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _tickLock.Dispose();
    }
}
