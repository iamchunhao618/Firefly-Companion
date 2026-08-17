using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Firefly.Companion.Avatar;

internal sealed record EmotionBinding(
    string ExpressionId,
    TimeSpan HoldAfterSpeech,
    string? MotionRef,
    double MotionMinimumIntensity);

/// <summary>
/// Minimal parser for the small, owned emotion_map.yaml configuration. It does
/// not attempt to interpret arbitrary YAML; unknown keys are ignored and every
/// binding remains constrained to the fixed semantic emotion catalogue.
/// </summary>
internal sealed class EmotionMap
{
    private readonly IReadOnlyDictionary<string, EmotionBinding> _bindings;

    private EmotionMap(IReadOnlyDictionary<string, EmotionBinding> bindings)
    {
        _bindings = bindings;
    }

    public static EmotionMap Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("The avatar emotion map was not found.", path);

        Dictionary<string, MutableBinding> parsed = new(StringComparer.Ordinal);
        string? currentEmotion = null;
        foreach (string rawLine in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#'))
                continue;

            int indentation = rawLine.Length - rawLine.TrimStart().Length;
            string line = rawLine.Trim();
            if (indentation == 0 && line.EndsWith(':'))
            {
                string emotion = line[..^1].Trim().ToLowerInvariant();
                if (AvatarBehavior.IsKnownEmotion(emotion))
                {
                    currentEmotion = emotion;
                    parsed.TryAdd(emotion, new MutableBinding());
                }
                else
                {
                    currentEmotion = null;
                }
                continue;
            }

            if (indentation < 2 || currentEmotion is null)
                continue;
            int separator = line.IndexOf(':');
            if (separator <= 0)
                continue;
            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim().Trim('"', '\'');
            MutableBinding binding = parsed[currentEmotion];
            switch (key)
            {
                case "expression_id":
                    binding.ExpressionId = value;
                    break;
                case "hold_ms" when int.TryParse(value, CultureInfo.InvariantCulture, out int milliseconds):
                    binding.HoldMilliseconds = Math.Clamp(milliseconds, 0, 10_000);
                    break;
                case "motion_ref":
                    binding.MotionRef = value;
                    break;
                case "motion_min_intensity" when double.TryParse(value, CultureInfo.InvariantCulture, out double intensity):
                    binding.MotionMinimumIntensity = Math.Clamp(intensity, 0, 1);
                    break;
            }
        }

        Dictionary<string, EmotionBinding> bindings = new(StringComparer.Ordinal);
        foreach ((string emotion, MutableBinding binding) in parsed)
        {
            if (!string.IsNullOrWhiteSpace(binding.ExpressionId))
            {
                bindings[emotion] = new EmotionBinding(
                    binding.ExpressionId,
                    TimeSpan.FromMilliseconds(binding.HoldMilliseconds),
                    binding.MotionRef,
                    binding.MotionMinimumIntensity);
            }
        }

        if (!bindings.ContainsKey(AvatarBehavior.Neutral))
            throw new InvalidDataException("emotion_map.yaml must define a neutral expression_id.");
        return new EmotionMap(bindings);
    }

    public EmotionBinding Resolve(string emotion) =>
        _bindings.TryGetValue(emotion, out EmotionBinding? binding)
            ? binding
            : _bindings[AvatarBehavior.Neutral];

    private sealed class MutableBinding
    {
        public string ExpressionId { get; set; } = string.Empty;
        public int HoldMilliseconds { get; set; } = 600;
        public string? MotionRef { get; set; }
        public double MotionMinimumIntensity { get; set; } = 1;
    }
}
