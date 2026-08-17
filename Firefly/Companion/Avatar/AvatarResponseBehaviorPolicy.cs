using System;

namespace Firefly.Companion.Avatar;

internal sealed record AvatarPolicyDecision(
    AvatarBehavior Candidate,
    AvatarBehavior Selected,
    bool IsExplicitTransition,
    string Reason);

/// <summary>
/// Selects one primary behavior for a whole response. Sentence boundaries are
/// audio boundaries, not emotion boundaries; only explicit semantic transition
/// language may replace the response behavior.
/// </summary>
internal sealed class AvatarResponseBehaviorPolicy(string userText)
{
    private readonly string _userText = userText;
    private AvatarBehavior? _primary;
    private int _transitionCount;

    public AvatarPolicyDecision Decide(int segmentId, string assistantText)
    {
        AvatarBehavior candidate = AvatarHeuristicPlanner.Plan(_userText, assistantText);
        if (_primary is null)
        {
            _primary = candidate;
            return new AvatarPolicyDecision(
                candidate,
                _primary,
                false,
                "response_primary_selected_from_first_speakable_segment");
        }

        if (segmentId > 1 &&
            _transitionCount == 0 &&
            AvatarHeuristicPlanner.HasExplicitTransitionMarker(assistantText))
        {
            AvatarBehavior transition = AvatarHeuristicPlanner.PlanAssistantText(assistantText);
            if (transition.Emotion != AvatarBehavior.Neutral &&
                transition.Emotion != _primary.Emotion &&
                transition.Intensity >= 0.5)
            {
                AvatarBehavior previous = _primary;
                _primary = transition;
                _transitionCount++;
                return new AvatarPolicyDecision(
                    candidate,
                    _primary,
                    true,
                    $"explicit_semantic_transition_from={previous.Emotion}");
            }
        }

        return new AvatarPolicyDecision(
            candidate,
            _primary,
            false,
            candidate.Emotion == _primary.Emotion
                ? "response_primary_held_same_emotion"
                : $"response_primary_held_over_segment_candidate={candidate.Emotion}");
    }
}
