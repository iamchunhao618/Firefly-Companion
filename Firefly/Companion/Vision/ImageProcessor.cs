using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Vision;

internal sealed class ImageProcessor
{
    private const int OrientationPropertyId = 0x0112;
    private readonly int _maximumWidth;
    private readonly int _maximumHeight;
    private readonly int _jpegQuality;
    private readonly int _maximumInputMb;

    public ImageProcessor(
        int maximumWidth,
        int maximumHeight,
        int jpegQuality,
        int maximumInputMb)
    {
        _maximumWidth = maximumWidth;
        _maximumHeight = maximumHeight;
        _jpegQuality = jpegQuality;
        _maximumInputMb = maximumInputMb;
    }

    public async Task<PreparedVisionImage> PrepareAsync(
        Stream input,
        VisionImageSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        int maximumBytes = checked(_maximumInputMb * 1024 * 1024);
        await using MemoryStream sourceBytes = new();
        byte[] buffer = new byte[81_920];
        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (sourceBytes.Length + read > maximumBytes)
                throw new InvalidDataException($"图片超过 {_maximumInputMb} MB 限制。");
            await sourceBytes.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        if (sourceBytes.Length == 0)
            throw new InvalidDataException("图片内容为空。");

        sourceBytes.Position = 0;
        using Image decoded = Image.FromStream(sourceBytes, useEmbeddedColorManagement: true, validateImageData: true);
        ApplyExifOrientation(decoded);
        if ((long)decoded.Width * decoded.Height > 100_000_000L)
            throw new InvalidDataException("图片像素尺寸过大。");

        double ratio = Math.Min(
            1d,
            Math.Min(
                _maximumWidth / (double)decoded.Width,
                _maximumHeight / (double)decoded.Height));
        int width = Math.Max(1, (int)Math.Round(decoded.Width * ratio));
        int height = Math.Max(1, (int)Math.Round(decoded.Height * ratio));

        using Bitmap output = new(width, height, PixelFormat.Format24bppRgb);
        output.SetResolution(96, 96);
        using (Graphics graphics = Graphics.FromImage(output))
        {
            graphics.Clear(Color.White);
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.DrawImage(decoded, new Rectangle(0, 0, width, height));
        }

        using MemoryStream encoded = new();
        ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders()
            .First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
        using EncoderParameters encoderParameters = new(1);
        encoderParameters.Param[0] = new EncoderParameter(
            Encoder.Quality,
            (long)_jpegQuality);
        output.Save(encoded, jpegCodec, encoderParameters);

        return new PreparedVisionImage(
            encoded.ToArray(),
            width,
            height,
            sourceBytes.Length,
            source);
    }

    private static void ApplyExifOrientation(Image image)
    {
        try
        {
            if (!image.PropertyIdList.Contains(OrientationPropertyId))
                return;
            byte[]? orientationBytes = image.GetPropertyItem(OrientationPropertyId)?.Value;
            if (orientationBytes is null || orientationBytes.Length < 2)
                return;
            ushort orientation = BitConverter.ToUInt16(orientationBytes, 0);
            RotateFlipType transform = orientation switch
            {
                2 => RotateFlipType.RotateNoneFlipX,
                3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.Rotate180FlipX,
                5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone,
                7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            };
            if (transform != RotateFlipType.RotateNoneFlipNone)
                image.RotateFlip(transform);
            image.RemovePropertyItem(OrientationPropertyId);
        }
        catch (ArgumentException)
        {
            // Invalid or absent EXIF orientation must not reject an otherwise valid image.
        }
    }
}
