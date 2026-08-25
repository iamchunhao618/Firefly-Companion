using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Relationship;

internal sealed class RelationshipUpdater
{
    private const double FamiliarityPerTurn = 0.0008;
    private const double TrustPerTurn = 0.0002;
    private const double ComfortPerTurn = 0.0006;
    private const double AttachmentDecayPerDay = 0.00025;
    private static readonly TimeSpan AttachmentDecayGrace = TimeSpan.FromDays(14);

    private readonly RelationshipStore _store;
    private readonly RelationshipEvaluator _evaluator;
    private readonly TimeProvider _timeProvider;

    public RelationshipUpdater(
        RelationshipStore store,
        RelationshipEvaluator? evaluator = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _evaluator = evaluator ?? new RelationshipEvaluator();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<RelationshipState> GetCurrentStateAsync(CancellationToken cancellationToken)
    {
        RelationshipState state = await _store.GetAsync(cancellationToken);
        RelationshipState decayed = ApplyPassiveDecay(state, _timeProvider.GetUtcNow());
        if (decayed != state)
            await _store.SaveAsync(decayed, cancellationToken);
        return decayed;
    }

    public async Task<RelationshipUpdateResult> ProcessCompletedTurnAsync(
        string userText,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        RelationshipState current = ApplyPassiveDecay(
            await _store.GetAsync(cancellationToken),
            now);
        IReadOnlyList<RelationshipEvent> events = _evaluator.Evaluate(current, userText, now);

        bool newActiveDay = current.LastInteractionAt is null
            || current.LastInteractionAt.Value.UtcDateTime.Date != now.UtcDateTime.Date;
        RelationshipState updated = current with
        {
            Familiarity = current.Familiarity
                + FamiliarityPerTurn
                + events.Sum(item => item.FamiliarityDelta),
            Trust = current.Trust
                + TrustPerTurn
                + events.Sum(item => item.TrustDelta),
            Comfort = current.Comfort
                + ComfortPerTurn
                + events.Sum(item => item.ComfortDelta),
            Playfulness = current.Playfulness
                + events.Sum(item => item.PlayfulnessDelta),
            Attachment = current.Attachment
                + events.Sum(item => item.AttachmentDelta),
            InteractionCount = current.InteractionCount + 1,
            ActiveDays = current.ActiveDays + (newActiveDay ? 1 : 0),
            LastInteractionAt = now,
            LastDecayAt = now,
            UpdatedAt = now,
            RecentEvents = events
                .Concat(current.RecentEvents)
                .OrderByDescending(item => item.OccurredAt)
                .Take(12)
                .ToArray()
        };
        updated = updated.Normalize();
        await _store.SaveAsync(updated, cancellationToken);
        return new RelationshipUpdateResult(updated, events);
    }

    internal static RelationshipState ApplyPassiveDecay(
        RelationshipState state,
        DateTimeOffset now)
    {
        if (state.LastInteractionAt is null || now <= state.LastDecayAt)
            return state;
        DateTimeOffset decayStart = state.LastInteractionAt.Value + AttachmentDecayGrace;
        DateTimeOffset effectiveStart = state.LastDecayAt > decayStart
            ? state.LastDecayAt
            : decayStart;
        if (now <= effectiveStart)
            return state;

        double elapsedDays = (now - effectiveStart).TotalDays;
        double decay = Math.Min(0.05, elapsedDays * AttachmentDecayPerDay);
        if (decay <= 0)
            return state;
        return (state with
        {
            Attachment = Math.Max(0, state.Attachment - decay),
            LastDecayAt = now,
            UpdatedAt = now
        }).Normalize();
    }
}
