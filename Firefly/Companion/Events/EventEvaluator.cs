using Firefly.Companion.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Firefly.Companion.Events;

internal sealed class EventEvaluator
{
    private static readonly HashSet<string> CallbackPredicates = new(StringComparer.OrdinalIgnoreCase)
    {
        "current_project",
        "goal",
        "important_fact"
    };

    public IReadOnlyList<EventCandidate> Evaluate(
        EventEvaluationContext context,
        EventPolicySettings settings)
    {
        List<EventCandidate> candidates = [];
        MemoryEventCandidate? memory = context.Memories
            .Where(item =>
                (item.Kind == "semantic" && item.Predicate is not null && CallbackPredicates.Contains(item.Predicate)) ||
                (item.Kind == "episodic" && item.Importance >= 0.80))
            .Where(item => item.Importance >= 0.65 && item.Confidence >= 0.60)
            .Where(item => context.Now - item.UpdatedAt >= TimeSpan.FromDays(3))
            .Where(item => context.Now - item.LastAccessedAt >= TimeSpan.FromDays(3))
            .OrderByDescending(item => item.Importance)
            .ThenBy(item => item.LastAccessedAt)
            .FirstOrDefault();
        if (memory is not null)
        {
            string period = context.Now.ToString("yyyy-MM");
            candidates.Add(new EventCandidate(
                CompanionEventTypes.MemoryCallback,
                60,
                $"一条重要的长期认识已经有一段时间没有自然提及：{memory.Content}",
                JsonSerializer.Serialize(new
                {
                    memory_id = memory.Id,
                    memory_kind = memory.Kind,
                    memory_content = memory.Content,
                    memory_predicate = memory.Predicate,
                    memory_importance = memory.Importance,
                    source_message_id = memory.SourceMessageId.ToString("N")
                }),
                $"memory_callback:{memory.Id}:{period}",
                context.Now,
                settings.MemoryCallbackProbability));
        }

        if (context.Relationship.LastInteractionAt is DateTimeOffset lastInteraction)
        {
            double days = (context.Now - lastInteraction).TotalDays;
            if (days >= 1)
            {
                candidates.Add(new EventCandidate(
                    CompanionEventTypes.Absence,
                    20,
                    "距离上次自然互动已有一段时间，可以进行一次不带责备的轻量问候。",
                    JsonSerializer.Serialize(new
                    {
                        absence_band = days switch
                        {
                            < 7 => "short",
                            < 30 => "medium",
                            _ => "long"
                        }
                    }),
                    $"absence:{context.Now:yyyy-MM-dd}",
                    context.Now,
                    settings.AbsenceProbability));
            }
        }

        return candidates.OrderByDescending(item => item.Priority).ToArray();
    }
}
