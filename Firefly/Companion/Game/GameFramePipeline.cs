using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Firefly.Companion.Game;

internal sealed class GameFrameAnalyzer
{
    internal const double ActiveThreshold = 0.10;
    internal const double MajorThreshold = 0.28;
    private const int SampleWidth = 64;
    private const int SampleHeight = 36;
    private byte[]? _previousLuma;
    private double[]? _previousHistogram;

    public GameFrameAnalysis Analyze(GameCapturedPixels frame)
    {
        byte[] luma = DownsampleLuma(frame.BgraPixels, frame.Width, frame.Height);
        double[] histogram = BuildHistogram(luma);
        if (_previousLuma is null || _previousHistogram is null)
        {
            _previousLuma = luma;
            _previousHistogram = histogram;
            return new GameFrameAnalysis(frame.CaptureFrameId, frame.CapturedAt, 0, 0, 0, 0, true);
        }

        double currentMean = luma.Average(static value => (double)value);
        double previousMean = _previousLuma.Average(static value => (double)value);
        double meanDifference = 0;
        int hashChanges = 0;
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
        return new GameFrameAnalysis(
            frame.CaptureFrameId,
            frame.CapturedAt,
            meanDifference,
            histogramDistance,
            hashDistance,
            score,
            false);
    }

    public static (byte[] Pixels, int Width, int Height) ResizeBgra(
        byte[] source,
        int sourceWidth,
        int sourceHeight,
        int maximumWidth = 320,
        int maximumHeight = 180)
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
        return (result, width, height);
    }

    private static byte[] DownsampleLuma(byte[] bgra, int sourceWidth, int sourceHeight)
    {
        byte[] result = new byte[SampleWidth * SampleHeight];
        for (int y = 0; y < SampleHeight; y++)
        {
            int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / SampleHeight);
            for (int x = 0; x < SampleWidth; x++)
            {
                int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / SampleWidth);
                int offset = ((sourceY * sourceWidth) + sourceX) * 4;
                result[(y * SampleWidth) + x] = (byte)Math.Clamp(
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

internal sealed class GameAdaptiveSampler
{
    private static readonly TimeSpan StableInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan MajorDebounce = TimeSpan.FromSeconds(1.5);
    private DateTimeOffset? _lastSelection;
    private DateTimeOffset? _lastMajorSelection;

    public GameSamplingDecision Decide(GameFrameAnalysis analysis)
    {
        if (analysis.IsBaseline)
        {
            _lastSelection = analysis.CapturedAt;
            return new GameSamplingDecision(true, "baseline", "baseline");
        }

        TimeSpan elapsed = analysis.CapturedAt - (_lastSelection ?? DateTimeOffset.MinValue);
        if (analysis.SceneChangeScore >= GameFrameAnalyzer.MajorThreshold)
        {
            if (_lastMajorSelection is null || analysis.CapturedAt - _lastMajorSelection >= MajorDebounce)
            {
                _lastSelection = analysis.CapturedAt;
                _lastMajorSelection = analysis.CapturedAt;
                return new GameSamplingDecision(true, "major_scene_change", "major");
            }
            return new GameSamplingDecision(false, "major_debounce", "major");
        }

        if (analysis.SceneChangeScore >= GameFrameAnalyzer.ActiveThreshold && elapsed >= ActiveInterval)
        {
            _lastSelection = analysis.CapturedAt;
            return new GameSamplingDecision(true, "active_interval", "active");
        }

        if (elapsed >= StableInterval)
        {
            _lastSelection = analysis.CapturedAt;
            return new GameSamplingDecision(true, "stable_heartbeat", "stable");
        }

        return new GameSamplingDecision(false, "below_threshold_or_interval", analysis.SceneChangeScore >= GameFrameAnalyzer.ActiveThreshold ? "active" : "stable");
    }
}

internal sealed class GameTemporalFrameBuffer
{
    private readonly object _gate = new();
    private readonly Queue<GameTemporalFrame> _frames = new();

    public void Add(GameTemporalFrame frame)
    {
        lock (_gate)
        {
            _frames.Enqueue(frame);
            while (_frames.Count > 4)
                _frames.Dequeue();
        }
    }

    public IReadOnlyList<GameTemporalFrame> Snapshot()
    {
        lock (_gate)
            return _frames.ToArray();
    }

    public void Clear()
    {
        lock (_gate)
            _frames.Clear();
    }
}

internal static class GameTemporalContactSheetBuilder
{
    private const int TileWidth = 640;
    private const int TileHeight = 360;

    public static byte[] Build(IReadOnlyList<GameTemporalFrame> frames)
    {
        if (frames.Count is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(frames));
        using Bitmap sheet = new(TileWidth * 2, TileHeight * 2, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(sheet);
        graphics.Clear(Color.FromArgb(10, 12, 18));
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        using Font font = new("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using SolidBrush background = new(Color.FromArgb(190, 0, 0, 0));
        using SolidBrush foreground = new(Color.White);
        for (int index = 0; index < frames.Count; index++)
        {
            GameTemporalFrame frame = frames[index];
            Rectangle tile = new((index % 2) * TileWidth, (index / 2) * TileHeight, TileWidth, TileHeight);
            using Bitmap source = CreateBitmap(frame);
            Rectangle destination = Fit(source.Width, source.Height, tile);
            graphics.DrawImage(source, destination);
            string label = $"t{index + 1}  {frame.CapturedAt:HH:mm:ss.fff}  change={frame.Analysis.SceneChangeScore:F3}";
            SizeF size = graphics.MeasureString(label, font);
            RectangleF box = new(tile.Left + 8, tile.Top + 8, size.Width + 14, size.Height + 8);
            graphics.FillRectangle(background, box);
            graphics.DrawString(label, font, foreground, box.Left + 7, box.Top + 4);
        }
        using MemoryStream output = new();
        ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(item => item.FormatID == ImageFormat.Jpeg.Guid);
        using EncoderParameters parameters = new(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
        sheet.Save(output, codec, parameters);
        return output.ToArray();
    }

    private static Bitmap CreateBitmap(GameTemporalFrame frame)
    {
        Bitmap bitmap = new(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int sourceStride = frame.Width * 4;
            if (data.Stride == sourceStride)
                Marshal.Copy(frame.BgraPixels, 0, data.Scan0, frame.BgraPixels.Length);
            else
                for (int y = 0; y < frame.Height; y++)
                    Marshal.Copy(frame.BgraPixels, y * sourceStride, data.Scan0 + (y * data.Stride), sourceStride);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    private static Rectangle Fit(int sourceWidth, int sourceHeight, Rectangle tile)
    {
        double scale = Math.Min(tile.Width / (double)sourceWidth, tile.Height / (double)sourceHeight);
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        return new Rectangle(tile.Left + ((tile.Width - width) / 2), tile.Top + ((tile.Height - height) / 2), width, height);
    }
}
