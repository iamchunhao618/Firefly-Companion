using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Firefly.Companion.Proactive;

internal interface IActivityProbe
{
    /// <summary>System-wide idle time and the foreground window; null foreground when unknown.</summary>
    ActivitySample Sample(DateTimeOffset now);
}

/// <summary>
/// Turns raw samples into presence: away, just returned (and after how long), how long the
/// user has been continuously at the computer, and how long the current activity has lasted.
/// Pure logic so the engine can be tested with simulated days.
/// </summary>
internal sealed class ActivityTracker
{
    private readonly Func<ProactiveConfig> _config;
    private DateTimeOffset? _presentSince;
    private DateTimeOffset? _awaySince;
    private DateTimeOffset? _returnedAt;
    private TimeSpan? _lastAwayLength;
    private ActivityCategory? _category;
    private ActivityCategory? _previousCategory;
    private DateTimeOffset _categorySince;

    public ActivityTracker(Func<ProactiveConfig> config) => _config = config;

    public ActivityState Current { get; private set; } = ActivityState.Unknown;

    public ActivityState Update(ActivitySample sample)
    {
        ProactiveConfig config = _config();
        TimeSpan awayThreshold = TimeSpan.FromMinutes(config.AwayMinutes);
        DateTimeOffset now = sample.At;
        bool away = sample.Idle >= awayThreshold;

        if (away)
        {
            // the user left when input stopped, not when the threshold was crossed
            _awaySince ??= now - sample.Idle;
            _presentSince = null;
        }
        else
        {
            if (_awaySince is DateTimeOffset leftAt)
            {
                _lastAwayLength = now - sample.Idle - leftAt;
                _returnedAt = now - sample.Idle;
                _awaySince = null;
            }
            _presentSince ??= now - sample.Idle;
        }

        TimeSpan? returnedAfter = null;
        if (!away && _returnedAt is DateTimeOffset returned && _lastAwayLength is TimeSpan length &&
            now - returned <= TimeSpan.FromMinutes(config.ReturnWindowMinutes))
            returnedAfter = length;

        ActivityCategory category = sample.Foreground?.Category ?? ActivityCategory.Unknown;
        if (category != ActivityCategory.Companion && category != _category)
        {
            // switching to the companion's own window is not a change of activity
            _previousCategory = _category;
            _category = category;
            _categorySince = now;
        }

        Current = new ActivityState(
            sample.Idle,
            away,
            returnedAfter,
            _presentSince is DateTimeOffset since && !away ? now - since : TimeSpan.Zero,
            sample.Foreground,
            _previousCategory,
            _category is null ? TimeSpan.Zero : now - _categorySince);
        return Current;
    }

    /// <summary>Forget a return once it was greeted, so it is not greeted twice.</summary>
    public void ConsumeReturn() => _returnedAt = null;
}

/// <summary>Reads idle time (GetLastInputInfo) and the foreground window on Windows.</summary>
internal sealed class Win32ActivityProbe : IActivityProbe
{
    private readonly Func<ProactiveConfig> _config;
    private readonly int _ownProcessId = Environment.ProcessId;

    public Win32ActivityProbe(Func<ProactiveConfig> config) => _config = config;

    public ActivitySample Sample(DateTimeOffset now) => new(now, ReadIdle(), ReadForeground());

    private static TimeSpan ReadIdle()
    {
        LastInputInfo info = new() { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;
        uint elapsed = unchecked((uint)Environment.TickCount - info.Time);
        return TimeSpan.FromMilliseconds(elapsed);
    }

    private ForegroundInfo? ReadForeground()
    {
        try
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero)
                return null;
            GetWindowThreadProcessId(window, out uint processId);
            string processName;
            if (processId == _ownProcessId)
            {
                processName = "fireflycompanion";
            }
            else
            {
                using Process process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
            }
            StringBuilder title = new(256);
            GetWindowText(window, title, title.Capacity);
            bool fullscreen = IsFullscreen(window);
            string titleText = title.ToString();
            return new ForegroundInfo(processName, titleText, fullscreen, _config().Categorize(processName, titleText, fullscreen));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // the process exited between the calls, or access was denied
        }
    }

    private static bool IsFullscreen(IntPtr window)
    {
        if (window == GetShellWindow() || window == GetDesktopWindow())
            return false;
        if (!GetWindowRect(window, out Rect rect))
            return false;
        IntPtr monitor = MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */);
        MonitorInfo info = new() { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return false;
        return rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top &&
               rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
}
