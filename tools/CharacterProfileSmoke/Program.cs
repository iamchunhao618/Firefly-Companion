using Firefly.Companion.Characters;
using Firefly.Companion;

string projectRoot = FindProjectRoot();

CharacterProfileSelection defaultSelection = CharacterProfileRegistry.Select(projectRoot, null);
Assert(defaultSelection.Profile.Id == "firefly", "Default selection must remain firefly.");
Assert(defaultSelection.Profile.DisplayName == "流萤", "Firefly display name changed unexpectedly.");
Assert(defaultSelection.Profile.MemoryDatabasePath.EndsWith("data\\firefly-memory.sqlite3", StringComparison.OrdinalIgnoreCase),
    "Firefly must keep the existing memory database path.");
Assert(!defaultSelection.Profile.GptSovitsRefFree,
    "Firefly must keep transcript-conditioned GPT-SoVITS synthesis.");

CharacterProfileSelection marchSelection = CharacterProfileRegistry.Select(projectRoot, "march7");
Assert(!marchSelection.UsedFallback, "The checked-in March 7th profile should parse without local assets.");
Assert(marchSelection.Profile.DisplayName == "三月七", "March 7th display name was not loaded.");
Assert(marchSelection.Profile.MemoryDatabasePath.EndsWith("data\\firefly-memory.sqlite3", StringComparison.OrdinalIgnoreCase),
    "March 7th must share the established Firefly memory and relationship database.");
Assert(marchSelection.Profile.GptSovitsUrl == "http://127.0.0.1:9881",
    "March 7th must use its own local GPT-SoVITS endpoint.");
Assert(marchSelection.Profile.GptSovitsSeed == 12345,
    "March 7th must use the seed verified for reference-free synthesis.");
Assert(marchSelection.Profile.GptSovitsRefFree,
    "March 7th must not feed the reference transcript into semantic continuation.");
Assert(marchSelection.Profile.AvatarDirectory.EndsWith(".runtime\\characters\\march7\\avatar", StringComparison.OrdinalIgnoreCase),
    "March 7th avatar assets must remain in the local-only runtime directory.");

CharacterProfileSelection invalidSelection = CharacterProfileRegistry.Select(projectRoot, "does-not-exist");
Assert(invalidSelection.UsedFallback && invalidSelection.Profile.Id == "firefly",
    "Unknown character IDs must safely fall back to firefly.");

IReadOnlyList<CharacterProfile> available = CharacterProfileRegistry.ListAvailable(projectRoot);
Assert(available.Any(profile => profile.Id == "firefly") && available.Any(profile => profile.Id == "march7"),
    "The profile registry must expose both checked-in profiles.");

CompanionSettings activeSettings = CompanionSettings.Load("march7");
Assert(activeSettings.CharacterProfile.Id == "march7", "The active local settings must select March 7th.");
Assert(activeSettings.AvatarModelName == "march7-local", "The local compatibility manifest was not selected.");
Assert(activeSettings.LongTermMemoryDatabasePath.EndsWith("data\\firefly-memory.sqlite3", StringComparison.OrdinalIgnoreCase),
    "The active settings must share Firefly's established data.");
Assert(File.Exists(Path.Combine(activeSettings.AvatarDirectory, activeSettings.AvatarModelName + ".model3.json")),
    "The selected March 7th avatar manifest is missing.");
Assert(File.Exists(activeSettings.EmotionMapPath), "The selected March 7th emotion map is missing.");
Assert(File.Exists(activeSettings.GptSovitsConfigPath), "The selected March 7th GPT-SoVITS config is missing.");
Assert(Path.GetFileName(activeSettings.GptSovitsRefAudio).Contains("你想叫我什么", StringComparison.Ordinal),
    "March 7th must use the original full-length reference recording.");
Assert(File.Exists(activeSettings.GptSovitsRefAudio), "The selected original March 7th reference recording is missing.");
Assert(activeSettings.GptSovitsPromptText.Contains("你想叫我什么", StringComparison.Ordinal),
    "The stored March 7th transcript must continue to match the complete reference recording.");
// The profile keeps ref-free for the v1 weights; a local .env may switch it off
// deliberately (v2ProPlus weights are used with the reference transcript).
Assert(activeSettings.GptSovitsRefFree || activeSettings.ProfileOverrideKeys.Contains("GPT_SOVITS_REF_FREE"),
    "March 7th must suppress reference-transcript semantic conditioning unless .env overrides it.");
Assert(activeSettings.GptSovitsSeed == 12345, "The March 7th synthesis seed was not selected.");

Console.WriteLine("Character Profile smoke test passed.");

static string FindProjectRoot()
{
    DirectoryInfo? directory = new(Environment.CurrentDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Firefly.slnx")))
            return directory.FullName;
        directory = directory.Parent;
    }
    throw new InvalidOperationException("Project root was not found.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
