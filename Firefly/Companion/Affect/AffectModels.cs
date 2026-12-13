using System;
using System.Collections.Generic;

namespace Firefly.Companion.Affect;

/// <summary>Five self axes in [-1, 1]: mood, energy, control, certainty, safety.</summary>
internal sealed record AffectAxes(double Mood, double Energy, double Control, double Certainty, double Safety)
{
    public static AffectAxes Zero { get; } = new(0, 0, 0, 0, 0);

    public AffectAxes Add(AffectAxes other, double factor = 1) => new(
        Mood + other.Mood * factor,
        Energy + other.Energy * factor,
        Control + other.Control * factor,
        Certainty + other.Certainty * factor,
        Safety + other.Safety * factor);

    public AffectAxes Clamp() => new(C(Mood), C(Energy), C(Control), C(Certainty), C(Safety));

    /// <summary>this + (target - this) * t</summary>
    public AffectAxes Lerp(AffectAxes target, double t) => new(
        Mood + (target.Mood - Mood) * t,
        Energy + (target.Energy - Energy) * t,
        Control + (target.Control - Control) * t,
        Certainty + (target.Certainty - Certainty) * t,
        Safety + (target.Safety - Safety) * t);

    private static double C(double value) => Math.Clamp(value, -1, 1);
}

/// <summary>Short-lived emotional echo of an appraised event, decaying by half-life.</summary>
internal sealed record AffectPulse(
    string Id,
    string CharacterId,
    string Kind,
    AffectAxes Delta,
    double HalfLifeMinutes,
    DateTimeOffset CreatedAt,
    string Source)
{
    public double RemainingAt(DateTimeOffset now) =>
        Math.Pow(0.5, Math.Max(0, (now - CreatedAt).TotalMinutes) / Math.Max(1, HalfLifeMinutes));
}

/// <summary>Per-turn output: how to speak, never spoken itself.</summary>
internal sealed record StanceCard(
    string Mode,
    string Verbosity,
    string Playfulness,
    int EmojiTier,
    bool AllowTease,
    string BaseEmotion,
    string PromptText);

internal sealed record AffectRelationView(
    double Familiarity,
    double Trust,
    double Comfort,
    double Playfulness,
    double Attachment)
{
    public static AffectRelationView Neutral { get; } = new(0.1, 0.1, 0.1, 0.1, 0.05);
}

internal sealed record AffectSnapshot(
    string CharacterId,
    AffectAxes Baseline,
    AffectAxes Mood,
    AffectAxes Current,
    IReadOnlyList<(AffectPulse Pulse, double Remaining)> ActivePulses,
    AffectRelationView Relation,
    StanceCard Stance,
    DateTimeOffset At);

/// <summary>An appraisal template: what an event does to the self axes and for how long.</summary>
internal sealed record AffectEventTemplate(string Kind, string Label, AffectAxes Delta, double HalfLifeMinutes);
