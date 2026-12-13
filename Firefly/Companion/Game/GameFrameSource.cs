using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Firefly.Companion.Game;

/// <summary>
/// Where keyframes come from: Windows Graphics Capture in the app, a fake source in tests.
/// </summary>
internal interface IGameFrameSource : IAsyncDisposable
{
    event EventHandler<GameTemporalFrame>? FrameSelected;
    event EventHandler<string>? CaptureEnded;

    IReadOnlyList<GameTemporalFrame> TemporalFrames { get; }
    long CapturedFrames { get; }
    long AnalyzedFrames { get; }
    long SelectedFrames { get; }
    double CaptureFramesPerSecond { get; }
    double AnalysisFramesPerSecond { get; }

    /// <summary>When the last frame arrived from the system (UTC); null before the first.</summary>
    DateTimeOffset? LastFrameAt { get; }

    void SetPaused(bool paused);
    Task StopAsync(string reason);

    /// <summary>Rebuilds the capture pipeline for the same window (recovers a stalled or lost device).</summary>
    Task<bool> RefreshAsync();
}
