namespace Firefly.GameCaptureProbe.Core;

public sealed class AdaptiveSampler
{
    public const double ActiveThreshold = 0.10;
    public const double MajorThreshold = 0.28;
    private static readonly TimeSpan StableInterval = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
    private DateTimeOffset? _lastSelection;

    public SamplingDecision Decide(FrameAnalysis analysis)
    {
        if (analysis.IsBaseline)
        {
            _lastSelection = analysis.CapturedAt;
            return new SamplingDecision(true, "baseline", "baseline", StableInterval);
        }

        TimeSpan elapsed = analysis.CapturedAt - (_lastSelection ?? DateTimeOffset.MinValue);
        if (analysis.SceneChangeScore >= MajorThreshold)
        {
            _lastSelection = analysis.CapturedAt;
            return new SamplingDecision(true, "major_scene_change", "major", TimeSpan.Zero);
        }

        if (analysis.SceneChangeScore >= ActiveThreshold && elapsed >= ActiveInterval)
        {
            _lastSelection = analysis.CapturedAt;
            return new SamplingDecision(true, "active_interval", "active", ActiveInterval);
        }

        if (elapsed >= StableInterval)
        {
            _lastSelection = analysis.CapturedAt;
            return new SamplingDecision(true, "stable_heartbeat", "stable", StableInterval);
        }

        string activity = analysis.SceneChangeScore >= ActiveThreshold ? "active" : "stable";
        return new SamplingDecision(false, "below_threshold_or_interval", activity, activity == "active" ? ActiveInterval : StableInterval);
    }
}
