using Firefly.GameCaptureProbe.Core;
using Firefly.GameCaptureProbe.Observer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.Graphics.Capture;

namespace Firefly.GameCaptureProbe;

public sealed partial class MainWindow : Window
{
    private readonly string _projectRoot;
    private readonly ProbeDiagnostics _diagnostics;
    private GameCaptureProbeSession? _session;
    private GameObserverCoordinator? _observer;
    private readonly ObserverSettings _observerSettings;
    private bool _paused;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        _projectRoot = LocateProjectRoot();
        _diagnostics = new ProbeDiagnostics(_projectRoot);
        _observerSettings = ObserverSettings.Load(_projectRoot);
        ObserverModelText.Text = _observerSettings.IsConfigured
            ? $"模型：{_observerSettings.Model}（默认关闭）"
            : "未找到可用的 Vision 配置";
        AppWindow.Resize(new SizeInt32(920, 690));
        AppWindow.Closing += AppWindow_Closing;
    }

    private async void SelectButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GraphicsCapturePicker picker = new();
            nint windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
            GraphicsCaptureItem? item = await picker.PickSingleItemAsync();
            if (item is null)
            {
                MessageText.Text = "没有选择窗口。";
                return;
            }

            await StopCurrentSessionAsync("replace_selection");
            GameCaptureProbeSession session = new(_diagnostics);
            session.SnapshotChanged += Session_SnapshotChanged;
            session.SessionStopped += Session_SessionStopped;
            session.FrameSelected += Session_FrameSelected;
            _session = session;
            await session.StartAsync(item);
            if (_observerSettings.IsConfigured)
            {
                _observer = new GameObserverCoordinator(_diagnostics, _observerSettings, session.SessionId);
                _observer.ObservationCompleted += Observer_ObservationCompleted;
                _observer.StateChanged += Observer_StateChanged;
                _observer.ObservationFailed += Observer_ObservationFailed;
            }
            _paused = false;
            SelectButton.IsEnabled = false;
            PauseButton.IsEnabled = true;
            StopButton.IsEnabled = true;
            ObserverToggle.IsEnabled = _observer is not null;
            ObserverToggle.IsOn = false;
            PauseButton.Content = "暂停观察";
            MessageText.Text = "捕获已开始。画面只在内存中用于本地低成本变化检测。";
        }
        catch (Exception exception)
        {
            MessageText.Text = $"启动失败：{exception.Message}";
            await StopCurrentSessionAsync("start_failed");
        }
    }

    private void ObserverToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_observer is null)
        {
            if (ObserverToggle.IsOn)
                ObserverToggle.IsOn = false;
            return;
        }
        _observer.Enabled = ObserverToggle.IsOn;
        MessageText.Text = ObserverToggle.IsOn
            ? "云端 temporal 观察已开启：只有被自适应采样选中的关键帧会发送，最短请求间隔 4 秒。"
            : "云端观察已关闭；本地捕获与变化检测继续运行。";
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
            return;
        _paused = !_paused;
        _session.SetPaused(_paused);
        if (_paused && ObserverToggle.IsOn)
            ObserverToggle.IsOn = false;
        PauseButton.Content = _paused ? "继续观察" : "暂停观察";
        MessageText.Text = _paused
            ? "观察已暂停；新帧会立即丢弃，不做 CPU 读回。"
            : "观察已恢复。";
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopCurrentSessionAsync("user_stop");
        MessageText.Text = "捕获、后台 worker 和内存关键帧均已停止并释放。";
    }

    private void Session_SnapshotChanged(object? sender, CaptureProbeSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            StateText.Text = snapshot.State;
            if (!string.IsNullOrWhiteSpace(snapshot.WindowName))
                WindowText.Text = snapshot.WindowName;
            SizeText.Text = $"{snapshot.Width} × {snapshot.Height}";
            FpsText.Text = $"{snapshot.CaptureFramesPerSecond:F1} / {snapshot.AnalysisFramesPerSecond:F1}";
            FrameCountText.Text = $"{snapshot.CapturedFrames} / {snapshot.DroppedFrames}";
            AnalysisCountText.Text = $"{snapshot.AnalyzedFrames} / {snapshot.SelectedFrames}";
            ScoreText.Text = snapshot.LastSceneChangeScore.ToString("F3");
            ReasonText.Text = snapshot.LastSelectionReason;
        });
    }

    private void Session_SessionStopped(object? sender, string reason)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (reason == "window_closed")
                MessageText.Text = "目标窗口已关闭，捕获已自动停止。";
            SelectButton.IsEnabled = true;
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            ObserverToggle.IsEnabled = false;
            ObserverToggle.IsOn = false;
        });
    }

    private void Session_FrameSelected(object? sender, TemporalFrame frame)
    {
        GameCaptureProbeSession? session = _session;
        if (session is not null)
            _observer?.OnFrameSelected(session.TemporalFrames);
    }

    private void Observer_ObservationCompleted(object? sender, GameObserverResult result)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SceneText.Text = result.Observation.SceneType;
            ObservationText.Text = string.IsNullOrWhiteSpace(result.Observation.SceneSummary)
                ? "未得到可靠描述"
                : result.Observation.SceneSummary;
            SalienceText.Text = $"{result.Observation.Salience:F2} / {result.Observation.Confidence:F2}，{result.TotalMilliseconds:F0} ms";
        });
    }

    private void Observer_StateChanged(object? sender, GameSessionState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            TemporalStateText.Text = $"{state.DeathCount} / {(state.DialogueVisible || state.Cutscene ? "是" : "否")}";
        });
    }

    private void Observer_ObservationFailed(object? sender, string error)
    {
        DispatcherQueue.TryEnqueue(() => MessageText.Text = $"观察请求失败（本地捕获不受影响）：{error}");
    }

    private async Task StopCurrentSessionAsync(string reason)
    {
        GameCaptureProbeSession? session = _session;
        _session = null;
        if (session is null)
            return;
        session.SnapshotChanged -= Session_SnapshotChanged;
        session.SessionStopped -= Session_SessionStopped;
        session.FrameSelected -= Session_FrameSelected;
        GameObserverCoordinator? observer = _observer;
        _observer = null;
        if (observer is not null)
        {
            observer.ObservationCompleted -= Observer_ObservationCompleted;
            observer.StateChanged -= Observer_StateChanged;
            observer.ObservationFailed -= Observer_ObservationFailed;
            observer.Dispose();
        }
        await session.StopAsync(reason);
        await session.DisposeAsync();
        _paused = false;
        SelectButton.IsEnabled = true;
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        ObserverToggle.IsEnabled = false;
        ObserverToggle.IsOn = false;
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing)
            return;
        args.Cancel = true;
        _closing = true;
        await StopCurrentSessionAsync("window_exit");
        _diagnostics.Dispose();
        AppWindow.Closing -= AppWindow_Closing;
        Close();
    }

    private static string LocateProjectRoot()
    {
        DirectoryInfo? current = new(Environment.CurrentDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Firefly")) &&
                Directory.Exists(Path.Combine(current.FullName, "docs")))
                return current.FullName;
            current = current.Parent;
        }
        return Environment.CurrentDirectory;
    }
}
