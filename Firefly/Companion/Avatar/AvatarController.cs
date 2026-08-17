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
    private CancellationTokenSource? _pendingReset;
    private EmotionBinding _activeBinding;
    private bool _disposed;

    public AvatarController(EmotionMap emotionMap, IAvatarDriver driver, Action<Action> dispatchToUi)
    {
        _emotionMap = emotionMap;
        _driver = driver;
        _dispatchToUi = dispatchToUi;
        _activeBinding = emotionMap.Resolve(AvatarBehavior.Neutral);
    }

    public void BeginSpeech(AvatarBehavior behavior)
    {
        ThrowIfDisposed();
        if (!behavior.IsValid)
            behavior = AvatarBehavior.NeutralBehavior;

        CancelPendingReset();
        EmotionBinding binding = _emotionMap.Resolve(behavior.Emotion);
        if (behavior.Action == AvatarBehavior.Celebrate &&
            !string.IsNullOrWhiteSpace(binding.MotionRef) &&
            behavior.Intensity >= binding.MotionMinimumIntensity)
        {
            // The model's embedded action sound must not overlap GPT-SoVITS.
            _driver.StartMotionSilently(binding.MotionRef);
        }

        _driver.SetExpression(binding.ExpressionId);
        _activeBinding = binding;
    }

    public void EndSpeech()
    {
        if (_disposed)
            return;

        CancelPendingReset();
        CancellationTokenSource reset = new();
        _pendingReset = reset;
        _ = ResetAfterSpeechAsync(reset, _activeBinding.HoldAfterSpeech);
    }

    public void ResetToNeutral()
    {
        if (_disposed)
            return;
        CancelPendingReset();
        ApplyNeutral();
    }

    private async Task ResetAfterSpeechAsync(CancellationTokenSource reset, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, reset.Token);
            if (reset.IsCancellationRequested || _disposed)
                return;
            _dispatchToUi(() =>
            {
                if (!reset.IsCancellationRequested && !_disposed && ReferenceEquals(_pendingReset, reset))
                    ApplyNeutral();
            });
        }
        catch (OperationCanceledException)
        {
            // The next segment took ownership of the expression lifecycle.
        }
    }

    private void ApplyNeutral()
    {
        EmotionBinding neutral = _emotionMap.Resolve(AvatarBehavior.Neutral);
        _driver.SetExpression(neutral.ExpressionId);
        _activeBinding = neutral;
    }

    private void CancelPendingReset()
    {
        CancellationTokenSource? pending = Interlocked.Exchange(ref _pendingReset, null);
        if (pending is null)
            return;
        pending.Cancel();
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
        CancelPendingReset();
    }
}
