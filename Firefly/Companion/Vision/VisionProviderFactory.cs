namespace Firefly.Companion.Vision;

internal static class VisionProviderFactory
{
    public static IVisionProvider Create(CompanionSettings settings) =>
        settings.VisionProvider.Trim().ToLowerInvariant() switch
        {
            "deepseek" or "glm" or "zhipu" or "bigmodel" or "openai" or "openai-compatible" =>
                new OpenAICompatibleVisionProvider(
                    settings.VisionBaseUrl,
                    settings.VisionApiKey,
                    settings.VisionModel),
            _ => throw new System.NotSupportedException(
                $"Unsupported vision provider: {settings.VisionProvider}")
        };
}
