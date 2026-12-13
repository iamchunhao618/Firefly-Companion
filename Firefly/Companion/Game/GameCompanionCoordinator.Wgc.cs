using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;

namespace Firefly.Companion.Game;

internal sealed partial class GameCompanionCoordinator
{
    /// <summary>A session that watches a window through Windows Graphics Capture.</summary>
    public static GameCompanionCoordinator Create(
        CompanionSettings settings,
        GameCompanionOptions options,
        Func<bool> isUserSpeaking,
        Func<bool> isCompanionBusy,
        Func<GameCommentaryRequest, CancellationToken, Task<string?>> speakCommentary,
        Func<DateTimeOffset?>? lastUserTurnAt = null,
        Func<string, string, CancellationToken, Task<string>>? summarize = null)
    {
        if (!settings.IsVisionConfigured)
            throw new InvalidOperationException("Game Companion requires a configured Vision provider.");
        string sessionId = Guid.NewGuid().ToString("N");
        GameCompanionDiagnostics diagnostics = new(settings.ProjectRoot);
        return new GameCompanionCoordinator(
            options,
            new OpenAICompatibleGameVisionObserver(settings),
            new GameCaptureSession(sessionId, diagnostics),
            diagnostics,
            isUserSpeaking,
            isCompanionBusy,
            speakCommentary,
            lastUserTurnAt,
            summarize,
            sessionId: sessionId);
    }

    public async Task StartAsync(GraphicsCaptureItem item, CancellationToken cancellationToken = default)
    {
        if (_running)
            throw new InvalidOperationException("Game Companion is already running.");
        if (_capture is not GameCaptureSession capture)
            throw new InvalidOperationException("This session does not use Windows Graphics Capture.");
        await capture.StartAsync(item, cancellationToken).ConfigureAwait(false);
        StartOrchestrator(item.DisplayName);
    }
}
