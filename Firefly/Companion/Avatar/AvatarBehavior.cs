using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Firefly.Companion.Avatar;

/// <summary>
/// Semantic intent only. Neither the LLM nor the dialogue pipeline sees
/// Cubism asset names; the configured emotion map resolves those later.
/// </summary>
internal sealed record AvatarBehavior(string Emotion, double Intensity, string Action)
{
    public const string Neutral = "neutral";
    public const string Celebrate = "celebrate";
    public const string NoAction = "none";

    private static readonly HashSet<string> AllowedEmotions = new(StringComparer.Ordinal)
    {
        "neutral", "happy", "excited", "sad", "concerned", "annoyed", "confused", "embarrassed", "surprised"
    };

    public static AvatarBehavior NeutralBehavior { get; } = new(Neutral, 0, NoAction);

    public static bool IsKnownEmotion(string emotion) => AllowedEmotions.Contains(emotion);

    public bool IsValid =>
        AllowedEmotions.Contains(Emotion) &&
        Intensity is >= 0 and <= 1 &&
        Action is NoAction or Celebrate;

    public static bool TryParseStrictJson(string json, out AvatarBehavior? behavior)
    {
        behavior = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryReadString(root, "emotion", out string? emotion) ||
                !TryReadString(root, "action", out string? action) ||
                !root.TryGetProperty("intensity", out JsonElement intensityElement) ||
                intensityElement.ValueKind != JsonValueKind.Number ||
                !intensityElement.TryGetDouble(out double intensity))
                return false;

            AvatarBehavior candidate = new(emotion, intensity, action);
            if (!candidate.IsValid)
                return false;
            behavior = candidate;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
        return value.Length > 0;
    }
}
