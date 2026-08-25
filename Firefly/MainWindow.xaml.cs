using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Firefly.Companion;
using Firefly.Companion.Avatar;
using Firefly.Companion.Events;
using Firefly.Companion.LLM;
using Firefly.Companion.Relationship;
using Firefly.Companion.Tools;
using Firefly.Companion.Vision;
using Firefly.Companion.Voice;
using Live2DCSharpSDK.WinUI.LApp;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Timers;
using Vanara.PInvoke;
using Windows.Graphics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using CancellationToken = System.Threading.CancellationToken;
using CancellationTokenSource = System.Threading.CancellationTokenSource;


namespace Firefly;

[ObservableObject]
public sealed partial class MainWindow : Window
{

    private CompanionSession? _companionSession;
    private AvatarController? _avatarController;
    private AvatarBehaviorCoordinator? _avatarCoordinator;
    private AvatarDiagnosticsLogger? _avatarDiagnostics;
    private VoiceInputController? _voiceInputController;
    private VisionCoordinator? _visionCoordinator;
    private CompanionEventEngine? _eventEngine;
    private EventStore? _eventStore;
    private ToolCoordinator? _toolCoordinator;
    private CancellationTokenSource? _companionTurnCancellation;
    private CompanionSettings? _companionSettings;

    private readonly UserSettings _userSettings = UserSettingsStore.Load();
    private DispatcherQueueTimer? _settingsSaveTimer;
    private CancellationTokenSource? _speechBubbleCancellation;
    private string _speechBubblePreview = string.Empty;
    private bool _isSideBubbleVisible;
    private bool _uiSettingsReady;
    private bool _isVisionBusy;
    private bool _isPetVisible = true;
    private bool _updatingToolPermissionControls;
    private DrawerPage _drawerPage;

    private const double PetBaseWidth = 620;
    private const double PetBaseHeight = 540;
    private const double DrawerWidth = 340;
    private const double SideBubbleWidth = 220;

    private enum DrawerPage
    {
        None,
        Chat,
        Events,
        Settings,
    }

    public ObservableCollection<CompanionMessageViewModel> CompanionMessages { get; } = [];

    public ObservableCollection<CompanionMessageViewModel> EventInboxItems { get; } = [];


    public string AppVersion => AppSetting.AppVersion;


    public nint WindowHandle => WindowNative.GetWindowHandle(this);

    public float UIScale => User32.GetDpiForWindow(WindowHandle) / 96f;


    private readonly ComCtl32.SUBCLASSPROC windowSubclassProc;

    private LowLevelKeyboardProc? _keyboardProc;
    private nint _keyboardHook;
    private bool _globalF2Down;
    private bool _isDraggingPet;
    private Windows.Foundation.Point _petDragAnchor;



    public MainWindow()
    {
        InitializeComponent();
        InitializeMainWindow();
        ApplyUserSettingsToControls();
        _uiSettingsReady = true;
        InitializeCompanion();
        UpdateGlobalF2Hook();
        windowSubclassProc = new(WindowSubclassProc);
        ComCtl32.SetWindowSubclass(WindowHandle, windowSubclassProc, 1001, IntPtr.Zero);
    }


    private void InitializeCompanion()
    {
        try
        {
            CompanionVoiceButton.IsEnabled = false;
            CompanionSettings settings = CompanionSettings.Load();
            _companionSettings = settings;
            if (!settings.IsLlmConfigured)
            {
                CompanionSendButton.IsEnabled = false;
                SetCompanionStatus("请在 .env 中配置 FAST_LLM_BASE_URL 和 FAST_LLM_MODEL");
                return;
            }

            var provider = new OpenAICompatibleProvider(settings);
            var ttsClient = new GptSovitsClient(settings);
            var latencyLogger = new LatencyLogger(Environment.CurrentDirectory);
            _avatarDiagnostics = new AvatarDiagnosticsLogger(Environment.CurrentDirectory);
            EmotionMap emotionMap = EmotionMap.Load(settings.EmotionMapPath);
            _avatarController = new AvatarController(
                emotionMap,
                new Live2dAvatarDriver(() => live2dPanel.LApp.Live2dManager.GetModelNum() > 0
                    ? live2dPanel.LApp.Live2dManager.GetModel(0)
                    : null),
                action =>
                {
                    if (DispatcherQueue.HasThreadAccess)
                        action();
                    else
                        DispatcherQueue.TryEnqueue(() => action());
                },
                _avatarDiagnostics);
            _avatarCoordinator = new AvatarBehaviorCoordinator(_avatarController, _avatarDiagnostics);
            _companionSession = new CompanionSession(
                settings,
                provider,
                ttsClient,
                latencyLogger,
                _avatarDiagnostics);
            InitializeTools(settings);
            InitializeEventEngine(settings);
            if (settings.IsVisionConfigured)
            {
                try
                {
                    _visionCoordinator = new VisionCoordinator(
                        settings,
                        VisionProviderFactory.Create(settings),
                        latencyLogger);
                }
                catch (Exception ex)
                {
                    // Vision is optional and must never disable normal companion chat.
                    Debug.WriteLine($"Vision input is disabled: {ex.Message}");
                }
            }
            VisionContextMenu.IsEnabled = _visionCoordinator is not null;
            if (settings.VoiceInputEnabled)
            {
                try
                {
                    _voiceInputController = new VoiceInputController(settings, latencyLogger);
                }
                catch (Exception ex)
                {
                    // Voice input is optional; an invalid local endpoint must not disable text chat.
                    Debug.WriteLine($"Voice input is disabled: {ex.Message}");
                }
            }
            CompanionVoiceButton.IsEnabled = _voiceInputController is not null && _userSettings.EnableF2Voice;
            ContextVoiceItem.IsEnabled = _voiceInputController is not null && _userSettings.EnableF2Voice;
            CompanionMessages.Add(new CompanionMessageViewModel("流萤", "我在。想聊点什么？"));
            SetCompanionStatus("就绪");
            if (_userSettings.DebugMode)
                _ = RefreshRelationshipInspectorAsync();
            _ = WarmupCompanionAudioAsync(_companionSession);
        }
        catch (Exception ex)
        {
            CompanionSendButton.IsEnabled = false;
            SetCompanionStatus($"AI Companion 初始化失败：{ex.Message}");
            Debug.WriteLine(ex);
        }
    }

    private static async Task WarmupCompanionAudioAsync(CompanionSession session)
    {
        try
        {
            await session.WarmupTtsAsync(CancellationToken.None);
            Debug.WriteLine("GPT-SoVITS silent warmup completed.");
        }
        catch (Exception ex)
        {
            // Do not make chat unavailable when the optional local TTS service is still starting.
            Debug.WriteLine($"GPT-SoVITS silent warmup skipped: {ex.Message}");
        }
    }


    private void InitializeTools(CompanionSettings settings)
    {
        try
        {
            _toolCoordinator = ToolFactory.Create(settings, Environment.CurrentDirectory);
            _toolCoordinator.InspectorChanged += ToolCoordinator_InspectorChanged;
            UpdateToolPermissionControls();
            RefreshToolInspector();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"External tools are disabled: {ex.Message}");
            _toolCoordinator = null;
            SearchPermissionToggle.IsEnabled = false;
            CalendarPermissionToggle.IsEnabled = false;
            WeatherPermissionToggle.IsEnabled = false;
        }
    }


    private void ToolCoordinator_InspectorChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateToolPermissionControls();
            RefreshToolInspector();
        });
    }


    private void UpdateToolPermissionControls()
    {
        if (_toolCoordinator is null || SearchPermissionToggle is null)
            return;
        _updatingToolPermissionControls = true;
        try
        {
            SearchPermissionToggle.IsEnabled = _toolCoordinator.IsAvailable(ToolNames.WebSearch);
            CalendarPermissionToggle.IsEnabled = _toolCoordinator.IsAvailable(ToolNames.Calendar);
            WeatherPermissionToggle.IsEnabled = _toolCoordinator.IsAvailable(ToolNames.Weather);
            SearchPermissionToggle.IsOn = _toolCoordinator.GetPermission(ToolNames.WebSearch) == ToolPermissionState.Allowed;
            CalendarPermissionToggle.IsOn = _toolCoordinator.GetPermission(ToolNames.Calendar) == ToolPermissionState.Allowed;
            WeatherPermissionToggle.IsOn = _toolCoordinator.GetPermission(ToolNames.Weather) == ToolPermissionState.Allowed;
        }
        finally
        {
            _updatingToolPermissionControls = false;
        }
    }


    private void RefreshToolInspector()
    {
        if (_toolCoordinator is null || ToolInspectorText is null)
            return;
        ToolInspectorSnapshot snapshot = _toolCoordinator.GetSnapshot();
        string permissions = string.Join(" · ", snapshot.Permissions.Select(item => $"{item.Key}:{item.Value}"));
        string lastResult = snapshot.LastResult is null
            ? "无结果"
            : $"{snapshot.LastResult.ToolName}/{(snapshot.LastResult.Success ? "成功" : "失败")} · {snapshot.LastResult.Timestamp.ToLocalTime():HH:mm:ss}";
        ToolInspectorText.Text = snapshot.Calls.Count == 0
            ? $"权限：{permissions}\nLast result：{lastResult}\n尚无工具调用。"
            : $"权限：{permissions}\nLast result：{lastResult}\n最近：{snapshot.Calls[0].DisplayText}";
    }


    private async Task<bool> RequestToolPermissionAsync(
        ToolPermissionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!DispatcherQueue.HasThreadAccess)
        {
            TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try { completion.SetResult(await RequestToolPermissionAsync(request, cancellationToken)); }
                catch (Exception ex) { completion.SetException(ex); }
            }))
            {
                return false;
            }
            return await completion.Task;
        }

        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = $"允许使用“{request.DisplayName}”吗？",
            Content = $"{request.Description}\n\n数据说明：{request.DataDisclosure}\n\n你的选择会保存到 config/tool_permissions.json，可以随时在设置里修改。",
            PrimaryButtonText = "允许并记住",
            CloseButtonText = "拒绝",
            DefaultButton = ContentDialogButton.Primary
        };
        ContentDialogResult result = await dialog.ShowAsync();
        bool allowed = result == ContentDialogResult.Primary;
        DispatcherQueue.TryEnqueue(UpdateToolPermissionControls);
        return allowed;
    }


    private void InitializeEventEngine(CompanionSettings settings)
    {
        if (_companionSession is null)
            return;
        _eventStore = new EventStore(settings.LongTermMemoryDatabasePath);
        _eventEngine = new CompanionEventEngine(
            _eventStore,
            async cancellationToken =>
            {
                CompanionEventContextData data = await _companionSession.GetEventContextAsync(cancellationToken);
                return new EventEvaluationContext(
                    DateTimeOffset.UtcNow,
                    data.Relationship,
                    data.Memories,
                    _isPetVisible,
                    _companionSession.IsTurnRunning || _isVisionBusy);
            },
            BuildEventPolicySettings,
            (eventRecord, cancellationToken) => _companionSession.TryComposeProactiveEventAsync(eventRecord, cancellationToken),
            DisplayProactiveEventAsync);
        _companionSession.PersistentInteractionCompleted += OnPersistentInteractionCompletedAsync;
        _eventEngine.StateChanged += EventEngine_StateChanged;
        _eventEngine.Start();
        if (!_userSettings.EnableProactiveEvents)
            _eventEngine.Pause();
        _ = RefreshEventInboxAsync();
    }


    private EventPolicySettings BuildEventPolicySettings()
    {
        TimeOnly start = TimeOnly.TryParse(_userSettings.ProactiveQuietHoursStart, out TimeOnly parsedStart)
            ? parsedStart
            : new TimeOnly(23, 0);
        TimeOnly end = TimeOnly.TryParse(_userSettings.ProactiveQuietHoursEnd, out TimeOnly parsedEnd)
            ? parsedEnd
            : new TimeOnly(8, 0);
        return new EventPolicySettings(
            _userSettings.EnableProactiveEvents,
            _userSettings.ProactiveMaxEventsPerDay,
            _userSettings.ProactiveMinimumIntervalHours,
            start,
            end,
            _userSettings.ProactiveMemoryCallbackProbability,
            _userSettings.ProactiveAbsenceProbability);
    }


    private Task OnPersistentInteractionCompletedAsync(
        CompanionInteractionCompleted interaction,
        CancellationToken cancellationToken) =>
        _eventEngine?.RecordInteractionAsync(interaction, cancellationToken) ?? Task.CompletedTask;


    private async Task DisplayProactiveEventAsync(
        CompanionEventRecord eventRecord,
        string content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await RunOnUiAsync(() =>
        {
            CompanionMessages.Add(new CompanionMessageViewModel("流萤", content));
            BeginSpeechBubble();
            UpdateSpeechBubble(content);
            ScheduleSpeechBubbleDismiss();
        });
        await RefreshEventInboxAsync();
    }


    private void EventEngine_StateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshEventDiagnostics();
            _ = RefreshEventInboxAsync();
        });
    }


    private async Task RefreshEventInboxAsync()
    {
        if (_eventStore is null)
            return;
        try
        {
            IReadOnlyList<CompanionEventRecord> records = await _eventStore.GetRecentAsync(100, CancellationToken.None);
            await RunOnUiAsync(() =>
            {
                EventInboxItems.Clear();
                foreach (CompanionEventRecord record in records)
                {
                    string reason = string.IsNullOrWhiteSpace(record.RejectionReason)
                        ? record.TriggerReason
                        : $"{record.TriggerReason}\n未发送原因：{record.RejectionReason}";
                    EventInboxItems.Add(new CompanionMessageViewModel(
                        $"{record.TypeLabel} · {record.StatusLabel} · {record.CreatedText}",
                        $"{record.DisplayContent}\n\n为什么出现：{reason}"));
                }
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Event Inbox refresh failed: {ex.Message}");
        }
    }


    private void RefreshEventDiagnostics()
    {
        if (_eventEngine is null || EventDiagnosticsText is null)
            return;
        EventEngineSnapshot snapshot = _eventEngine.GetSnapshot();
        string schedule = snapshot.NextCheckAt is null
            ? "已暂停"
            : snapshot.NextCheckAt.Value.ToLocalTime().ToString("HH:mm:ss");
        EventDiagnosticsText.Text = snapshot.Diagnostics.Count == 0
            ? $"下次检查：{schedule}\n暂无候选诊断。"
            : $"下次检查：{schedule}\n{snapshot.Diagnostics[0].DisplayText}";
    }


    private async void CompanionSendButton_Click(object sender, RoutedEventArgs e)
    {
        await SendCompanionMessageAsync();
    }


    private async void CompanionInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.F2)
        {
            e.Handled = true;
            if (_keyboardHook == 0)
                await StartPushToTalkAsync();
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await SendCompanionMessageAsync();
        }
    }


    private async Task SendCompanionMessageAsync(
        string? suppliedText = null,
        Guid? traceTurnId = null,
        long? traceStartedTimestamp = null,
        CompanionTurnRequest? turnRequest = null,
        string? displayUserText = null)
    {
        if (_companionSession is null
            || !CompanionSendButton.IsEnabled
            || (_isVisionBusy && turnRequest is null))
            return;

        string userText = (turnRequest?.UserText ?? suppliedText ?? CompanionInput.Text).Trim();
        if (userText.Length == 0)
            return;

        if (suppliedText is null)
            CompanionInput.Text = "";
        CompanionSendButton.IsEnabled = false;
        CompanionInput.IsEnabled = false;
        CompanionMessages.Add(new CompanionMessageViewModel("你", displayUserText ?? userText));
        CompanionMessageViewModel assistantMessage = new("流萤", "");
        CompanionMessages.Add(assistantMessage);
        CompanionMessageList.ScrollIntoView(assistantMessage);
        BeginSpeechBubble();

        _companionTurnCancellation?.Cancel();
        _companionTurnCancellation?.Dispose();
        _companionTurnCancellation = new CancellationTokenSource();
        Guid activeTurnId = traceTurnId ?? Guid.CreateVersion7();
        long activeTurnStarted = traceStartedTimestamp ?? Stopwatch.GetTimestamp();

        try
        {
            CompanionTurnRequest activeRequest = turnRequest ?? new CompanionTurnRequest(userText);
            // Phase 9 intentionally does not auto-plan Vision + Tool chains.
            // Keeping those paths separate also guarantees external results
            // never inherit Vision's short retained-context lifetime.
            if (_toolCoordinator is not null && turnRequest?.TransientContext is null)
            {
                ToolPreparation preparation = await _toolCoordinator.PrepareAsync(
                    userText,
                    RequestToolPermissionAsync,
                    _companionTurnCancellation.Token,
                    route => RunOnUiAsync(() => ShowToolActivityBubble(route.Request?.ToolName)));
                if (preparation.Route.NeedsTool)
                {
                    SetCompanionStatus(preparation.Result?.Success == true
                        ? "已取得外部信息，正在整理…"
                        : "外部工具不可用，正在自然降级…");
                }
                if (!string.IsNullOrWhiteSpace(preparation.ExternalContext))
                {
                    List<ChatMessage> contexts = activeRequest.TransientContext?.ToList() ?? [];
                    contexts.Add(new ChatMessage("system", preparation.ExternalContext));
                    bool explicitlyAskedToRemember =
                        userText.Contains("记住", StringComparison.OrdinalIgnoreCase) ||
                        userText.Contains("记下来", StringComparison.OrdinalIgnoreCase) ||
                        userText.Contains("以后记得", StringComparison.OrdinalIgnoreCase);
                    activeRequest = activeRequest with
                    {
                        TransientContext = contexts,
                        AllowMemoryConsolidation = explicitlyAskedToRemember
                    };
                }
            }
            await RunOnUiAsync(() => _avatarCoordinator?.BeginTurn(activeTurnId));
            await _companionSession.SendAsync(
                activeRequest,
                token => RunOnUiAsync(() =>
                {
                    assistantMessage.Append(token);
                    CompanionMessageList.ScrollIntoView(assistantMessage);
                    UpdateSpeechBubble(assistantMessage.Content);
                }),
                status => RunOnUiAsync(() => SetCompanionStatus(status)),
                command => RunOnUiAsync(() => _avatarCoordinator?.Handle(command)),
                (turnId, segmentId) => RunOnUiAsync(() => _avatarCoordinator?.EndSpeech(turnId, segmentId)),
                PlayCompanionAudioAsync,
                _companionTurnCancellation.Token,
                activeTurnId,
                activeTurnStarted);
        }
        catch (OperationCanceledException)
        {
            SetCompanionStatus("已取消");
        }
        catch (Exception ex)
        {
            if (assistantMessage.Content.Length == 0)
                assistantMessage.Content = $"暂时没能回答：{ex.Message}";
            SetCompanionStatus("对话失败，请检查 .env 和服务状态");
            Debug.WriteLine(ex);
        }
        finally
        {
            CompanionInput.IsEnabled = true;
            CompanionSendButton.IsEnabled = _companionSession is not null;
            if (_drawerPage is DrawerPage.Chat)
                CompanionInput.Focus(FocusState.Programmatic);
            ScheduleSpeechBubbleDismiss();
            if (_userSettings.DebugMode)
                _ = RefreshRelationshipInspectorAsync();
        }
    }


    private async Task<TimeSpan> PlayCompanionAudioAsync(StreamingPcmBuffer audioBuffer, CancellationToken cancellationToken)
    {
        Task<TimeSpan>? playback = null;
        await RunOnUiAsync(() =>
        {
            if (live2dPanel.LApp.Live2dManager.GetModelNum() == 0)
                throw new InvalidOperationException("Live2D model is not loaded.");
            playback = live2dPanel.LApp.Live2dManager.GetModel(0).PlayStreamingVoiceAsync(audioBuffer, cancellationToken);
        });
        return await (playback ?? throw new InvalidOperationException("The Live2D audio player was not initialized."));
    }


    private Task RunOnUiAsync(Action action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                action();
                completion.SetResult(true);
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }))
        {
            completion.SetException(new InvalidOperationException("The Firefly Companion UI dispatcher is unavailable."));
        }
        return completion.Task;
    }

    private async Task StartPushToTalkAsync()
    {
        if (!_userSettings.EnableF2Voice)
        {
            SetCompanionStatus("F2 语音已在设置中关闭。");
            return;
        }
        if (_voiceInputController is null || _companionSession is null)
        {
            SetCompanionStatus("语音输入未启用，请检查 .env 中的 Whisper 配置。");
            return;
        }
        if (!CompanionInput.IsEnabled)
        {
            SetCompanionStatus("流萤正在回答，稍后再开始语音输入。");
            return;
        }

        try
        {
            if (await _voiceInputController.StartAsync(status => RunOnUiAsync(() => SetCompanionStatus(status))))
            {
                CompanionVoiceButton.Content = "正在录音…";
                ContextVoiceItem.Text = "🎙  结束并发送";
            }
        }
        catch (Exception ex)
        {
            SetCompanionStatus($"无法开始录音：{ex.Message}");
            Debug.WriteLine(ex);
        }
    }

    private async Task StopPushToTalkAsync()
    {
        if (_voiceInputController is null || !_voiceInputController.IsRecording)
            return;

        CompanionVoiceButton.Content = "按住 F2 说话";
        ContextVoiceItem.Text = "🎙  开始语音";
        try
        {
            await _voiceInputController.StopAndTranscribeAsync(
                (text, turnId, turnStarted) => SendCompanionMessageAsync(text, turnId, turnStarted),
                status => RunOnUiAsync(() => SetCompanionStatus(status)),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            SetCompanionStatus($"语音输入失败：{ex.Message}");
            Debug.WriteLine(ex);
        }
    }

    private async void CompanionVoiceButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        CompanionVoiceButton.CapturePointer(e.Pointer);
        await StartPushToTalkAsync();
    }

    private async void CompanionVoiceButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        CompanionVoiceButton.ReleasePointerCapture(e.Pointer);
        await StopPushToTalkAsync();
    }

    private async void CompanionVoiceButton_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        CompanionVoiceButton.ReleasePointerCapture(e.Pointer);
        await StopPushToTalkAsync();
    }


    private void SetCompanionStatus(string status)
    {
        CompanionStatusText.Text = status;
        FloatingStatusText.Text = status;

        bool ready = string.Equals(status, "就绪", StringComparison.Ordinal)
            || string.Equals(status, "已取消", StringComparison.Ordinal);
        if (ready)
        {
            FloatingInteractionStatus.Visibility = Visibility.Collapsed;
            FloatingStatusProgress.IsActive = false;
            return;
        }

        FloatingInteractionStatus.Visibility = Visibility.Visible;
        bool isError = status.Contains("暂不可用", StringComparison.Ordinal)
            || status.Contains("失败", StringComparison.Ordinal)
            || status.Contains("无法", StringComparison.Ordinal)
            || status.Contains("未启用", StringComparison.Ordinal)
            || status.Contains("太短", StringComparison.Ordinal)
            || status.Contains("关闭", StringComparison.Ordinal);
        bool listening = status.Contains("听", StringComparison.Ordinal)
            || status.Contains("录音", StringComparison.Ordinal);
        bool speaking = status.Contains("正在说话", StringComparison.Ordinal);
        bool processing = !isError
            && (status.Contains("识别", StringComparison.Ordinal)
                || status.Contains("理解", StringComparison.Ordinal)
                || status.Contains("观察", StringComparison.Ordinal)
                || status.Contains("思考", StringComparison.Ordinal)
                || status.Contains("生成语音", StringComparison.Ordinal));

        FloatingStatusIcon.Visibility = processing ? Visibility.Collapsed : Visibility.Visible;
        FloatingStatusProgress.Visibility = processing ? Visibility.Visible : Visibility.Collapsed;
        FloatingStatusProgress.IsActive = processing;
        FloatingStatusIcon.Glyph = listening ? "\xE720" : speaking ? "\xE767" : "\xE946";
    }


    private void BeginSpeechBubble()
    {
        _speechBubbleCancellation?.Cancel();
        _speechBubbleCancellation?.Dispose();
        _speechBubbleCancellation = null;
        _speechBubblePreview = string.Empty;
        SetSpeechBubbleVisibility(false);
    }


    private void ShowObservationBubble()
    {
        if (!_userSettings.ShowSpeechBubble)
            return;
        _speechBubbleCancellation?.Cancel();
        _speechBubblePreview = "让我看看……";
        SetSpeechBubbleVisibility(true);
    }


    private void ShowToolActivityBubble(string? toolName)
    {
        string text = toolName switch
        {
            ToolNames.WebSearch => "我查一下最新信息……",
            ToolNames.Calendar => "我看看你的日程……",
            ToolNames.Weather => "我看看天气……",
            ToolNames.Time => "我确认一下时间……",
            _ => "我查一下……"
        };
        SetCompanionStatus(text.TrimEnd('…'));
        if (!_userSettings.ShowSpeechBubble)
            return;
        _speechBubbleCancellation?.Cancel();
        _speechBubblePreview = text;
        SetSpeechBubbleVisibility(true);
    }


    private void UpdateSpeechBubble(string text)
    {
        if (!_userSettings.ShowSpeechBubble || string.IsNullOrWhiteSpace(text))
            return;

        _speechBubblePreview = CreateSpeechBubblePreview(text);
        SetSpeechBubbleVisibility(true);
    }


    private void ScheduleSpeechBubbleDismiss()
    {
        if (!_userSettings.ShowSpeechBubble || string.IsNullOrEmpty(_speechBubblePreview))
            return;

        _speechBubbleCancellation?.Cancel();
        _speechBubbleCancellation?.Dispose();
        _speechBubbleCancellation = new CancellationTokenSource();
        _ = FadeSpeechBubbleAsync(_speechBubbleCancellation.Token);
    }


    private void SpeechBubble_Tapped(object sender, TappedRoutedEventArgs e)
    {
        OpenDrawer(DrawerPage.Chat);
        e.Handled = true;
    }


    private async Task FadeSpeechBubbleAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_userSettings.BubbleDurationSeconds), cancellationToken);
            for (int step = 9; step >= 0; step--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double opacity = step / 10d;
                await RunOnUiAsync(() =>
                {
                    TopSpeechBubble.Opacity = opacity;
                    SideSpeechBubble.Opacity = opacity;
                });
                await Task.Delay(30, cancellationToken);
            }
            await RunOnUiAsync(() =>
            {
                _speechBubblePreview = string.Empty;
                SetSpeechBubbleVisibility(false);
            });
        }
        catch (OperationCanceledException)
        {
        }
    }


    private string CreateSpeechBubblePreview(string text)
    {
        string normalized = string.Join(
            " ",
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        int maxCharacters = _userSettings.BubbleMaxCharacters;
        if (normalized.Length <= maxCharacters)
            return normalized;

        string preview = normalized[..maxCharacters].TrimEnd();
        int lastSentenceEnd = preview.LastIndexOfAny(['。', '！', '？', '!', '?', '；', ';']);
        if (lastSentenceEnd >= maxCharacters / 2)
            preview = preview[..(lastSentenceEnd + 1)];

        return $"{preview}…";
    }


    private bool ShouldUseSideSpeechBubble() => _userSettings.BubblePosition switch
    {
        BubblePositions.Side => true,
        BubblePositions.Top => false,
        _ => _userSettings.Scale <= 0.75,
    };


    private void SetSpeechBubbleVisibility(bool visible)
    {
        bool useSide = visible && ShouldUseSideSpeechBubble();
        bool sideModeChanged = useSide != _isSideBubbleVisible;
        _isSideBubbleVisible = useSide;

        BubbleColumn.Width = new GridLength(useSide ? SideBubbleWidth : 0);
        TopSpeechBubbleText.MaxLines = _userSettings.BubbleMaxLines;
        SideSpeechBubbleText.MaxLines = _userSettings.BubbleMaxLines;

        TopSpeechBubbleText.Text = _speechBubblePreview;
        SideSpeechBubbleText.Text = _speechBubblePreview;
        TopSpeechBubble.Visibility = visible && !useSide ? Visibility.Visible : Visibility.Collapsed;
        SideSpeechBubble.Visibility = useSide ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            TopSpeechBubble.Opacity = useSide ? 0 : 1;
            SideSpeechBubble.Opacity = useSide ? 1 : 0;
        }
        else
        {
            TopSpeechBubble.Opacity = 0;
            SideSpeechBubble.Opacity = 0;
        }

        if (sideModeChanged)
            ResizePetWindowKeepingRightEdge();
    }


    private void PetSurface_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        PetQuickActions.Opacity = 1;
    }


    private void PetSurface_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        PetQuickActions.Opacity = 0;
    }


    private void DragSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_userSettings.WindowLocked
            || !e.GetCurrentPoint(DragSurface).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        _isDraggingPet = true;
        _petDragAnchor = e.GetCurrentPoint(RootGrid).Position;
        DragSurface.CapturePointer(e.Pointer);
    }


    private void DragSurface_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingPet || _userSettings.WindowLocked)
            return;

        Windows.Foundation.Point current = e.GetCurrentPoint(RootGrid).Position;
        int deltaX = (int)Math.Round(current.X - _petDragAnchor.X);
        int deltaY = (int)Math.Round(current.Y - _petDragAnchor.Y);
        PointInt32 position = AppWindow.Position;
        AppWindow.Move(new PointInt32(
            position.X + deltaX,
            position.Y + deltaY));
        e.Handled = true;
    }


    private void DragSurface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingPet)
            return;

        _isDraggingPet = false;
        DragSurface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }


    private void OpenDrawer(DrawerPage page)
    {
        bool wasClosed = _drawerPage is DrawerPage.None;
        _drawerPage = page;
        DrawerColumn.Width = new GridLength(DrawerWidth);
        DrawerHost.Visibility = Visibility.Visible;
        ChatDrawerView.Visibility = page is DrawerPage.Chat ? Visibility.Visible : Visibility.Collapsed;
        EventsDrawerView.Visibility = page is DrawerPage.Events ? Visibility.Visible : Visibility.Collapsed;
        SettingsDrawerView.Visibility = page is DrawerPage.Settings ? Visibility.Visible : Visibility.Collapsed;
        DrawerTitle.Text = page switch
        {
            DrawerPage.Chat => "和流萤对话",
            DrawerPage.Events => "事件记录",
            _ => "设置"
        };
        if (wasClosed)
            ResizePetWindowKeepingRightEdge();

        if (page is DrawerPage.Chat)
        {
            if (CompanionMessages.Count > 0)
                CompanionMessageList.ScrollIntoView(CompanionMessages[^1]);
            CompanionInput.Focus(FocusState.Programmatic);
        }
        else if (page is DrawerPage.Events)
        {
            _ = RefreshEventInboxAsync();
        }
    }


    private void CloseDrawer()
    {
        if (_drawerPage is DrawerPage.None)
            return;
        _drawerPage = DrawerPage.None;
        DrawerColumn.Width = new GridLength(0);
        DrawerHost.Visibility = Visibility.Collapsed;
        ResizePetWindowKeepingRightEdge();
    }


    private void QuickChat_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Chat);

    private async void QuickVoice_Click(object sender, RoutedEventArgs e) => await ToggleVoiceFromMenuAsync();

    private void QuickSettings_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Settings);

    private void CloseDrawer_Click(object sender, RoutedEventArgs e) => CloseDrawer();

    private void ContextChat_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Chat);

    private void ContextHistory_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Chat);

    private void ContextEvents_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Events);

    private void ContextSettings_Click(object sender, RoutedEventArgs e) => OpenDrawer(DrawerPage.Settings);

    private async void ContextVoice_Click(object sender, RoutedEventArgs e) => await ToggleVoiceFromMenuAsync();


    private async void VisionFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FileOpenPicker picker = new();
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".gif");
            InitializeWithWindow.Initialize(picker, WindowHandle);
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
                return;
            await using Stream stream = await file.OpenStreamForReadAsync();
            await AnalyzeVisionImageAsync(stream, VisionImageSource.File, file.Name);
        }
        catch (Exception ex)
        {
            ReportVisionFailure(ex);
        }
    }


    private async void VisionClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DataPackageView clipboard = Clipboard.GetContent();
            if (!clipboard.Contains(StandardDataFormats.Bitmap))
                throw new InvalidDataException("剪贴板中没有图片。");
            Windows.Storage.Streams.RandomAccessStreamReference? reference = await clipboard.GetBitmapAsync();
            if (reference is null)
                throw new InvalidDataException("无法读取剪贴板图片。");
            using Windows.Storage.Streams.IRandomAccessStreamWithContentType randomAccessStream =
                await reference.OpenReadAsync();
            using Stream stream = randomAccessStream.AsStreamForRead();
            await AnalyzeVisionImageAsync(stream, VisionImageSource.Clipboard, "剪贴板图片");
        }
        catch (Exception ex)
        {
            ReportVisionFailure(ex);
        }
    }


    private async void VisionScreen_Click(object sender, RoutedEventArgs e)
    {
        CapturedVisionImage? capture = null;
        try
        {
            DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            RectInt32 bounds = display.WorkArea;
            Hide();
            await Task.Delay(120);
            capture = VisionCaptureService.CaptureScreen(bounds);
        }
        catch (Exception ex)
        {
            ReportVisionFailure(ex);
        }
        finally
        {
            Show();
        }
        if (capture is not null)
        {
            using (capture.Stream)
                await AnalyzeVisionImageAsync(capture.Stream, VisionImageSource.Screen, capture.Label);
        }
    }


    private async void VisionWindow_Click(object sender, RoutedEventArgs e)
    {
        CapturedVisionImage? capture = null;
        try
        {
            Hide();
            await Task.Delay(120);
            capture = VisionCaptureService.CaptureWindowBehind(WindowHandle);
        }
        catch (Exception ex)
        {
            ReportVisionFailure(ex);
        }
        finally
        {
            Show();
        }
        if (capture is not null)
        {
            using (capture.Stream)
                await AnalyzeVisionImageAsync(capture.Stream, VisionImageSource.Window, capture.Label);
        }
    }


    private async Task AnalyzeVisionImageAsync(
        Stream imageStream,
        VisionImageSource source,
        string sourceLabel)
    {
        if (_visionCoordinator is null || _companionSession is null)
        {
            SetCompanionStatus("视觉输入未启用，请检查 .env 中的 Vision 配置。");
            return;
        }
        if (_isVisionBusy || !CompanionInput.IsEnabled)
        {
            SetCompanionStatus("流萤正在处理上一条消息，请稍后再给她看图片。");
            return;
        }

        _isVisionBusy = true;
        CompanionInput.IsEnabled = false;
        CompanionSendButton.IsEnabled = false;
        VisionContextMenu.IsEnabled = false;
        ShowObservationBubble();
        SetCompanionStatus("正在观察…");

        _companionTurnCancellation?.Cancel();
        _companionTurnCancellation?.Dispose();
        _companionTurnCancellation = new CancellationTokenSource();
        Guid turnId = Guid.CreateVersion7();
        long turnStarted = Stopwatch.GetTimestamp();
        bool replyStarted = false;

        try
        {
            IReadOnlyList<VisionContextMessage> context = CompanionMessages
                .TakeLast(6)
                .Select(message => new VisionContextMessage(message.RoleLabel, message.Content))
                .ToArray();
            VisionResult result = await _visionCoordinator.AnalyzeAsync(
                imageStream,
                source,
                context,
                turnId,
                turnStarted,
                _companionTurnCancellation.Token);

            CompanionTurnRequest request = new(
                "流萤，你看看这张图片，结合我们正在聊的内容，自然地告诉我你看到的重点。",
                [VisionContextComposer.BuildUntrustedContext(result)],
                PersistToLongTermMemory: false,
                RetainTransientContext: true);

            _isVisionBusy = false;
            CompanionInput.IsEnabled = true;
            CompanionSendButton.IsEnabled = true;
            VisionContextMenu.IsEnabled = true;
            replyStarted = true;
            await SendCompanionMessageAsync(
                request.UserText,
                turnId,
                turnStarted,
                request,
                $"[图片 · {sourceLabel}]");
        }
        catch (OperationCanceledException)
        {
            SetCompanionStatus("视觉分析已取消");
        }
        catch (Exception ex)
        {
            ReportVisionFailure(ex);
        }
        finally
        {
            _isVisionBusy = false;
            CompanionInput.IsEnabled = true;
            CompanionSendButton.IsEnabled = _companionSession is not null;
            VisionContextMenu.IsEnabled = _visionCoordinator is not null;
            if (!replyStarted)
                ScheduleSpeechBubbleDismiss();
        }
    }


    private void ReportVisionFailure(Exception exception)
    {
        SetCompanionStatus($"视觉分析失败：{exception.Message}");
        Debug.WriteLine(exception);
    }


    private async Task ToggleVoiceFromMenuAsync()
    {
        if (_voiceInputController?.IsRecording is true)
            await StopPushToTalkAsync();
        else
            await StartPushToTalkAsync();
    }


    private async void ContextMemory_Click(object sender, RoutedEventArgs e)
    {
        string path = _companionSettings?.LongTermMemoryDatabasePath
            ?? Path.Combine(Environment.CurrentDirectory, "data", "firefly-memory.sqlite3");
        string state = File.Exists(path) ? "长期记忆数据库已启用。" : "长期记忆数据库会在首次写入记忆时创建。";
        ContentDialog dialog = new()
        {
            XamlRoot = Content.XamlRoot,
            Title = "流萤的长期记忆",
            Content = $"{state}\n\n位置：{path}\n\n这里仅显示存储状态，普通模式不会暴露内部记忆调试数据。",
            CloseButtonText = "知道了"
        };
        await dialog.ShowAsync();
    }


    private void ContextAlwaysOnTop_Click(object sender, RoutedEventArgs e)
    {
        _userSettings.AlwaysOnTop = ContextAlwaysOnTopItem.IsChecked;
        AlwaysOnTopToggle.IsOn = _userSettings.AlwaysOnTop;
        ApplyWindowPresentation();
        ScheduleSettingsSave();
    }


    private void ContextWindowLock_Click(object sender, RoutedEventArgs e)
    {
        _userSettings.WindowLocked = ContextWindowLockItem.IsChecked;
        WindowLockToggle.IsOn = _userSettings.WindowLocked;
        ApplyWindowPresentation();
        ScheduleSettingsSave();
    }


    private void ContextScale_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item
            || !double.TryParse(item.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
        {
            return;
        }

        ApplyScale(scale);
    }


    private void ApplyScale(double scale)
    {
        _userSettings.Scale = Math.Clamp(scale, 0.35, 2.0);
        ScaleSlider.Value = _userSettings.Scale * 100;
        ScaleValueText.Text = $"{_userSettings.Scale:P0}";
        if (!string.IsNullOrEmpty(_speechBubblePreview))
            SetSpeechBubbleVisibility(true);
        else
            ResizePetWindowKeepingRightEdge();
        ScheduleSettingsSave();
    }


    private void ContextHide_Click(object sender, RoutedEventArgs e) => Hide();


    private void ContextExit_Click(object sender, RoutedEventArgs e)
    {
        App.Current.ExitApplication();
    }


    private void DeveloperRandomMotion_Click(object sender, RoutedEventArgs e) => StartRandomMotion();

    private void DeveloperHitArea_Click(object sender, RoutedEventArgs e) => ToggleHitArea();

    private void DeveloperNewWindow_Click(object sender, RoutedEventArgs e) => NewLive2dWindow();


    private void DeveloperLogs_Click(object sender, RoutedEventArgs e)
    {
        string logsPath = Path.Combine(Environment.CurrentDirectory, "logs");
        Directory.CreateDirectory(logsPath);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{logsPath}\"",
            UseShellExecute = true,
        });
    }


    private async void RefreshRelationship_Click(object sender, RoutedEventArgs e) =>
        await RefreshRelationshipInspectorAsync();


    private async Task RefreshRelationshipInspectorAsync()
    {
        if (_companionSession is null || !_userSettings.DebugMode)
            return;
        try
        {
            RelationshipState state = await _companionSession.GetRelationshipStateAsync(CancellationToken.None);
            RelationshipFamiliarityBar.Value = state.Familiarity;
            RelationshipTrustBar.Value = state.Trust;
            RelationshipComfortBar.Value = state.Comfort;
            RelationshipPlayfulnessBar.Value = state.Playfulness;
            RelationshipAttachmentBar.Value = state.Attachment;
            RelationshipFamiliarityText.Text = $"{state.Familiarity:P0}";
            RelationshipTrustText.Text = $"{state.Trust:P0}";
            RelationshipComfortText.Text = $"{state.Comfort:P0}";
            RelationshipPlayfulnessText.Text = $"{state.Playfulness:P0}";
            RelationshipAttachmentText.Text = $"{state.Attachment:P0}";
            RelationshipActivityText.Text =
                $"Interactions {state.InteractionCount} · Active days {state.ActiveDays}";
            RelationshipEventsText.Text = state.RecentEvents.Count == 0
                ? "暂无事件"
                : string.Join(
                    Environment.NewLine,
                    state.RecentEvents.Take(6).Select(item =>
                        $"• {item.Label}  {item.OccurredAt.ToLocalTime():MM-dd HH:mm}"));
        }
        catch (Exception ex)
        {
            RelationshipEventsText.Text = $"读取失败：{ex.Message}";
            Debug.WriteLine(ex);
        }
    }


    private void AlwaysOnTopToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.AlwaysOnTop = AlwaysOnTopToggle.IsOn;
        ApplyWindowPresentation();
        ScheduleSettingsSave();
    }


    private void WindowLockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.WindowLocked = WindowLockToggle.IsOn;
        ApplyWindowPresentation();
        ScheduleSettingsSave();
    }


    private void ScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        ApplyScale(e.NewValue / 100d);
    }


    private void OpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.Opacity = Math.Clamp(e.NewValue / 100d, 0, 1);
        live2dPanel.Opacity = _userSettings.Opacity;
        OpacityValueText.Text = $"{_userSettings.Opacity:P0}";
        ScheduleSettingsSave();
    }


    private void F2VoiceToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.EnableF2Voice = F2VoiceToggle.IsOn;
        CompanionVoiceButton.IsEnabled = _voiceInputController is not null && _userSettings.EnableF2Voice;
        ContextVoiceItem.IsEnabled = CompanionVoiceButton.IsEnabled;
        UpdateGlobalF2Hook();
        ScheduleSettingsSave();
    }


    private void SpeechBubbleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.ShowSpeechBubble = SpeechBubbleToggle.IsOn;
        if (!_userSettings.ShowSpeechBubble)
        {
            _speechBubbleCancellation?.Cancel();
            _speechBubblePreview = string.Empty;
            SetSpeechBubbleVisibility(false);
        }
        ScheduleSettingsSave();
    }


    private void ProactiveEventsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.EnableProactiveEvents = ProactiveEventsToggle.IsOn;
        if (_userSettings.EnableProactiveEvents && _isPetVisible)
            _eventEngine?.Resume();
        else
            _eventEngine?.Pause();
        RefreshEventDiagnostics();
        ScheduleSettingsSave();
    }


    private void SearchPermissionToggle_Toggled(object sender, RoutedEventArgs e) =>
        SetToolPermissionFromToggle(ToolNames.WebSearch, SearchPermissionToggle);

    private void CalendarPermissionToggle_Toggled(object sender, RoutedEventArgs e) =>
        SetToolPermissionFromToggle(ToolNames.Calendar, CalendarPermissionToggle);

    private void WeatherPermissionToggle_Toggled(object sender, RoutedEventArgs e) =>
        SetToolPermissionFromToggle(ToolNames.Weather, WeatherPermissionToggle);

    private void SetToolPermissionFromToggle(string toolName, ToggleSwitch toggle)
    {
        if (_updatingToolPermissionControls || !_uiSettingsReady || _toolCoordinator is null)
            return;
        _toolCoordinator.SetPermission(toolName, toggle.IsOn);
        RefreshToolInspector();
    }


    private async void DeveloperCheckEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_eventEngine is null)
            return;
        try
        {
            SetCompanionStatus("正在检查主动事件候选…");
            await _eventEngine.CheckAsync(true, CancellationToken.None);
            RefreshEventDiagnostics();
            SetCompanionStatus("主动事件检查完成");
        }
        catch (Exception ex)
        {
            EventDiagnosticsText.Text = $"检查失败：{ex.Message}";
            SetCompanionStatus("主动事件检查失败");
        }
    }


    private void BubbleDurationSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.BubbleDurationSeconds = (int)Math.Round(e.NewValue);
        BubbleDurationValueText.Text = $"{_userSettings.BubbleDurationSeconds} 秒";
        ScheduleSettingsSave();
    }


    private void BubbleMaxLinesSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.BubbleMaxLines = (int)Math.Round(e.NewValue);
        BubbleMaxLinesValueText.Text = $"{_userSettings.BubbleMaxLines} 行";
        if (!string.IsNullOrEmpty(_speechBubblePreview))
            SetSpeechBubbleVisibility(true);
        ScheduleSettingsSave();
    }


    private void BubblePositionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiSettingsReady
            || BubblePositionComboBox.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _userSettings.BubblePosition = BubblePositions.Normalize(item.Tag?.ToString());
        if (!string.IsNullOrEmpty(_speechBubblePreview))
            SetSpeechBubbleVisibility(true);
        ScheduleSettingsSave();
    }


    private void DebugModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsReady)
            return;
        _userSettings.DebugMode = DebugModeToggle.IsOn;
        ApplyDeveloperVisibility();
        ScheduleSettingsSave();
    }


    private void SaveSettingsImmediately()
    {
        _settingsSaveTimer?.Stop();
        _userSettings.PetWindowX = AppWindow.Position.X + GetSavedPetOffsetX();
        _userSettings.PetWindowY = AppWindow.Position.Y;
        UserSettingsStore.Save(_userSettings);
    }


    internal void PrepareForExit()
    {
        SaveSettingsImmediately();
        RemoveGlobalF2Hook();
        _companionTurnCancellation?.Cancel();
        if (_companionSession is not null)
            _companionSession.PersistentInteractionCompleted -= OnPersistentInteractionCompletedAsync;
        if (_toolCoordinator is not null)
            _toolCoordinator.InspectorChanged -= ToolCoordinator_InspectorChanged;
        if (_eventEngine is not null)
            _eventEngine.StateChanged -= EventEngine_StateChanged;
        _eventEngine?.Dispose();
        _eventStore?.Dispose();
        _toolCoordinator?.Dispose();
        _visionCoordinator?.Dispose();
    }


    private void UpdateGlobalF2Hook()
    {
        if (_userSettings.EnableF2Voice)
            InstallGlobalF2Hook();
        else
            RemoveGlobalF2Hook();
    }


    private void InstallGlobalF2Hook()
    {
        if (_keyboardHook != 0)
            return;

        _keyboardProc = GlobalKeyboardHookCallback;
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, 0, 0);
        if (_keyboardHook == 0)
        {
            _keyboardProc = null;
            Debug.WriteLine("Global F2 hook could not be installed; window-focused F2 remains available.");
        }
    }


    private void RemoveGlobalF2Hook()
    {
        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
        _keyboardProc = null;
        _globalF2Down = false;
    }


    private nint GlobalKeyboardHookCallback(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && Marshal.ReadInt32(lParam) == (int)Windows.System.VirtualKey.F2)
        {
            int message = unchecked((int)wParam);
            if ((message == WmKeyDown || message == WmSysKeyDown) && !_globalF2Down)
            {
                _globalF2Down = true;
                DispatcherQueue.TryEnqueue(() => _ = StartPushToTalkAsync());
            }
            else if ((message == WmKeyUp || message == WmSysKeyUp) && _globalF2Down)
            {
                _globalF2Down = false;
                DispatcherQueue.TryEnqueue(() => _ = StopPushToTalkAsync());
            }
        }

        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }


    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private delegate nint LowLevelKeyboardProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc callback, nint module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);




    #region Window Method


    private void InitializeMainWindow()
    {
        SystemBackdrop = new TransparentBackdrop();
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = false;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += PetAppWindow_Changed;
        Live2dWindows.CollectionChanged += Live2dWindows_CollectionChanged;
        Content.KeyDown += Content_KeyDown;
        Content.KeyUp += Content_KeyUp;
        ApplyWindowPresentation();
        ResizePetWindow();
        RestorePetWindowPosition();
        SetIcon();
    }


    public void CenterInScreen(int? width = null, int? height = null)
    {
        DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        double scale = UIScale;
        int w = (int)((width * scale) ?? AppWindow.Size.Width);
        int h = (int)((height * scale) ?? AppWindow.Size.Height);
        int x = display.WorkArea.X + (display.WorkArea.Width - w) / 2;
        int y = display.WorkArea.Y + (display.WorkArea.Height - h) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }


    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        SaveSettingsImmediately();
        Hide();
    }


    private void Content_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.F2)
        {
            e.Handled = true;
            if (_keyboardHook == 0)
                _ = StartPushToTalkAsync();
            return;
        }
        if (e.Key is Windows.System.VirtualKey.Escape)
        {
            if (_drawerPage is DrawerPage.None)
                Hide();
            else
                CloseDrawer();
        }
    }

    private void Content_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.F2)
            return;
        e.Handled = true;
        if (_keyboardHook == 0)
            _ = StopPushToTalkAsync();
    }


    private void SetIcon()
    {
        try
        {
            nint hInstance = Kernel32.GetModuleHandle(null).DangerousGetHandle();
            nint hIcon = User32.LoadIcon(hInstance, "#32512").DangerousGetHandle();
            AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(hIcon));
        }
        catch { }
    }


    public void Show()
    {
        _isPetVisible = true;
        live2dPanel.ResumeRender();
        AppWindow.Show(true);
        User32.SetForegroundWindow(WindowHandle);
        if (_userSettings.EnableProactiveEvents)
            _eventEngine?.Resume();
    }


    public void Hide()
    {
        _isPetVisible = false;
        _eventEngine?.Pause();
        live2dPanel.PauseRender();
        AppWindow.Hide();
    }


    private IntPtr WindowSubclassProc(HWND hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == (uint)User32.WindowMessage.WM_SYSCOMMAND)
        {
            if (wParam == 0xF030)
            {
                // SC_MAXIMIZE
                // 防止双击标题栏使窗口最大化，WinAppSDK 某个版本的 Bug
                return IntPtr.Zero;
            }
        }
        return ComCtl32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }


    private void ApplyWindowPresentation()
    {
        nint style = User32.GetWindowLongPtr(WindowHandle, User32.WindowLongFlags.GWL_STYLE);
        style &= ~(nint)User32.WindowStyles.WS_OVERLAPPEDWINDOW;
        User32.SetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_STYLE, style);
        User32.SetWindowPos(
            WindowHandle,
            _userSettings.AlwaysOnTop ? HWND.HWND_TOPMOST : HWND.HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            User32.SetWindowPosFlags.SWP_NOMOVE
                | User32.SetWindowPosFlags.SWP_NOSIZE
                | User32.SetWindowPosFlags.SWP_NOACTIVATE
                | User32.SetWindowPosFlags.SWP_FRAMECHANGED);

        ContextAlwaysOnTopItem.IsChecked = _userSettings.AlwaysOnTop;
        ContextWindowLockItem.IsChecked = _userSettings.WindowLocked;
        DragIndicator.Visibility = _userSettings.WindowLocked ? Visibility.Collapsed : Visibility.Visible;
        DragSurface.IsHitTestVisible = !_userSettings.WindowLocked;
        UpdateDragRegion();
    }


    private void ResizePetWindow()
    {
        double drawerWidth = _drawerPage is DrawerPage.None ? 0 : DrawerWidth;
        double bubbleWidth = _isSideBubbleVisible ? SideBubbleWidth : 0;
        int width = (int)Math.Round((PetBaseWidth * _userSettings.Scale + bubbleWidth + drawerWidth) * UIScale);
        int height = (int)Math.Round(PetBaseHeight * _userSettings.Scale * UIScale);
        AppWindow.ResizeClient(new SizeInt32(Math.Max(width, 1), Math.Max(height, 1)));
        UpdateDragRegion();
    }


    private void ResizePetWindowKeepingRightEdge()
    {
        int rightEdge = AppWindow.Position.X + AppWindow.Size.Width;
        int top = AppWindow.Position.Y;
        ResizePetWindow();
        AppWindow.Move(new PointInt32(rightEdge - AppWindow.Size.Width, top));
    }


    private int GetSavedPetOffsetX()
    {
        double transientWidth = (_isSideBubbleVisible ? SideBubbleWidth : 0)
            + (_drawerPage is DrawerPage.None ? 0 : DrawerWidth);
        return (int)Math.Round(transientWidth * UIScale);
    }


    private void RestorePetWindowPosition()
    {
        if (_userSettings.PetWindowX is int x && _userSettings.PetWindowY is int y)
        {
            AppWindow.Move(new PointInt32(x, y));
            return;
        }

        DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        int marginX = (int)(32 * UIScale);
        int marginY = (int)(20 * UIScale);
        int xDefault = display.WorkArea.X + display.WorkArea.Width - AppWindow.Size.Width - marginX;
        int yDefault = display.WorkArea.Y + display.WorkArea.Height - AppWindow.Size.Height - marginY;
        AppWindow.Move(new PointInt32(xDefault, yDefault));
    }


    private void UpdateDragRegion()
    {
        // Dragging is handled explicitly by DragSurface.
    }


    private void PetAppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange)
            UpdateDragRegion();

        if (!_uiSettingsReady || !args.DidPositionChange)
            return;

        _userSettings.PetWindowX = sender.Position.X + GetSavedPetOffsetX();
        _userSettings.PetWindowY = sender.Position.Y;
        ScheduleSettingsSave();
    }


    private void ScheduleSettingsSave()
    {
        if (!_uiSettingsReady)
            return;

        _settingsSaveTimer ??= DispatcherQueue.CreateTimer();
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Interval = TimeSpan.FromMilliseconds(350);
        _settingsSaveTimer.IsRepeating = false;
        _settingsSaveTimer.Tick -= SettingsSaveTimer_Tick;
        _settingsSaveTimer.Tick += SettingsSaveTimer_Tick;
        _settingsSaveTimer.Start();
    }


    private void SettingsSaveTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        UserSettingsStore.Save(_userSettings);
    }


    private void ApplyUserSettingsToControls()
    {
        AlwaysOnTopToggle.IsOn = _userSettings.AlwaysOnTop;
        WindowLockToggle.IsOn = _userSettings.WindowLocked;
        ScaleSlider.Value = _userSettings.Scale * 100;
        OpacitySlider.Value = _userSettings.Opacity * 100;
        F2VoiceToggle.IsOn = _userSettings.EnableF2Voice;
        SpeechBubbleToggle.IsOn = _userSettings.ShowSpeechBubble;
        ProactiveEventsToggle.IsOn = _userSettings.EnableProactiveEvents;
        BubbleDurationSlider.Value = _userSettings.BubbleDurationSeconds;
        BubbleMaxLinesSlider.Value = _userSettings.BubbleMaxLines;
        BubblePositionComboBox.SelectedIndex = _userSettings.BubblePosition switch
        {
            BubblePositions.Top => 1,
            BubblePositions.Side => 2,
            _ => 0,
        };
        DebugModeToggle.IsOn = _userSettings.DebugMode;
        ScaleValueText.Text = $"{_userSettings.Scale:P0}";
        OpacityValueText.Text = $"{_userSettings.Opacity:P0}";
        BubbleDurationValueText.Text = $"{_userSettings.BubbleDurationSeconds} 秒";
        BubbleMaxLinesValueText.Text = $"{_userSettings.BubbleMaxLines} 行";
        live2dPanel.Opacity = _userSettings.Opacity;
        ApplyDeveloperVisibility();
        RefreshEventDiagnostics();
    }


    private void ApplyDeveloperVisibility()
    {
        Visibility visibility = _userSettings.DebugMode ? Visibility.Visible : Visibility.Collapsed;
        DeveloperContextMenu.Visibility = visibility;
        DeveloperSettingsPanel.Visibility = visibility;
        if (_userSettings.DebugMode)
            _ = RefreshRelationshipInspectorAsync();
    }


    #endregion



    private async void Grid_Loaded(object sender, RoutedEventArgs e)
    {
        await Task.Delay(100);
        CreateCheckUpdateTimer();
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "model", "FileReferences_Moc_0.model3.json");
            if (File.Exists(file) && live2dPanel.LApp.Live2dManager.GetModelNum() == 0)
            {
                live2dPanel.LoadModel(Path.Combine(AppContext.BaseDirectory, "model"), "FileReferences_Moc_0");
            }
            live2dPanel.Opacity = _userSettings.Opacity;
            UpdateDragRegion();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }



    #region Live2d Control


    private const string PauseIcon = "\xE769";

    private const string PlayIcon = "\xE768";


    [RelayCommand]
    private void PlayPause()
    {
        try
        {
            if (live2dPanel.LApp.Live2dManager.GetModelNum() > 0)
            {
                live2dPanel.RemoveAllModels();
                FontIcon_PlayPause.Glyph = PlayIcon;
            }
            else
            {
                live2dPanel.LoadModel(Path.Combine(AppContext.BaseDirectory, "model"), "FileReferences_Moc_0");
                FontIcon_PlayPause.Glyph = PauseIcon;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }


    [RelayCommand]
    private void StartRandomMotion()
    {
        try
        {
            if (live2dPanel.LApp.Live2dManager.GetModelNum() > 0)
            {
                live2dPanel.LApp.Live2dManager.GetModel(0).StartMotion("表情组", Random.Shared.Next(3, 11));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }


    private bool _showHitArea;
    private DispatcherTimer? _hitAreaTimer;

    [RelayCommand]
    private void ToggleHitArea()
    {
        if (_hitAreaTimer is null)
        {
            _hitAreaTimer = new DispatcherTimer();
            _hitAreaTimer.Interval = TimeSpan.FromMilliseconds(16);
            _hitAreaTimer.Tick += UpdateHitAreas;
        }
        _showHitArea = !_showHitArea;
        if (_showHitArea)
        {
            _hitAreaTimer.Start();
        }
        else
        {
            _hitAreaTimer?.Stop();
            HitAreaCanvas.Children.Clear();
        }
    }

    private void UpdateHitAreas(object? sender, object e)
    {
        try
        {
            HitAreaCanvas.Children.Clear();
            if (!_showHitArea || live2dPanel.LApp.Live2dManager.GetModelNum() == 0) return;

            var model = live2dPanel.LApp.Live2dManager.GetModel(0);
            var hitAreas = model.GetHitAreaModelBounds();
            var modelMatrix = model.ModelMatrix;
            var projView = live2dPanel.LApp.Live2dManager.ProjectionViewMatrix;
            double panelWidth = live2dPanel.ActualWidth;
            double panelHeight = live2dPanel.ActualHeight;

            foreach (var (name, modelLeft, modelRight, modelTop, modelBottom) in hitAreas)
            {
                // Model坐标 → ModelMatrix → 投影坐标 → ProjectionViewMatrix → NDC → 屏幕
                float ndcLeft = projView.TransformX(modelMatrix.TransformX(modelLeft));
                float ndcRight = projView.TransformX(modelMatrix.TransformX(modelRight));
                float ndcTop = projView.TransformY(modelMatrix.TransformY(modelTop));
                float ndcBottom = projView.TransformY(modelMatrix.TransformY(modelBottom));

                float screenLeft = (ndcLeft + 1) * (float)panelWidth / 2;
                float screenRight = (ndcRight + 1) * (float)panelWidth / 2;
                float screenTop = (1 - ndcTop) * (float)panelHeight / 2;
                float screenBottom = (1 - ndcBottom) * (float)panelHeight / 2;

                var rect = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Width = Math.Abs(screenRight - screenLeft),
                    Height = Math.Abs(screenBottom - screenTop),
                    Stroke = new SolidColorBrush(Colors.Red),
                    StrokeThickness = 2,
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(rect, Math.Min(screenLeft, screenRight));
                Canvas.SetTop(rect, Math.Min(screenTop, screenBottom));
                HitAreaCanvas.Children.Add(rect);

                var label = new TextBlock
                {
                    Text = name,
                    Foreground = new SolidColorBrush(Colors.Red),
                    FontSize = 12,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(label, Math.Min(screenLeft, screenRight));
                Canvas.SetTop(label, Math.Min(screenTop, screenBottom) - 16);
                HitAreaCanvas.Children.Add(label);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }


    #endregion




    #region Live2d Windows



    public ObservableCollection<Live2DWindowInfo> Live2dWindows { get; set => SetProperty(ref field, value); } = [];


    private int windowNameIndex;


    [RelayCommand]
    private void NewLive2dWindow()
    {
        try
        {
            var window = new Live2dWindow();
            string id = Guid.NewGuid().ToString();
            var info = new Live2DWindowInfo(id, (++windowNameIndex).ToString(), window);
            info.Closed += Live2DWindowInfo_Closed;
            Live2dWindows.Add(info);
            window.Activate();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }


    internal void RestoreLive2dWindow(Live2dWindowState state)
    {
        try
        {
            var window = new Live2dWindow();
            windowNameIndex++;
            window.AppWindow.MoveAndResize(new RectInt32(state.X, state.Y, state.Width, state.Height));
            if (state.Borderless)
            {
                window.ApplyBorderless(true);
            }
            if (state.Flipped)
            {
                window.FlipView();
            }
            if (state.Opacity < 1.0)
            {
                window.PanelOpacity = state.Opacity;
            }
            var info = new Live2DWindowInfo(state.Id, windowNameIndex.ToString(), window);
            info.Closed += Live2DWindowInfo_Closed;
            Live2dWindows.Add(info);
            window.Activate();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }


    private void Live2DWindowInfo_Closed(object? sender, object e)
    {
        if (sender is Live2DWindowInfo info)
        {
            info.Closed -= Live2DWindowInfo_Closed;
            Live2dWindowState.DeleteById(info.Id);
            Live2dWindows.Remove(info);
        }
    }


    private void Live2dWindows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Live2dWindowState.SaveAll(Live2dWindows);
    }



    private void TeachingTip_NewLive2dWindow_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        AppSetting.Live2dWindowTeachingTipDismissed = true;
    }


    #endregion




    #region Release



    private Timer _checkUpdateTimer;


    private ReleaseInfo? _newRelease;


    public bool HasNewRelease { get; set => SetProperty(ref field, value); }



    private void CreateCheckUpdateTimer()
    {
#if !DEBUG
        _ = CheckUpdateAsync();
        _checkUpdateTimer = new Timer(TimeSpan.FromMinutes(60).TotalMilliseconds);
        _checkUpdateTimer.Elapsed += (_, _) => _ = CheckUpdateAsync();
        _checkUpdateTimer.Start();
#endif
    }



    private async Task CheckUpdateAsync()
    {
        try
        {
            var newInfo = await ReleaseInfo.GetLatestAsync();
            if (newInfo is not null)
            {
                Version oldVersion = ReleaseInfo.ToComparableVersion(AppVersion);
                Version newVersion = ReleaseInfo.ToComparableVersion(newInfo.Version);
                if (newVersion > oldVersion)
                {
                    _newRelease = newInfo;
                    DispatcherQueue.TryEnqueue(() => HasNewRelease = true);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }



    #endregion





    [RelayCommand]
    private async Task ShowInfoAsync()
    {
        await new InfoDialog() { XamlRoot = Content.XamlRoot, NewRelease = _newRelease }.ShowAsync();
    }

}
