using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Firefly.Companion.Characters;

/// <summary>
/// Reads the intentionally constrained, repository-owned profile.yaml files.
/// This is not a general YAML parser: profiles are a flat map of scalar values
/// so their behavior remains auditable without adding a new runtime dependency.
/// </summary>
internal static class CharacterProfileRegistry
{
    private const string DefaultCharacterId = "firefly";
    private static readonly Regex CharacterIdPattern = new("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);

    public static CharacterProfileSelection Select(string projectRoot, string? requestedId)
    {
        string normalizedRequestedId = NormalizeId(requestedId) ?? DefaultCharacterId;
        if (TryLoad(projectRoot, normalizedRequestedId, out CharacterProfile? profile, out string? diagnostic))
            return new CharacterProfileSelection(profile!, normalizedRequestedId, false, null);

        if (normalizedRequestedId != DefaultCharacterId &&
            TryLoad(projectRoot, DefaultCharacterId, out profile, out string? fallbackDiagnostic))
        {
            return new CharacterProfileSelection(
                profile!,
                normalizedRequestedId,
                true,
                diagnostic ?? fallbackDiagnostic);
        }

        return new CharacterProfileSelection(
            CreateLegacyFireflyProfile(projectRoot),
            normalizedRequestedId,
            normalizedRequestedId != DefaultCharacterId,
            diagnostic ?? "未找到默认角色 Profile，已使用兼容的旧版流萤配置。");
    }

    public static IReadOnlyList<CharacterProfile> ListAvailable(string projectRoot)
    {
        string root = Path.Combine(projectRoot, "config", "characters");
        List<CharacterProfile> profiles = [];
        if (Directory.Exists(root))
        {
            foreach (string directory in Directory.GetDirectories(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string id = Path.GetFileName(directory);
                if (TryLoad(projectRoot, id, out CharacterProfile? profile, out _))
                    profiles.Add(profile!);
            }
        }

        if (profiles.All(profile => !string.Equals(profile.Id, DefaultCharacterId, StringComparison.OrdinalIgnoreCase)))
            profiles.Insert(0, CreateLegacyFireflyProfile(projectRoot));
        return profiles;
    }

    private static bool TryLoad(
        string projectRoot,
        string id,
        out CharacterProfile? profile,
        out string? diagnostic)
    {
        profile = null;
        diagnostic = null;
        string? normalizedId = NormalizeId(id);
        if (normalizedId is null)
        {
            diagnostic = $"角色 ID 无效：{id}";
            return false;
        }

        string profilePath = Path.Combine(projectRoot, "config", "characters", normalizedId, "profile.yaml");
        if (!File.Exists(profilePath))
        {
            diagnostic = $"未找到角色 Profile：{profilePath}";
            return false;
        }

        try
        {
            Dictionary<string, string> values = ReadFlatYaml(profilePath);
            string profileId = Require(values, "id", profilePath);
            if (!string.Equals(profileId, normalizedId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"profile.yaml 的 id 必须与目录名 {normalizedId} 一致。");

            profile = new CharacterProfile
            {
                Id = profileId,
                DisplayName = Require(values, "display_name", profilePath),
                CharacterConfigPath = ResolveProjectRelative(projectRoot, Require(values, "character_config", profilePath)),
                AvatarDirectory = ResolveProjectRelative(projectRoot, Require(values, "avatar_directory", profilePath)),
                AvatarModelName = NormalizeModelName(Require(values, "avatar_model_name", profilePath)),
                EmotionMapPath = ResolveProjectRelative(projectRoot, Require(values, "emotion_map", profilePath)),
                MemoryDatabasePath = ResolveProjectRelative(projectRoot, Require(values, "memory_database", profilePath)),
                GptSovitsConfigPath = ResolveProjectRelative(projectRoot, Require(values, "gpt_sovits_config", profilePath)),
                GptSovitsUrl = Require(values, "gpt_sovits_url", profilePath),
                GptSovitsRefAudio = ResolveProjectRelative(projectRoot, Require(values, "gpt_sovits_ref_audio", profilePath)),
                GptSovitsPromptText = Require(values, "gpt_sovits_prompt_text", profilePath),
                GptSovitsPromptLang = Require(values, "gpt_sovits_prompt_lang", profilePath),
                GptSovitsRefFree = ReadOptionalBool(values, "gpt_sovits_ref_free", false, profilePath),
                GptSovitsSeed = RequireSeed(values, "gpt_sovits_seed", profilePath),
                PersonaDirectory = values.TryGetValue("persona_directory", out string? personaDirectory) &&
                    !string.IsNullOrWhiteSpace(personaDirectory)
                        ? ResolveProjectRelative(projectRoot, personaDirectory.Trim())
                        : null,
            };
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            diagnostic = $"无法读取角色 Profile {profilePath}：{exception.Message}";
            return false;
        }
    }

    private static CharacterProfile CreateLegacyFireflyProfile(string projectRoot) => new()
    {
        Id = DefaultCharacterId,
        DisplayName = "流萤",
        CharacterConfigPath = Path.Combine(projectRoot, "config", "character.yaml"),
        AvatarDirectory = Path.Combine(projectRoot, "model"),
        AvatarModelName = "FileReferences_Moc_0",
        EmotionMapPath = Path.Combine(projectRoot, "config", "emotion_map.yaml"),
        MemoryDatabasePath = Path.Combine(projectRoot, "data", "firefly-memory.sqlite3"),
        GptSovitsConfigPath = Path.Combine(projectRoot, "config", "gpt_sovits_v2proplus.yaml"),
        GptSovitsUrl = "http://127.0.0.1:9880",
        GptSovitsRefAudio = Path.Combine(projectRoot, ".runtime", "GPT-SoVITS", "samples", "sample_1.wav"),
        GptSovitsPromptText = "谢谢你，我们快去体验一下附近的游乐设施吧，目标就暂定为——用光所有代币！",
        GptSovitsPromptLang = "zh",
        GptSovitsRefFree = false,
        GptSovitsSeed = 12345,
    };

    private static Dictionary<string, string> ReadFlatYaml(string path)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#'))
                continue;
            if (char.IsWhiteSpace(rawLine[0]))
                continue;

            int separator = rawLine.IndexOf(':');
            if (separator <= 0)
                continue;
            string key = rawLine[..separator].Trim();
            string value = rawLine[(separator + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }
            values[key] = value;
        }
        return values;
    }

    private static string Require(IReadOnlyDictionary<string, string> values, string key, string profilePath)
    {
        if (!values.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"profile.yaml 缺少 {key}：{profilePath}");
        return value.Trim();
    }

    private static int RequireSeed(IReadOnlyDictionary<string, string> values, string key, string profilePath)
    {
        string raw = Require(values, key, profilePath);
        if (!int.TryParse(raw, out int seed) || seed < -1)
            throw new InvalidDataException($"profile.yaml 的 {key} 必须是 -1 或非负整数：{profilePath}");
        return seed;
    }

    private static bool ReadOptionalBool(
        IReadOnlyDictionary<string, string> values,
        string key,
        bool fallback,
        string profilePath)
    {
        if (!values.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (bool.TryParse(raw.Trim(), out bool value))
            return value;
        throw new InvalidDataException($"profile.yaml 的 {key} 必须是 true 或 false：{profilePath}");
    }

    private static string ResolveProjectRelative(string projectRoot, string value)
    {
        if (Path.IsPathRooted(value))
            throw new InvalidDataException("公开 Profile 不能包含绝对路径；请使用相对项目根目录的路径。");
        return Path.GetFullPath(Path.Combine(projectRoot, value));
    }

    private static string NormalizeModelName(string value) => value.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase)
        ? value[..^".model3.json".Length]
        : value;

    private static string? NormalizeId(string? value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return CharacterIdPattern.IsMatch(normalized) ? normalized : null;
    }
}
