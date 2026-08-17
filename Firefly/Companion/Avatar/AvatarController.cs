using System;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Avatar;

internal interface IAvatarDriver
{
    void SetExpression(string expressionId);
    bool StartMotionSilently(string motionRef);
}

/// <summary>
/// Owns the expression lifecycle for speech. BeginSpeech is called immediately
/// before audio playback; EndSpeech schedules a short neutral reset. A following
/// segment cancels that reset, preventing expression flicker between segments.
/// </summary>
internal sealed class AvatarController : IDisposable
{
    private readonly EmotionMap _emotionMap;
    private readonly IAvatarDriver _driver;
    private readonly Action<Action> _dispatchToUi;
    private readonly AvatarDiagnosticsLogger? _diagnostics;
    private CancellationTokenSource? _pendingReset;
    private AvatarBehaviorCommand? _pendingResetCommand;
    private EmotionBinding _activeBinding;
    private AvatarBehaviorCommand _activeCommand;
    private bool _disposed;

    public AvatarController(
        EmotionMap emotionMap,
        IAvatarDriver driver,
        Action<Action> dispatchToUi,
        AvatarDiagnosticsLogger? diagnostics = null)
    {
        _emotionMap = emotionMap;
        _driver = driver;
        _dispatchToUi = dispatchToUi;
        _diagnostics = diagnostics;
        _activeBinding = emotionMap.Resolve(AvatarBehavior.Neutral);
        _activeCommand = new AvatarBehaviorCommand(
            Guid.Empty,
            0,
            "fallback",
            AvatarBehavior.NeutralBehavior,
            "controller_initial_state");
    }

    public void BeginTurn(Guid turnId)
    {
        ThrowIfDisposed();
        CancelPendingReset("cancelled_by_new_turn_generation");
        _diagnostics?.Record(
            turnId,
            0,
            "new_turn",
            "controller_turn_started",
            null,
            _activeBinding.ExpressionId,
            "pending_reset_from_previous_turn_cancelled",
            true);
    }

    public void BeginSpeech(AvatarBehavior behavior) =>
        BeginSpeech(new AvatarBehaviorCommand(
            Guid.Empty,
            0,
            "fallback",
            behavior,
            "legacy_begin_speech_call"));

    public void BeginSpeech(AvatarBehaviorCommand command)
    {
        ThrowIfDisposed();
        AvatarBehavior behavior = command.Behavior;
        if (!behavior.IsValid)
        {
            behavior = AvatarBehavior.NeutralBehavior;
            command = command with
            {
                Source = "fallback",
                Behavior = behavior,
                Reason = $"invalid_behavior; original_source={command.Source}"
            };
        }

        CancelPendingReset($"superseded_by_{command.Source}");
        EmotionBinding binding = _emotionMap.Resolve(behavior.Emotion);
        if (behavior.Action == AvatarBehavior.Celebrate &&
            !string.IsNullOrWhiteSpace(binding.MotionRef) &&
            behavior.Intensity >= binding.MotionMinimumIntensity)
        {
            // The model's embedded action sound must not overlap GPT-SoVITS.
            bool started = _driver.StartMotionSilently(binding.MotionRef);
            _diagnostics?.Record(
                command.TurnId,
                command.SegmentId,
                "motion",
                "motion_requested",
                behavior,
                binding.ExpressionId,
                $"motion_ref={binding.MotionRef}; requested_by={command.Source}",
                started);
        }

        bool expressionChanged = !string.Equals(
            _activeBinding.ExpressionId,
            binding.ExpressionId,
            StringComparison.Ordinal);
        if (expressionChanged)
            _driver.SetExpression(binding.ExpressionId);
        _activeBinding = binding;
        _activeCommand = command;
        _diagnostics?.Record(
            command.TurnId,
            command.SegmentId,
            command.Source,
            expressionChanged ? "expression_applied" : "expression_held",
            behavior,
            binding.ExpressionId,
            command.Reason,
            true);
    }

    public void EndSpeech() => EndSpeech(_activeCommand.TurnId, _activeCommand.SegmentId);

    public void EndSpeech(Guid turnId, int segmentId)
    {
        if (_disposed)
            return;

        _diagnostics?.Record(
            turnId,
            segmentId,
            "speech_end",
            "speech_ended",
            _activeCommand.Behavior,
            _activeBinding.ExpressionId,
            $"active_source={_activeCommand.Source}",
            true);
        CancelPendingReset("new_speech_end_schedule");
        CancellationTokenSource reset = new();
        _pendingReset = reset;
        _pendingResetCommand = _activeCommand with { TurnId = turnId, SegmentId = segmentId };
        _ = ResetAfterSpeechAsync(reset, _pendingResetCommand, _activeBinding.HoldAfterSpeech);
    }

    public void ResetToNeutral()
    {
        if (_disposed)
            return;
        CancelPendingReset("manual_reset");
        ApplyNeutral(_activeCommand, "manual_reset");
    }

    private async Task ResetAfterSpeechAsync(
        CancellationTokenSource reset,
        AvatarBehaviorCommand resetCommand,
        TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, reset.Token);
            if (reset.IsCancellationRequested || _disposed)
                return;
            _dispatchToUi(() =>
            {
                if (!reset.IsCancellationRequested && !_disposed && ReferenceEquals(_pendingReset, reset))
                {
                    _pendingReset = null;
                    _pendingResetCommand = null;
                    ApplyNeutral(resetCommand, $"hold_elapsed_ms={Math.Round(delay.TotalMilliseconds)}");
                }
            });
        }
        catch (OperationCanceledException)
        {
            // The next segment took ownership of the expression lifecycle.
        }
    }

    private void ApplyNeutral(AvatarBehaviorCommand previousCommand, string reason)
    {
        EmotionBinding neutral = _emotionMap.Resolve(AvatarBehavior.Neutral);
        _driver.SetExpression(neutral.ExpressionId);
        _activeBinding = neutral;
        _activeCommand = previousCommand with
        {
            Source = "reset",
            Behavior = AvatarBehavior.NeutralBehavior,
            Reason = reason
        };
        _diagnostics?.Record(
            previousCommand.TurnId,
            previousCommand.SegmentId,
            "reset",
            "expression_applied",
            AvatarBehavior.NeutralBehavior,
            neutral.ExpressionId,
            reason,
            true);
    }

    private void CancelPendingReset(string reason)
    {
        CancellationTokenSource? pending = Interlocked.Exchange(ref _pendingReset, null);
        AvatarBehaviorCommand? pendingCommand = _pendingResetCommand;
        _pendingResetCommand = null;
        if (pending is null)
            return;
        pending.Cancel();
        if (pendingCommand is not null)
        {
            _diagnostics?.Record(
                pendingCommand.TurnId,
                pendingCommand.SegmentId,
                "reset",
                "reset_cancelled",
                pendingCommand.Behavior,
                _activeBinding.ExpressionId,
                reason,
                false);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AvatarController));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPendingReset("controller_disposed");
    }
}
