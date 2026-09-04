namespace Firefly.GameCaptureProbe.Core;

public sealed record CapturedPixels(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    int Width,
    int Height,
    byte[] BgraPixels);

public sealed record FrameAnalysis(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    double MeanAbsoluteDifference,
    double HistogramDistance,
    double HashDistance,
    double SceneChangeScore,
    bool IsBaseline);

public sealed record TemporalFrame(
    long CaptureFrameId,
    DateTimeOffset CapturedAt,
    int Width,
    int Height,
    byte[] BgraPixels,
    FrameAnalysis Analysis);

public sealed record SamplingDecision(
    bool Selected,
    string Reason,
    string Activity,
    TimeSpan NextMinimumInterval);
