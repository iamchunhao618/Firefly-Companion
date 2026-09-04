namespace Firefly.GameCaptureProbe.Observer;

public sealed record ObserverSettings(string BaseUrl, string ApiKey, string Model)
{
    public static ObserverSettings Load(string projectRoot)
    {
        Dictionary<string, string> values = ReadEnv(Path.Combine(projectRoot, ".env"));
        return new ObserverSettings(
            Get(values, "VISION_BASE_URL", Get(values, "FAST_LLM_BASE_URL", string.Empty)),
            Get(values, "VISION_API_KEY", Get(values, "FAST_LLM_API_KEY", string.Empty)),
            Get(values, "VISION_MODEL", "deepseek-v4-flash-vision-exp"));
    }

    public bool IsConfigured => Uri.TryCreate(BaseUrl, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model);

    private static Dictionary<string, string> ReadEnv(string path)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return values;
        foreach (string sourceLine in File.ReadLines(path))
        {
            string line = sourceLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            values[line[..separator].Trim()] = line[(separator + 1)..].Trim().Trim('"', '\'');
        }
        return values;
    }

    private static string Get(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;
}
