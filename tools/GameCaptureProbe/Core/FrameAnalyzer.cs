namespace Firefly.GameCaptureProbe.Core;

public sealed class FrameAnalyzer
{
    private const int SampleWidth = 64;
    private const int SampleHeight = 36;
    private byte[]? _previousLuma;
    private double[]? _previousHistogram;

    public FrameAnalysis Analyze(CapturedPixels frame)
    {
        byte[] luma = DownsampleLuma(frame.BgraPixels, frame.Width, frame.Height, SampleWidth, SampleHeight);
        double[] histogram = BuildHistogram(luma);
        if (_previousLuma is null || _previousHistogram is null)
        {
            _previousLuma = luma;
            _previousHistogram = histogram;
            return new FrameAnalysis(frame.CaptureFrameId, frame.CapturedAt, 0, 0, 0, 0, true);
        }

        double meanDifference = 0;
        int hashChanges = 0;
        double currentMean = luma.Average(static value => (double)value);
        double previousMean = _previousLuma.Average(static value => (double)value);
        for (int index = 0; index < luma.Length; index++)
        {
            meanDifference += Math.Abs(luma[index] - _previousLuma[index]) / 255d;
            if ((luma[index] >= currentMean) != (_previousLuma[index] >= previousMean))
                hashChanges++;
        }
        meanDifference /= luma.Length;

        double histogramDistance = 0;
        for (int index = 0; index < histogram.Length; index++)
            histogramDistance += Math.Abs(histogram[index] - _previousHistogram[index]);
        histogramDistance /= 2d;

        double hashDistance = hashChanges / (double)luma.Length;
        double score = Math.Clamp(
            (meanDifference * 0.55) + (histogramDistance * 0.30) + (hashDistance * 0.15),
            0,
            1);

        _previousLuma = luma;
        _previousHistogram = histogram;
        return new FrameAnalysis(
            frame.CaptureFrameId,
            frame.CapturedAt,
            meanDifference,
            histogramDistance,
            hashDistance,
            score,
            false);
    }

    public static byte[] ResizeBgra(byte[] source, int sourceWidth, int sourceHeight, int maximumWidth = 320, int maximumHeight = 180)
    {
        double scale = Math.Min(1d, Math.Min(maximumWidth / (double)sourceWidth, maximumHeight / (double)sourceHeight));
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        byte[] result = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / height);
            for (int x = 0; x < width; x++)
            {
                int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / width);
                int sourceOffset = ((sourceY * sourceWidth) + sourceX) * 4;
                int targetOffset = ((y * width) + x) * 4;
                result[targetOffset] = source[sourceOffset];
                result[targetOffset + 1] = source[sourceOffset + 1];
                result[targetOffset + 2] = source[sourceOffset + 2];
                result[targetOffset + 3] = 255;
            }
        }
        return result;
    }

    private static byte[] DownsampleLuma(byte[] bgra, int sourceWidth, int sourceHeight, int width, int height)
    {
        byte[] result = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / height);
            for (int x = 0; x < width; x++)
            {
                int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / width);
                int offset = ((sourceY * sourceWidth) + sourceX) * 4;
                result[(y * width) + x] = (byte)Math.Clamp(
                    (int)Math.Round((bgra[offset + 2] * 0.2126) + (bgra[offset + 1] * 0.7152) + (bgra[offset] * 0.0722)),
                    0,
                    255);
            }
        }
        return result;
    }

    private static double[] BuildHistogram(byte[] luma)
    {
        double[] histogram = new double[16];
        foreach (byte value in luma)
            histogram[Math.Min(15, value / 16)]++;
        for (int index = 0; index < histogram.Length; index++)
            histogram[index] /= luma.Length;
        return histogram;
    }
}
