using System;
using System.IO;

namespace Firefly.Companion.Characters;

/// <summary>
/// Startup-time character identity and local asset locations. A profile is
/// deliberately small: it selects existing services instead of duplicating
/// the conversation, memory, relationship, or avatar pipelines.
/// </summary>
internal sealed record CharacterProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string CharacterConfigPath { get; init; }
    public required string AvatarDirectory { get; init; }
    public required string AvatarModelName { get; init; }
    public required string EmotionMapPath { get; init; }
    public required string MemoryDatabasePath { get; init; }
    public required string GptSovitsConfigPath { get; init; }
    public required string GptSovitsUrl { get; init; }
    public required string GptSovitsRefAudio { get; init; }
    public required string GptSovitsPromptText { get; init; }
    public required string GptSovitsPromptLang { get; init; }
    public required bool GptSovitsRefFree { get; init; }
    public required int GptSovitsSeed { get; init; }
    /// <summary>
    /// Optional folder of ordered Markdown persona modules. When present it
    /// replaces <see cref="CharacterConfigPath"/> as the persona source.
    /// </summary>
    public string? PersonaDirectory { get; init; }

    public string AvatarModelPath => Path.Combine(AvatarDirectory, AvatarModelName + ".model3.json");
}

internal sealed record CharacterProfileSelection(
    CharacterProfile Profile,
    string RequestedId,
    bool UsedFallback,
    string? Diagnostic);
