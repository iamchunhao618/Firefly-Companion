using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics;

namespace Firefly.Companion.Vision;

internal sealed record CapturedVisionImage(Stream Stream, string Label);

internal static class VisionCaptureService
{
    private const uint GwHwndNext = 2;
    private const uint PwRenderFullContent = 2;

    public static CapturedVisionImage CaptureScreen(RectInt32 bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("当前屏幕区域无效。");

        using Bitmap bitmap = new(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                bounds.X,
                bounds.Y,
                0,
                0,
                new Size(bounds.Width, bounds.Height),
                CopyPixelOperation.SourceCopy);
        }
        return new CapturedVisionImage(ToPngStream(bitmap), "当前屏幕");
    }

    public static CapturedVisionImage CaptureWindowBehind(nint ownerWindow)
    {
        nint target = FindWindowBehind(ownerWindow);
        if (target == 0)
            throw new InvalidOperationException("没有找到可捕获的其他窗口。");
        if (!GetWindowRect(target, out NativeRect rect))
            throw new InvalidOperationException("无法读取目标窗口区域。");

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("目标窗口尺寸无效。");

        using Bitmap bitmap = new(width, height, PixelFormat.Format24bppRgb);
        bool captured;
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            nint hdc = graphics.GetHdc();
            try
            {
                captured = PrintWindow(target, hdc, PwRenderFullContent);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
            if (!captured)
            {
                graphics.CopyFromScreen(
                    rect.Left,
                    rect.Top,
                    0,
                    0,
                    new Size(width, height),
                    CopyPixelOperation.SourceCopy);
            }
        }

        return new CapturedVisionImage(ToPngStream(bitmap), GetWindowTitle(target));
    }

    private static nint FindWindowBehind(nint ownerWindow)
    {
        uint currentProcessId = (uint)Environment.ProcessId;
        for (nint window = GetTopWindow(0); window != 0; window = GetWindow(window, GwHwndNext))
        {
            if (window == ownerWindow || !IsWindowVisible(window) || IsIconic(window))
                continue;
            _ = GetWindowThreadProcessId(window, out uint processId);
            if (processId == currentProcessId)
                continue;
            if (!GetWindowRect(window, out NativeRect rect)
                || rect.Right - rect.Left < 120
                || rect.Bottom - rect.Top < 80)
            {
                continue;
            }
            string title = GetWindowTitle(window);
            if (string.IsNullOrWhiteSpace(title)
                || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            return window;
        }
        return 0;
    }

    private static string GetWindowTitle(nint window)
    {
        int length = GetWindowTextLength(window);
        if (length <= 0)
            return "当前窗口";
        StringBuilder title = new(length + 1);
        _ = GetWindowText(window, title, title.Capacity);
        string value = title.ToString().Trim();
        return value.Length == 0 ? "当前窗口" : value;
    }

    private static MemoryStream ToPngStream(Bitmap bitmap)
    {
        MemoryStream stream = new();
        bitmap.Save(stream, ImageFormat.Png);
        stream.Position = 0;
        return stream;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetTopWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maximumCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint window, nint destination, uint flags);
}
