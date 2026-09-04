using Firefly.Companion.Relationship;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Events;

internal sealed class CompanionEventEngine : IDisposable
{
    private readonly EventStore _store;
    private readonly EventEvaluator _evaluator;
    private readonly EventPolicy _policy;
    private readonly EventDispatcher _dispatcher;
    private readonly EventScheduler _scheduler;
    private readonly Func<CancellationToken, Task<EventEvaluationContext>> _contextProvider;
    private readonly Func<EventPolicySettings> _settingsProvider;
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private readonly List<EventDiagnosticEntry> _diagnostics = [];
    private DateTimeOffset? _lastCheckAt;

    public CompanionEventEngine(
        EventStore store,
        Func<CancellationToken, Task<EventEvaluationContext>> contextProvider,
        Func<EventPolicySettings> settingsProvider,
        Func<CompanionEventRecord, CancellationToken, Task<ProactiveCompositionResult>> compose,
        Func<CompanionEventRecord, string, CancellationToken, Task> display)
    {
        _store = store;
        _contextProvider = contextProvider;
        _settingsProvider = settingsProvider;
        _evaluator = new EventEvaluator();
        _policy = new EventPolicy(store);
        _dispatcher = new EventDispatcher(store, compose, display);
        _scheduler = new EventScheduler(cancellationToken => CheckAsync(false, cancellationToken));
    }

    public event EventHandler? StateChanged;

    public void Start() => _scheduler.Start();
    public void Pause() => _scheduler.Pause();
    public void Resume() => _scheduler.Resume();

    public async Task CheckAsync(bool bypassProbability, CancellationToken cancellationToken)
    {
        if (!await _checkLock.WaitAsync(0, cancellationToken))
            return;
        try
        {
            EventEvaluationContext context = await _contextProvider(cancellationToken);
            EventPolicySettings settings = _settingsProvider().Normalize();
            _lastCheckAt = context.Now;

            IReadOnlyList<CompanionEventRecord> queuedPresets = await _store.GetDuePendingAsync(
                context.Now,
                20,
                cancellationToken);
            foreach (CompanionEventRecord record in queuedPresets)
            {
                EventCandidate queuedCandidate = new(
                    record.Type,
                    record.Priority,
                    record.TriggerReason,
                    record.PayloadJson,
                    record.DedupKey,
                    record.CreatedAt,
                    1,
                    record.ScheduledFor);
                EventPolicyDecision queuedDecision = await _policy.EvaluateAsync(
                    queuedCandidate,
                    context,
                    settings,
                    true,
                    cancellationToken);
                RecordDiagnostic(new(
                    context.Now,
                    record.Type,
                    record.DedupKey,
                    queuedDecision.Allowed,
                    queuedDecision.Allowed
                        ? "预设事件已到期并通过安全策略"
                        : $"预设事件已到期，暂缓发送：{queuedDecision.Reason}"));
                if (!queuedDecision.Allowed)
                    continue;

                bool queuedSent = await _dispatcher.DispatchAsync(record, cancellationToken);
                RecordDiagnostic(new(
                    DateTimeOffset.UtcNow,
                    record.Type,
                    record.DedupKey,
                    queuedSent,
                    queuedSent ? "预设事件已通过气泡与 Event Inbox 发送" : "预设内容生成被跳过或失败"));
                if (queuedSent)
                    return;
            }

            IReadOnlyList<EventCandidate> candidates = _evaluator.Evaluate(context, settings);
            if (candidates.Count == 0)
                RecordDiagnostic(new(context.Now, "none", "none", false, "当前没有符合基础条件的事件候选"));

            foreach (EventCandidate candidate in candidates)
            {
                EventPolicyDecision decision = await _policy.EvaluateAsync(
                    candidate,
                    context,
                    settings,
                    bypassProbability,
                    cancellationToken);
                RecordDiagnostic(new(
                    context.Now,
                    candidate.Type,
                    candidate.DedupKey,
                    decision.Allowed,
                    decision.Reason));
                if (!decision.Allowed)
                    continue;

                CompanionEventRecord? record = await _store.TryCreateAsync(candidate, cancellationToken);
                if (record is null)
                {
                    RecordDiagnostic(new(
                        context.Now,
                        candidate.Type,
                        candidate.DedupKey,
                        false,
                        "相同事件已记录，本次去重"));
                    continue;
                }

                bool sent = await _dispatcher.DispatchAsync(record, cancellationToken);
                RecordDiagnostic(new(
                    DateTimeOffset.UtcNow,
                    candidate.Type,
                    candidate.DedupKey,
                    sent,
                    sent ? "事件已通过气泡与 Event Inbox 发送" : "内容生成被跳过或失败"));
                if (sent)
                    break;
            }
        }
        finally
        {
            _checkLock.Release();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task RecordInteractionAsync(CompanionInteractionCompleted interaction, CancellationToken cancellationToken)
    {
        if (!interaction.RelationshipEvents.Any(item => item.Kind == RelationshipEventKinds.MilestoneShared))
            return;
        string payload = JsonSerializer.Serialize(new
        {
            source_message_id = interaction.SourceMessageId.ToString("N"),
            milestone_summary = interaction.UserText,
            observed_at = interaction.CompletedAt
        });
        await _store.RecordMilestoneAsync(interaction, payload, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public EventEngineSnapshot GetSnapshot()
    {
        lock (_diagnostics)
        {
            return new(
                DateTimeOffset.UtcNow,
                _lastCheckAt,
                _scheduler.NextCheckAt,
                _diagnostics.ToArray());
        }
    }

    private void RecordDiagnostic(EventDiagnosticEntry entry)
    {
        lock (_diagnostics)
        {
            _diagnostics.Insert(0, entry);
            if (_diagnostics.Count > 40)
                _diagnostics.RemoveRange(40, _diagnostics.Count - 40);
        }
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _checkLock.Dispose();
    }
}
