using System;

namespace Firefly.Companion.Avatar;

/// <summary>
/// The only application-level writer allowed to drive AvatarController. It
/// rejects stale turn/segment work and treats the LLM sidecar as a proposal,
/// never as an asynchronous expression override.
/// </summary>
internal sealed class AvatarBehaviorCoordinator
{
    private readonly AvatarController _controller;
    private readonly AvatarDiagnosticsLogger? _diagnostics;
    private Guid _currentTurn;
    private int _activeSegment;
    private int _lastCompletedSegment;
    private bool _speechActive;
    private bool _celebrationMotionUsed;
    private AvatarBehaviorCommand? _bufferedSidecar;

    public AvatarBehaviorCoordinator(
        AvatarController controller,
        AvatarDiagnosticsLogger? diagnostics = null)
    {
        _controller = controller;
        _diagnostics = diagnostics;
    }

    public void BeginTurn(Guid turnId)
    {
        _currentTurn = turnId;
        _activeSegment = 0;
        _lastCompletedSegment = 0;
        _speechActive = false;
        _celebrationMotionUsed = false;
        _bufferedSidecar = null;
        _controller.BeginTurn(turnId);
        _diagnostics?.Record(
            turnId,
            0,
            "new_turn",
            "coordinator_generation_started",
            null,
            null,
            "cleared_prior_turn_sidecar_and_segment_state",
            true);
    }

    public void Handle(AvatarBehaviorCommand command)
    {
        if (command.Source == "llm_sidecar")
        {
            HandleSidecar(command);
            return;
        }

        if (command.Source != "speech_begin")
        {
            Reject(command, "unsupported_writer_source");
            return;
        }
        if (command.TurnId != _currentTurn)
        {
            Reject(command, "stale_or_cross_turn_speech_begin");
            return;
        }
        if (command.SegmentId <= _lastCompletedSegment)
        {
            Reject(command, "segment_already_completed");
            return;
        }

        AvatarBehavior behavior = command.Behavior;
        string reason = command.Reason;
        if (_bufferedSidecar is not null && _bufferedSidecar.SegmentId == command.SegmentId)
        {
            if (IsCompatibleRefinement(behavior, _bufferedSidecar.Behavior))
            {
                behavior = _bufferedSidecar.Behavior;
                reason += "; compatible_sidecar_consumed_at_speech_boundary";
                _diagnostics?.Record(
                    command.TurnId,
                    command.SegmentId,
                    "llm_sidecar",
                    "proposal_consumed",
                    behavior,
                    null,
                    "applied_at_speech_boundary_with_compatible_emotion_family",
                    true);
            }
            else
            {
                Reject(_bufferedSidecar, "sidecar_failed_hysteresis_or_emotion_family_check");
            }
            _bufferedSidecar = null;
        }

        if (behavior.Action == AvatarBehavior.Celebrate)
        {
            if (_celebrationMotionUsed)
            {
                behavior = behavior with { Action = AvatarBehavior.NoAction };
                reason += "; repeated_celebration_motion_suppressed";
            }
            else
            {
                _celebrationMotionUsed = true;
            }
        }

        _activeSegment = command.SegmentId;
        _speechActive = true;
        _controller.BeginSpeech(command with { Behavior = behavior, Reason = reason });
    }

    public void EndSpeech(Guid turnId, int segmentId)
    {
        if (turnId != _currentTurn || !_speechActive || segmentId != _activeSegment)
        {
            _diagnostics?.Record(
                turnId,
                segmentId,
                "speech_end",
                "lifecycle_rejected",
                null,
                null,
                "stale_turn_or_segment_end",
                false);
            return;
        }

        _speechActive = false;
        _lastCompletedSegment = Math.Max(_lastCompletedSegment, segmentId);
        _controller.EndSpeech(turnId, segmentId);
    }

    private void HandleSidecar(AvatarBehaviorCommand command)
    {
        if (command.TurnId != _currentTurn)
        {
            Reject(command, "stale_or_cross_turn_sidecar");
            return;
        }
        if (command.SegmentId <= _lastCompletedSegment ||
            (_speechActive && command.SegmentId <= _activeSegment))
        {
            Reject(command, "sidecar_arrived_after_segment_became_active_or_completed");
            return;
        }
        if (_bufferedSidecar is not null && command.SegmentId >= _bufferedSidecar.SegmentId)
        {
            Reject(command, "a_response_sidecar_proposal_is_already_buffered");
            return;
        }

        _bufferedSidecar = command;
        _diagnostics?.Record(
            command.TurnId,
            command.SegmentId,
            "llm_sidecar",
            "proposal_buffered",
            command.Behavior,
            null,
            "awaiting_matching_speech_boundary; no_direct_expression_write",
            true);
    }

    private static bool IsCompatibleRefinement(AvatarBehavior current, AvatarBehavior proposal)
    {
        if (!proposal.IsValid || proposal.Intensity < 0.5)
            return false;
        if (current.Emotion == proposal.Emotion)
            return true;
        return (IsFamily(current.Emotion, "happy", "excited") &&
                IsFamily(proposal.Emotion, "happy", "excited")) ||
               (IsFamily(current.Emotion, "sad", "concerned") &&
                IsFamily(proposal.Emotion, "sad", "concerned"));
    }

    private static bool IsFamily(string emotion, string first, string second) =>
        emotion == first || emotion == second;

    private void Reject(AvatarBehaviorCommand command, string reason)
    {
        _diagnostics?.Record(
            command.TurnId,
            command.SegmentId,
            command.Source,
            "proposal_rejected",
            command.Behavior,
            null,
            reason,
            false);
    }
}
