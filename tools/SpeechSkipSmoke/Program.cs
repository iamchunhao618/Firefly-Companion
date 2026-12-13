using Firefly.Companion.Voice;

using SpeechPlaybackGate gate = new();
using CancellationTokenSource turn = new();
using SpeechPlaybackLease first = gate.Begin(turn.Token);
if (!gate.Skip() || !first.Token.IsCancellationRequested || !first.WasSkipped || turn.IsCancellationRequested)
    throw new InvalidOperationException("Skipping speech must cancel only the speech lease.");
first.Complete();
if (gate.Skip())
    throw new InvalidOperationException("A completed speech lease must not remain skippable.");

using SpeechPlaybackLease second = gate.Begin(turn.Token);
turn.Cancel();
if (!second.Token.IsCancellationRequested || second.WasSkipped)
    throw new InvalidOperationException("Turn cancellation must not be reported as a user speech skip.");

Console.WriteLine("speech skip smoke passed: audio cancellation is isolated from its parent turn");
