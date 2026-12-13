using Firefly.Companion.Characters;
using Firefly.Companion.Voice;

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Firefly.slnx")))
    root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Project root not found.");

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
    if (!condition) failures++;
}

// Persona composition
CharacterProfile march7 = CharacterProfileRegistry.Select(root, "march7").Profile;
CharacterProfile firefly = CharacterProfileRegistry.Select(root, "firefly").Profile;
bool personaInstalled = march7.PersonaDirectory is not null && Directory.Exists(march7.PersonaDirectory);
string march7Prompt = PersonaPromptComposer.Compose(march7, march7.CharacterConfigPath);
if (personaInstalled)
{
    Check(march7Prompt.Contains("人格设定") && march7Prompt.Contains("先判断，再开口"), "march7 uses modular persona");
    Check(march7Prompt.IndexOf("身份与优先级", StringComparison.Ordinal) < march7Prompt.IndexOf("发出前看一眼", StringComparison.Ordinal), "modules are ordered by file name");
    Console.WriteLine($"      march7 prompt: {march7Prompt.Length} chars");
}
else
{
    Check(march7Prompt.Contains("角色配置"), "march7 falls back to YAML when the persona folder is missing");
}
string overridden = PersonaPromptComposer.Compose(march7, firefly.CharacterConfigPath);
Check(overridden.Contains("角色配置"), "CHARACTER_CONFIG override disables the persona folder");
string fireflyPrompt = PersonaPromptComposer.Compose(firefly, firefly.CharacterConfigPath);
Check(firefly.PersonaDirectory is null && fireflyPrompt.Contains("角色配置"), "firefly keeps its YAML persona");

// Speech sanitizer
(string input, string expected)[] cases =
[
    ("还有字呢？他把杯子递过来就算回答了。(｡･ω･｡)", "还有字呢？他把杯子递过来就算回答了。"),
    ("嘿嘿，那当然 (๑˃̵ᴗ˂̵)و", "嘿嘿，那当然"),
    ("太好了！ヾ(≧▽≦*)o 恭喜！🎉", "太好了！ 恭喜！"),
    ("新发现✨！", "新发现！"),
    ("[探头]\n在吗", "在吗"),
    ("晚安 (￣o￣) zzZ 🌙", "晚安"),
    ("好耶 :D", "好耶"),
    ("先看看 GPU (RTX 4060) 的显存（大概 8 GB）。", "先看看 GPU (RTX 4060) 的显存（大概 8 GB）。"),
    ("温度 25℃，时间 3:00。", "温度 25℃，时间 3:00。"),
    ("(｀^´)", ""),
    ("(￣▽￣;", ""), // kaomoji split across streamed segments
    (")", ""),
    ("……", ""),
];
foreach ((string input, string expected) in cases)
{
    string actual = SpeechTextSanitizer.ForSpeech(input);
    Check(actual == expected, $"sanitize \"{input.Replace("\n", "\\n")}\" -> \"{actual}\"");
}

Console.WriteLine(failures == 0 ? "persona: all checks passed" : $"persona: {failures} check(s) failed");
return failures == 0 ? 0 : 1;
