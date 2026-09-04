using Firefly.GameCaptureProbe.Core;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Firefly.GameCaptureProbe.Observer;

public static class TemporalContactSheetBuilder
{
    private const int TileWidth = 640;
    private const int TileHeight = 360;

    public static byte[] Build(IReadOnlyList<TemporalFrame> frames)
    {
        if (frames.Count is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(frames), "A contact sheet needs 1-4 frames.");

        using Bitmap sheet = new(TileWidth * 2, TileHeight * 2, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(sheet);
        graphics.Clear(Color.FromArgb(10, 12, 18));
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        using Font labelFont = new("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using SolidBrush labelBackground = new(Color.FromArgb(190, 0, 0, 0));
        using SolidBrush labelForeground = new(Color.White);

        for (int index = 0; index < frames.Count; index++)
        {
            TemporalFrame frame = frames[index];
            int column = index % 2;
            int row = index / 2;
            Rectangle tile = new(column * TileWidth, row * TileHeight, TileWidth, TileHeight);
            using Bitmap source = CreateBitmap(frame);
            Rectangle destination = Fit(source.Width, source.Height, tile);
            graphics.DrawImage(source, destination);
            string label = $"t{index + 1}  {frame.CapturedAt:HH:mm:ss.fff}  change={frame.Analysis.SceneChangeScore:F3}";
            SizeF labelSize = graphics.MeasureString(label, labelFont);
            RectangleF labelBox = new(tile.Left + 8, tile.Top + 8, labelSize.Width + 14, labelSize.Height + 8);
            graphics.FillRectangle(labelBackground, labelBox);
            graphics.DrawString(label, labelFont, labelForeground, labelBox.Left + 7, labelBox.Top + 4);
        }

        using MemoryStream output = new();
        ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
        using EncoderParameters parameters = new(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
        sheet.Save(output, jpegCodec, parameters);
        return output.ToArray();
    }

    private static Bitmap CreateBitmap(TemporalFrame frame)
    {
        Bitmap bitmap = new(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, frame.Width, frame.Height),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            int sourceStride = frame.Width * 4;
            if (data.Stride == sourceStride)
            {
                Marshal.Copy(frame.BgraPixels, 0, data.Scan0, frame.BgraPixels.Length);
            }
            else
            {
                for (int y = 0; y < frame.Height; y++)
                    Marshal.Copy(frame.BgraPixels, y * sourceStride, data.Scan0 + (y * data.Stride), sourceStride);
            }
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
        return new Rectangle(
            tile.Left + ((tile.Width - width) / 2),
            tile.Top + ((tile.Height - height) / 2),
            width,
            height);
    }
}
