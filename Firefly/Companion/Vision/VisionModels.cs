using System;
using System.Collections.Generic;

namespace Firefly.Companion.Vision;

internal enum VisionImageSource
{
    File,
    Clipboard,
    Screen,
    Window,
}

internal sealed record PreparedVisionImage(
    byte[] JpegBytes,
    int Width,
    int Height,
    long OriginalBytes,
    VisionImageSource Source)
{
    public string MediaType => "image/jpeg";

    public string ToDataUrl() =>
        $"data:{MediaType};base64,{Convert.ToBase64String(JpegBytes)}";
}

internal sealed record VisionContextMessage(string Role, string Content);

internal sealed record VisionAnalysisRequest(
    PreparedVisionImage Image,
    string Prompt,
    IReadOnlyList<VisionContextMessage> Context);

internal sealed record VisionResult(
    string Description,
    IReadOnlyList<string> Objects,
    string Ocr,
    string Confidence,
    IReadOnlyList<string> Uncertainty);

internal sealed record VisionProviderResponse(
    VisionResult Result,
    double TimeToHeadersMilliseconds);
