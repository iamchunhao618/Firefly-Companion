using Firefly.Companion.Events;
using Firefly.Companion.Characters;
using Firefly.Companion.Memory;
using Firefly.Companion.Memory.V4;
using Firefly.Companion.Proactive;
using Firefly.Companion.Relationship;
using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Firefly.RelationshipLab;

public partial class MainWindow : Window
{
    private readonly string _projectRoot;
    private readonly LabSettingsStore _settingsStore;
    private RelationshipStore? _relationshipStore;
    private EventStore? _eventStore;
    private RelationshipState? _state;
    private CompanionEventRecord? _selectedEvent;
    private bool _updatingCharacterSelection;
    private bool _updatingGameFrequencyControls;
    private bool _updatingYouTubeFrequencyControls;
    private CharacterProfile? _characterProfile;

    public MainWindow()
    {
        InitializeComponent();
        _projectRoot = LocateProjectRoot();
        _settingsStore = new LabSettingsStore(_projectRoot);
        InitializeCharacterSelector();
        InitializeEventPresets();
        string? databaseArgument = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(databaseArgument))
            DatabasePathBox.Text = Path.GetFullPath(databaseArgument);
        SimCategoryBox.ItemsSource = Enum.GetValues<ActivityCategory>().Where(item => item != ActivityCategory.Companion).ToArray();
        SimCategoryBox.SelectedItem = ActivityCategory.Coding;
        ApplyEventPolicy(_settingsStore.LoadProactiveSettings());
        ApplyGameCommentarySettings(_settingsStore.LoadGameCommentarySettings());
        ApplyYouTubeCommentarySettings(_settingsStore.LoadYouTubeCommentarySettings());
        Loaded += async (_, _) => await LoadDatabaseAsync();
    }

    private string ActiveCharacterName => _characterProfile?.DisplayName ?? "当前角色";

    private void InitializeEventPresets()
    {
        EventPresetBox.ItemsSource = EventPresetLibrary.All;
        EventPresetBox.DisplayMemberPath = nameof(EventPresetDefinition.DisplayName);
        EventPresetTimingBox.ItemsSource = new EventTimingOption[]
        {
            new("now", "尽快（下一次检查）"),
            new("hour", "1 小时后"),
            new("evening", "今晚 20:00"),
            new("tomorrow", "明早 09:00")
        };
        EventPresetTimingBox.DisplayMemberPath = nameof(EventTimingOption.DisplayName);
        EventPresetBox.SelectedIndex = 0;
        EventPresetTimingBox.SelectedIndex = 0;
        UpdateEventPresetDescription();
    }

    private void EventPreset_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateEventPresetDescription();

    private void UpdateEventPresetDescription()
    {
        EventPresetDescriptionText.Text = EventPresetBox.SelectedItem is EventPresetDefinition preset
            ? preset.Description
            : "请选择一种互动意图。";
    }

    private async void QueuePresetEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_eventStore is null)
        {
            StatusText.Text = "请先连接数据库。";
            return;
        }
        if (EventPresetBox.SelectedItem is not EventPresetDefinition preset ||
            EventPresetTimingBox.SelectedItem is not EventTimingOption timing)
        {
            StatusText.Text = "请选择预设和发送时间。";
            return;
        }

        try
        {
            DateTimeOffset scheduledFor = ResolvePresetSchedule(timing.Key);
            EventCandidate candidate = EventPresetLibrary.CreateCandidate(
                preset,
                scheduledFor,
                DateTimeOffset.UtcNow);
            CompanionEventRecord? record = await _eventStore.TryCreateAsync(candidate, CancellationToken.None);
            if (record is null)
            {
                StatusText.Text = "相同预设已安排在这一分钟，无需重复加入。";
                return;
            }

            await RefreshEventHistoryAsync(record.Id);
            StatusText.Text =
                $"已安排“{preset.Title}” · {scheduledFor.ToLocalTime():MM-dd HH:mm}。" +
                "主程序会在下一次事件检查时应用静默时间、频率和忙碌状态规则。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安排预设事件失败：{ex.Message}";
        }
    }

    private static DateTimeOffset ResolvePresetSchedule(string timingKey)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        if (timingKey == "now")
            return now;
        if (timingKey == "hour")
            return now.AddHours(1);

        DateTime localDateTime = timingKey == "evening"
            ? DateTime.Today.AddHours(20)
            : DateTime.Today.AddDays(1).AddHours(9);
        if (timingKey == "evening" && localDateTime <= DateTime.Now)
            localDateTime = localDateTime.AddDays(1);
        return new DateTimeOffset(localDateTime, TimeZoneInfo.Local.GetUtcOffset(localDateTime));
    }

    private void InitializeCharacterSelector()
    {
        IReadOnlyList<CharacterProfile> profiles = CharacterProfileRegistry.ListAvailable(_projectRoot);
        CharacterBox.ItemsSource = profiles
            .Select(profile => new CharacterOption(profile))
            .ToArray();
        CharacterBox.DisplayMemberPath = nameof(CharacterOption.DisplayName);

        string activeId = _settingsStore.ActiveCharacterId;
        CharacterOption? selected = CharacterBox.Items.OfType<CharacterOption>()
            .FirstOrDefault(option => string.Equals(option.Id, activeId, StringComparison.OrdinalIgnoreCase))
            ?? CharacterBox.Items.OfType<CharacterOption>().FirstOrDefault();
        _updatingCharacterSelection = true;
        try
        {
            CharacterBox.SelectedItem = selected;
            if (selected is not null)
                ApplyCharacterContext(selected.Profile);
        }
        finally
        {
            _updatingCharacterSelection = false;
        }
    }

    private async void Character_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCharacterSelection || CharacterBox.SelectedItem is not CharacterOption selected)
            return;
        ApplyCharacterContext(selected.Profile);
        await LoadDatabaseAsync();
    }

    private void ApplyCharacterContext(CharacterProfile profile)
    {
        _characterProfile = profile;
        DatabasePathBox.Text = profile.MemoryDatabasePath;
        Title = $"{profile.DisplayName} · Memory, Affect & Event Lab";
        LabTitleText.Text = $"{profile.DisplayName} · Memory, Affect & Event Lab";
        LabDescriptionText.Text = $"管理 {profile.DisplayName} 使用的 Relationship、长期记忆与主动事件设置。切换这里只改变管理对象，不会切换桌宠。";
        CharacterDataNotice.Text = "同一数据库会共享记忆与情感状态。";
        EventPolicyHintText.Text = $"保存后会写入主程序的用户设置；{profile.DisplayName} 下次启动时生效。更细的参数（各等级的间隔与上限、程序分类、意图冷却）在 config/proactive.json。";
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择 Firefly SQLite 数据库",
            Filter = "SQLite database (*.sqlite3;*.db)|*.sqlite3;*.db|All files (*.*)|*.*",
            CheckFileExists = false,
            FileName = Path.GetFileName(DatabasePathBox.Text),
            InitialDirectory = Directory.Exists(Path.GetDirectoryName(DatabasePathBox.Text))
                ? Path.GetDirectoryName(DatabasePathBox.Text)
                : null
        };
        if (dialog.ShowDialog(this) != true)
            return;
        DatabasePathBox.Text = dialog.FileName;
        await LoadDatabaseAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadDatabaseAsync();

    private async Task LoadDatabaseAsync()
    {
        try
        {
            SetBusy($"正在读取 {ActiveCharacterName} 的记忆、情感与事件数据…");
            string path = Path.GetFullPath(DatabasePathBox.Text.Trim());
            RelationshipStore relationshipCandidate = new(path);
            EventStore eventCandidate = new(path);
            RelationshipState state = await relationshipCandidate.GetAsync(CancellationToken.None);
            await eventCandidate.GetRecentAsync(1, CancellationToken.None);

            _relationshipStore?.Dispose();
            _eventStore?.Dispose();
            _relationshipStore = relationshipCandidate;
            _eventStore = eventCandidate;
            _state = state;
            DatabasePathBox.Text = path;
            await RefreshEventHistoryAsync();
            await RefreshProactiveStateAsync();
            await AttachV4Async(path);
            StatusText.Text = $"已连接 {ActiveCharacterName} · {path}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"连接失败：{ex.Message}";
        }
    }

    private async void EvaluateEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_eventStore is null)
        {
            StatusText.Text = "请先连接数据库。";
            return;
        }
        try
        {
            SetBusy("正在用主程序的真实规则模拟此刻…");
            ProactiveSettings settings = BuildEventLabSettings().ToEngineSettings();
            ProactiveConfig config = ProactiveConfig.Load(_projectRoot);
            ProactiveState state = await LoadProactiveStateAsync();
            DateTimeOffset localNow = DateTimeOffset.Now;
            if (!string.IsNullOrWhiteSpace(SimTimeBox.Text))
            {
                if (!TimeOnly.TryParse(SimTimeBox.Text, out TimeOnly simulated))
                    throw new InvalidOperationException("本地时间必须使用 HH:mm 格式。");
                localNow = new DateTimeOffset(localNow.Date + simulated.ToTimeSpan(), localNow.Offset);
            }
            DateTimeOffset now = localNow.ToUniversalTime();
            ActivityCategory category = SimCategoryBox.SelectedItem is ActivityCategory chosen ? chosen : ActivityCategory.Unknown;
            TimeSpan idle = TimeSpan.FromMinutes(ParseNonNegativeDouble(SimIdleBox.Text, "空闲"));
            double returned = ParseNonNegativeDouble(SimReturnedBox.Text, "离开时长");
            bool away = idle >= TimeSpan.FromMinutes(config.AwayMinutes);
            ActivityState activity = new(
                idle,
                away,
                returned > 0 && !away ? TimeSpan.FromMinutes(returned) : null,
                away ? TimeSpan.Zero : TimeSpan.FromMinutes(ParseNonNegativeDouble(SimStreakBox.Text, "连续时长")),
                new ForegroundInfo(category.ToString().ToLowerInvariant(), "", SimFullscreenCheckBox.IsChecked == true, category),
                null,
                TimeSpan.FromMinutes(3));
            DateTimeOffset? lastTurn = string.IsNullOrWhiteSpace(SimLastTurnBox.Text)
                ? null
                : now - TimeSpan.FromMinutes(ParseNonNegativeDouble(SimLastTurnBox.Text, "距上次聊天"));
            RelationshipState? relationship = _relationshipStore is null ? null : await _relationshipStore.GetAsync(CancellationToken.None);
            List<MemoryHook> hooks = [];
            if (_memoryGraph is not null)
            {
                foreach (string kind in new[] { MemoryNodeKinds.Event, MemoryNodeKinds.Plan })
                    foreach (MemoryNode node in await _memoryGraph.ListAsync(kind, null, null, false, 60, CancellationToken.None))
                        if (now - node.IngestedAt <= TimeSpan.FromDays(21) && node.Importance >= 0.4)
                            hooks.Add(new MemoryHook(node.Id, node.Kind, node.Content, node.IngestedAt, node.Importance));
            }
            IReadOnlyList<CompanionEventRecord> presets = await _eventStore.GetDuePendingAsync(now, 5, CancellationToken.None);
            List<Firefly.Companion.LLM.ChatMessage> history = lastTurn is null
                ? []
                : [new("user", "（模拟的上一句）"), new("assistant", "（模拟回复）"), new("user", "（模拟的上一句）")];
            ProactiveContext context = new(
                now, localNow, activity,
                PetVisibleCheckBox.IsChecked == true,
                SessionBusyCheckBox.IsChecked == true,
                "none",
                lastTurn,
                lastTurn,
                history,
                "日常",
                AffectBaseline.Mood,
                relationship?.LastInteractionAt,
                hooks,
                presets);
            IReadOnlyList<InitiativeCandidate> candidates = IntentGenerators.Generate(context, state, settings, config);
            ProactiveDecision decision = ProactivePolicy.Decide(context, state, settings, config, candidates);
            List<string> lines =
            [
                decision.Allowed && decision.Candidate is InitiativeCandidate picked
                    ? $"✅ 会开口 · {InitiativeIntents.Label(picked.Intent)}（{picked.Score:F2}）\n{decision.Reason}\n给角色的旁白：{picked.Direction}"
                    : $"⛔ 不会开口\n{decision.Reason}",
            ];
            lines.AddRange(candidates.Select(candidate =>
                $"候选 · {InitiativeIntents.Label(candidate.Intent)} {candidate.Score:F2} · {candidate.Reason}\n{candidate.Direction}"));
            if (candidates.Count == 0)
                lines.Add("没有任何候选：试试改变时间、空闲时长、正在用的程序或距上次聊天的时间。");
            EventCandidateDiagnosticsList.ItemsSource = lines;
            StatusText.Text = $"模拟完成：{candidates.Count} 个候选。没有调用 LLM，也没有写入事件。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"模拟失败：{ex.Message}";
        }
    }

    private async Task<ProactiveState> LoadProactiveStateAsync()
    {
        if (_eventStore is null)
            return new ProactiveState();
        string? json = await _eventStore.GetStateAsync("engine", CancellationToken.None);
        try
        {
            return json is null ? new ProactiveState() : System.Text.Json.JsonSerializer.Deserialize<ProactiveState>(json) ?? new ProactiveState();
        }
        catch (System.Text.Json.JsonException)
        {
            return new ProactiveState();
        }
    }

    private async Task RefreshProactiveStateAsync()
    {
        ProactiveState state = await LoadProactiveStateAsync();
        string today = DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ProactiveConfig config = ProactiveConfig.Load(_projectRoot);
        double backoff = state.BackoffMultiplier(config.IgnoreBackoffFactor, config.IgnoreBackoffMax);
        ProactiveStateText.Text =
            $"今天主动开口 {(state.DayKey == today ? state.CountToday : 0)} 次 · 累计被回应 {state.Engaged} 次、被忽略 {state.Ignored} 次 · " +
            $"连续被忽略 {state.ConsecutiveIgnored} 次（间隔 ×{backoff:0.0}）" +
            (state.SnoozedUntil is DateTimeOffset snoozed && snoozed > DateTimeOffset.UtcNow ? $" · 暂停到 {snoozed.ToLocalTime():HH:mm}" : string.Empty) +
            (state.LastInitiativeAt is DateTimeOffset last ? $" · 上次主动 {last.ToLocalTime():MM-dd HH:mm}" : string.Empty) +
            (state.Thread is OpenThread thread ? $"\n等待回应：{InitiativeIntents.Label(thread.Intent)}「{IntentGenerators.Clip(thread.Content, 40)}」" : string.Empty);
    }

    private async void ResetProactiveState_Click(object sender, RoutedEventArgs e)
    {
        if (_eventStore is null)
            return;
        ProactiveState state = await LoadProactiveStateAsync();
        ProactiveState reset = state with { ConsecutiveIgnored = 0, SnoozedUntil = null, Thread = null, LastAttemptAt = null };
        await _eventStore.SetStateAsync("engine", System.Text.Json.JsonSerializer.Serialize(reset), CancellationToken.None);
        await RefreshProactiveStateAsync();
        StatusText.Text = "已清除退避、暂停与等待中的话题。桌宠正在运行时，重启后才会读到新状态。";
    }

    private async void CreateTestEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_eventStore is null)
            return;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            EventCandidate candidate = new(
                CompanionEventTypes.MemoryCallback,
                50,
                $"{ActiveCharacterName} Relationship Lab 手动创建的测试事件。",
                "{\"source\":\"relationship_lab\",\"note\":\"manual test event\"}",
                $"lab-test:{Guid.CreateVersion7():N}",
                now);
            CompanionEventRecord? record = await _eventStore.TryCreateAsync(candidate, CancellationToken.None);
            if (record is not null)
                await _eventStore.MarkAsync(record.Id, CompanionEventStatuses.Generated, $"{ActiveCharacterName} Relationship Lab 测试事件", null, CancellationToken.None);
            await RefreshEventHistoryAsync(record?.Id);
            StatusText.Text = $"已为 {ActiveCharacterName} 写入一个独立测试事件，不会占用真实候选的去重键。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"写入测试事件失败：{ex.Message}";
        }
    }

    private async Task RefreshEventHistoryAsync(string? selectId = null)
    {
        if (_eventStore is null)
            return;
        IReadOnlyList<CompanionEventRecord> records = await _eventStore.GetRecentAsync(200, CancellationToken.None);
        EventHistoryGrid.ItemsSource = records;
        CompanionEventRecord? selected = selectId is null ? null : records.FirstOrDefault(item => item.Id == selectId);
        EventHistoryGrid.SelectedItem = selected;
        if (selected is null)
        {
            _selectedEvent = null;
            SelectedEventSummaryText.Text = records.Count == 0 ? "尚无事件记录。" : "选择左侧事件查看详情。";
            SelectedEventPayloadBox.Text = string.Empty;
        }
    }

    private void EventHistoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedEvent = EventHistoryGrid.SelectedItem as CompanionEventRecord;
        if (_selectedEvent is null)
            return;
        SelectedEventSummaryText.Text =
            $"{_selectedEvent.TypeLabel} · {_selectedEvent.StatusLabel}\n" +
            $"创建：{_selectedEvent.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
            (_selectedEvent.ScheduledFor is DateTimeOffset scheduledFor
                ? $"计划：{scheduledFor.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n"
                : string.Empty) +
            $"原因：{_selectedEvent.TriggerReason}\n" +
            (string.IsNullOrWhiteSpace(_selectedEvent.RejectionReason)
                ? string.Empty
                : $"拒绝/忽略原因：{_selectedEvent.RejectionReason}");
        SelectedEventPayloadBox.Text = _selectedEvent.PayloadJson;
    }

    private async void MarkEventSent_Click(object sender, RoutedEventArgs e) =>
        await MarkSelectedEventAsync(CompanionEventStatuses.Sent, "Relationship Lab 手动标记为已发送");

    private async void MarkEventIgnored_Click(object sender, RoutedEventArgs e) =>
        await MarkSelectedEventAsync(CompanionEventStatuses.Ignored, "Relationship Lab 手动忽略");

    private async void MarkEventExpired_Click(object sender, RoutedEventArgs e) =>
        await MarkSelectedEventAsync(CompanionEventStatuses.Expired, "Relationship Lab 手动标记过期");

    private async Task MarkSelectedEventAsync(string status, string reason)
    {
        if (_eventStore is null || _selectedEvent is null)
            return;
        await _eventStore.MarkAsync(
            _selectedEvent.Id,
            status,
            status == CompanionEventStatuses.Sent ? _selectedEvent.DeliveredContent ?? "Relationship Lab 模拟发送" : null,
            status == CompanionEventStatuses.Sent ? null : reason,
            CancellationToken.None);
        string id = _selectedEvent.Id;
        await RefreshEventHistoryAsync(id);
        StatusText.Text = $"事件状态已更新为 {status}。";
    }

    private ProactiveLabSettings BuildEventLabSettings()
    {
        if (!TimeOnly.TryParse(QuietStartBox.Text, out TimeOnly quietStart) ||
            !TimeOnly.TryParse(QuietEndBox.Text, out TimeOnly quietEnd))
            throw new InvalidOperationException("静默时间必须使用 HH:mm 格式。");
        return new ProactiveLabSettings(
            EventEnabledCheckBox.IsChecked == true,
            Math.Clamp(ProactivityLevelBox.SelectedIndex + 1, 1, 4),
            ProactiveVoiceCheckBox.IsChecked == true,
            ProactiveAwarenessCheckBox.IsChecked == true,
            ProactiveTitlesCheckBox.IsChecked == true,
            quietStart,
            quietEnd);
    }

    private void ApplyEventPolicy(ProactiveLabSettings settings)
    {
        EventEnabledCheckBox.IsChecked = settings.Enabled;
        ProactivityLevelBox.SelectedIndex = Math.Clamp(settings.Level, 1, 4) - 1;
        ProactiveVoiceCheckBox.IsChecked = settings.Voice;
        ProactiveAwarenessCheckBox.IsChecked = settings.ActivityAwareness;
        ProactiveTitlesCheckBox.IsChecked = settings.ShareWindowTitles;
        QuietStartBox.Text = settings.QuietStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        QuietEndBox.Text = settings.QuietEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private void ReloadEventPolicy_Click(object sender, RoutedEventArgs e)
    {
        ApplyEventPolicy(_settingsStore.LoadProactiveSettings());
        StatusText.Text = "已重新读取主程序的主动互动设置。";
    }

    private void SaveEventPolicy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ProactiveLabSettings settings = BuildEventLabSettings();
            _settingsStore.SaveProactiveSettings(settings);
            ApplyEventPolicy(settings);
            StatusText.Text = "主动互动设置已保存；重新启动桌宠后生效。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存主动互动设置失败：{ex.Message}";
        }
    }

    private GameCommentaryLabSettings BuildGameCommentarySettings()
    {
        int targetSeconds = ParseNonNegativeInt(GameTargetIntervalBox.Text, "希望评论间隔");
        int minimumSeconds = ParseNonNegativeInt(GameMinimumIntervalBox.Text, "绝对最短间隔");
        int maximumPerTenMinutes = ParseNonNegativeInt(GameMaximumCommentsBox.Text, "10 分钟评论上限");
        double minimumScore = ParseNonNegativeDouble(GameMinimumScoreBox.Text, "最低值得说话分数");
        if (targetSeconds is < 10 or > 600)
            throw new InvalidOperationException("希望评论间隔必须在 10–600 秒之间。");
        if (minimumSeconds is < 5 || minimumSeconds > targetSeconds)
            throw new InvalidOperationException("绝对最短间隔必须在 5 秒到目标间隔之间。");
        if (maximumPerTenMinutes is < 1 or > 60)
            throw new InvalidOperationException("10 分钟评论上限必须在 1–60 之间。");
        if (minimumScore is < 0.20 or > 0.90)
            throw new InvalidOperationException("最低值得说话分数必须在 0.20–0.90 之间。");
        return new GameCommentaryLabSettings(
            GameCustomFrequencyCheckBox.IsChecked == true,
            targetSeconds,
            minimumSeconds,
            maximumPerTenMinutes,
            minimumScore,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            false,
            GameTalkDuringCutscenesCheckBox.IsChecked == true,
            ParseNonNegativeDouble(GameVisionIntervalBox.Text, "看画面间隔"),
            ParseNonNegativeInt(GameVisionConcurrencyBox.Text, "视觉并发")).Normalize();
    }

    private void ApplyGameCommentarySettings(GameCommentaryLabSettings settings)
    {
        GameCommentaryLabSettings normalized = settings.Normalize();
        _updatingGameFrequencyControls = true;
        try
        {
            GameCustomFrequencyCheckBox.IsChecked = normalized.CustomFrequencyEnabled;
            GameTargetIntervalBox.Text = normalized.TargetIntervalSeconds.ToString(CultureInfo.InvariantCulture);
            GameMinimumIntervalBox.Text = normalized.MinimumIntervalSeconds.ToString(CultureInfo.InvariantCulture);
            GameMaximumCommentsBox.Text = normalized.MaximumPerTenMinutes.ToString(CultureInfo.InvariantCulture);
            GameMinimumScoreBox.Text = normalized.MinimumScore.ToString("0.00", CultureInfo.InvariantCulture);
            GameExperimentalAlwaysRespondCheckBox.IsChecked = normalized.ExperimentalAlwaysRespond;
            GameTalkDuringCutscenesCheckBox.IsChecked = normalized.TalkDuringCutscenes;
            GameVisionIntervalBox.Text = normalized.VisionIntervalSeconds.ToString("0.#", CultureInfo.InvariantCulture);
            GameVisionConcurrencyBox.Text = normalized.VisionConcurrency.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingGameFrequencyControls = false;
        }
        UpdateGameFrequencySummary();
    }

    private void GameFrequencyThirtySeconds_Click(object sender, RoutedEventArgs e) =>
        ApplyGameCommentarySettings(new GameCommentaryLabSettings(
            true, 30, 20, 20, 0.42,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            false,
            GameTalkDuringCutscenesCheckBox.IsChecked == true,
            double.TryParse(GameVisionIntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double presetInterval) ? presetInterval : 0,
            int.TryParse(GameVisionConcurrencyBox.Text, out int presetConcurrency) ? presetConcurrency : 2));

    private void GameFrequencyBalanced_Click(object sender, RoutedEventArgs e) =>
        ApplyGameCommentarySettings(new GameCommentaryLabSettings(
            true, 60, 25, 10, 0.50,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            false,
            GameTalkDuringCutscenesCheckBox.IsChecked == true,
            double.TryParse(GameVisionIntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double presetInterval) ? presetInterval : 0,
            int.TryParse(GameVisionConcurrencyBox.Text, out int presetConcurrency) ? presetConcurrency : 2));

    private void GameFrequencyRelaxed_Click(object sender, RoutedEventArgs e) =>
        ApplyGameCommentarySettings(new GameCommentaryLabSettings(
            true, 120, 45, 5, 0.60,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            false,
            GameTalkDuringCutscenesCheckBox.IsChecked == true,
            double.TryParse(GameVisionIntervalBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double presetInterval) ? presetInterval : 0,
            int.TryParse(GameVisionConcurrencyBox.Text, out int presetConcurrency) ? presetConcurrency : 2));

    private void GameFrequencyControlChanged(object sender, RoutedEventArgs e)
    {
        if (!_updatingGameFrequencyControls)
            UpdateGameFrequencySummary();
    }

    private void UpdateGameFrequencySummary()
    {
        if (GameFrequencySummaryText is null)
            return;
        bool enabled = GameCustomFrequencyCheckBox?.IsChecked == true;
        bool targetValid = int.TryParse(GameTargetIntervalBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target);
        bool minimumValid = int.TryParse(GameMinimumIntervalBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minimum);
        bool maximumValid = int.TryParse(GameMaximumCommentsBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maximum);
        bool scoreValid = double.TryParse(GameMinimumScoreBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double score);
        if (!targetValid || !minimumValid || !maximumValid || !scoreValid)
        {
            GameFrequencySummaryText.Text = "请填写有效数字；保存时会检查安全范围。";
            return;
        }
        double theoretical = Math.Min(maximum, 600d / Math.Max(1, target));
        string experimental = (GameExperimentalAlwaysRespondCheckBox?.IsChecked == true ? " 实验：每次观察必回。" : string.Empty) +
                              (GameTalkDuringCutscenesCheckBox?.IsChecked == false ? " 剧情和对白期间保持安静。" : string.Empty);
        GameFrequencySummaryText.Text = enabled
            ? $"已启用：目标约 {target} 秒一次，普通评论至少间隔 {minimum} 秒，10 分钟上限 {maximum} 条，触发分数 ≥ {score:0.00}。按目标间隔估算，活跃且没有对白打断时约 {theoretical:0.#} 条 / 10 分钟。{experimental}"
            : $"当前未启用自定义频率；主程序仍使用桌宠菜单中的“安静 / 正常 / 话多”预设。{experimental}";
    }

    private void ReloadGameFrequency_Click(object sender, RoutedEventArgs e)
    {
        ApplyGameCommentarySettings(_settingsStore.LoadGameCommentarySettings());
        StatusText.Text = "已重新读取主程序的陪玩评论频率。";
    }

    private void SaveGameFrequency_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GameCommentaryLabSettings settings = BuildGameCommentarySettings();
            _settingsStore.SaveGameCommentarySettings(settings);
            ApplyGameCommentarySettings(settings);
            StatusText.Text = settings.CustomFrequencyEnabled
                ? $"陪玩频率已保存：目标约 {settings.TargetIntervalSeconds} 秒一次。请重启桌宠后开始新的陪玩 session。"
                : "自定义陪玩频率已关闭；请重启桌宠后使用安静 / 正常 / 话多预设。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存陪玩频率失败：{ex.Message}";
        }
    }

    private YouTubeCommentaryLabSettings BuildYouTubeCommentarySettings()
    {
        int targetSeconds = ParseNonNegativeInt(YouTubeTargetIntervalBox.Text, "YouTube 希望评论间隔");
        int minimumSeconds = ParseNonNegativeInt(YouTubeMinimumIntervalBox.Text, "YouTube 绝对最短间隔");
        int maximumPerTenMinutes = ParseNonNegativeInt(YouTubeMaximumCommentsBox.Text, "YouTube 10 分钟评论上限");
        double minimumScore = ParseNonNegativeDouble(YouTubeMinimumScoreBox.Text, "YouTube 最低值得说话分数");
        if (targetSeconds is < 10 or > 600)
            throw new InvalidOperationException("YouTube 希望评论间隔必须在 10–600 秒之间。");
        if (minimumSeconds is < 5 || minimumSeconds > targetSeconds)
            throw new InvalidOperationException("YouTube 绝对最短间隔必须在 5 秒到目标间隔之间。");
        if (maximumPerTenMinutes is < 1 or > 60)
            throw new InvalidOperationException("YouTube 10 分钟评论上限必须在 1–60 之间。");
        if (minimumScore is < 0.20 or > 0.90)
            throw new InvalidOperationException("YouTube 最低值得说话分数必须在 0.20–0.90 之间。");
        return new YouTubeCommentaryLabSettings(
            YouTubeUseGameSettingsCheckBox.IsChecked == true,
            GetSelectedValue(YouTubeCommentaryModeBox),
            YouTubeCustomFrequencyCheckBox.IsChecked == true,
            targetSeconds,
            minimumSeconds,
            maximumPerTenMinutes,
            minimumScore,
            YouTubeExperimentalAlwaysRespondCheckBox.IsChecked == true).Normalize();
    }

    private void ApplyYouTubeCommentarySettings(YouTubeCommentaryLabSettings settings)
    {
        YouTubeCommentaryLabSettings normalized = settings.Normalize();
        _updatingYouTubeFrequencyControls = true;
        try
        {
            YouTubeUseGameSettingsCheckBox.IsChecked = normalized.UseGameSettings;
            SelectComboByContent(YouTubeCommentaryModeBox, normalized.CommentaryMode);
            YouTubeCustomFrequencyCheckBox.IsChecked = normalized.CustomFrequencyEnabled;
            YouTubeTargetIntervalBox.Text = normalized.TargetIntervalSeconds.ToString(CultureInfo.InvariantCulture);
            YouTubeMinimumIntervalBox.Text = normalized.MinimumIntervalSeconds.ToString(CultureInfo.InvariantCulture);
            YouTubeMaximumCommentsBox.Text = normalized.MaximumPerTenMinutes.ToString(CultureInfo.InvariantCulture);
            YouTubeMinimumScoreBox.Text = normalized.MinimumScore.ToString("0.00", CultureInfo.InvariantCulture);
            YouTubeExperimentalAlwaysRespondCheckBox.IsChecked = normalized.ExperimentalAlwaysRespond;
        }
        finally
        {
            _updatingYouTubeFrequencyControls = false;
        }
        UpdateYouTubeFrequencySummary();
    }

    private void YouTubeFrequencyThirtySeconds_Click(object sender, RoutedEventArgs e) =>
        ApplyYouTubeCommentarySettings(new YouTubeCommentaryLabSettings(
            false, "Chatty", true, 30, 20, 20, 0.42,
            YouTubeExperimentalAlwaysRespondCheckBox.IsChecked == true));

    private void YouTubeFrequencyBalanced_Click(object sender, RoutedEventArgs e) =>
        ApplyYouTubeCommentarySettings(new YouTubeCommentaryLabSettings(
            false, "Normal", true, 60, 25, 10, 0.50,
            YouTubeExperimentalAlwaysRespondCheckBox.IsChecked == true));

    private void YouTubeFrequencyRelaxed_Click(object sender, RoutedEventArgs e) =>
        ApplyYouTubeCommentarySettings(new YouTubeCommentaryLabSettings(
            false, "Quiet", true, 120, 45, 5, 0.60,
            YouTubeExperimentalAlwaysRespondCheckBox.IsChecked == true));

    private void YouTubeFrequencyControlChanged(object sender, RoutedEventArgs e)
    {
        if (!_updatingYouTubeFrequencyControls)
            UpdateYouTubeFrequencySummary();
    }

    private void UpdateYouTubeFrequencySummary()
    {
        if (YouTubeFrequencySummaryText is null || YouTubeIndependentSettingsPanel is null)
            return;
        bool useGame = YouTubeUseGameSettingsCheckBox?.IsChecked == true;
        YouTubeIndependentSettingsPanel.IsEnabled = !useGame;
        YouTubeIndependentSettingsPanel.Opacity = useGame ? 0.55 : 1.0;
        if (useGame)
        {
            YouTubeFrequencySummaryText.Text = "当前跟随“游戏陪玩频率”，包括它的自定义间隔与 Experimental 开关。取消勾选后才能单独调整 YouTube。";
            return;
        }

        bool enabled = YouTubeCustomFrequencyCheckBox?.IsChecked == true;
        bool targetValid = int.TryParse(YouTubeTargetIntervalBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target);
        bool minimumValid = int.TryParse(YouTubeMinimumIntervalBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minimum);
        bool maximumValid = int.TryParse(YouTubeMaximumCommentsBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maximum);
        bool scoreValid = double.TryParse(YouTubeMinimumScoreBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double score);
        if (!targetValid || !minimumValid || !maximumValid || !scoreValid)
        {
            YouTubeFrequencySummaryText.Text = "请填写有效数字；保存时会检查安全范围。";
            return;
        }
        string mode = (YouTubeCommentaryModeBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "正常";
        string experimental = YouTubeExperimentalAlwaysRespondCheckBox?.IsChecked == true
            ? " Experimental 已开启：每个有效时间轴事件都会尝试回复，并跳过主题去重与普通频率策略。"
            : string.Empty;
        YouTubeFrequencySummaryText.Text = enabled
            ? $"YouTube 独立自定义频率：目标约 {target} 秒、最短 {minimum} 秒、10 分钟上限 {maximum} 条、触发分数 ≥ {score:0.00}。只有时间轴中存在候选事件才会说话。{experimental}"
            : $"YouTube 使用“{mode}”预设。{experimental}";
    }

    private void ReloadYouTubeFrequency_Click(object sender, RoutedEventArgs e)
    {
        ApplyYouTubeCommentarySettings(_settingsStore.LoadYouTubeCommentarySettings());
        StatusText.Text = "已重新读取主程序的 YouTube 陪看频率。";
    }

    private void SaveYouTubeFrequency_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            YouTubeCommentaryLabSettings settings = BuildYouTubeCommentarySettings();
            _settingsStore.SaveYouTubeCommentarySettings(settings);
            ApplyYouTubeCommentarySettings(settings);
            StatusText.Text = settings.UseGameSettings
                ? "YouTube 已设为跟随游戏陪玩频率。请重启桌宠后开始新的陪看 session。"
                : $"YouTube 独立频率已保存：{(settings.CustomFrequencyEnabled ? $"目标约 {settings.TargetIntervalSeconds} 秒" : settings.CommentaryMode)}。请重启桌宠后开始新的陪看 session。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存 YouTube 陪看频率失败：{ex.Message}";
        }
    }

    private static string GetSelectedValue(ComboBox box) =>
        (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;

    private static void SelectComboByContent(ComboBox box, string content)
    {
        foreach (ComboBoxItem item in box.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag?.ToString(), content, StringComparison.Ordinal))
                continue;
            box.SelectedItem = item;
            return;
        }
        if (box.Items.Count > 0)
            box.SelectedIndex = 0;
    }

    private void SetBusy(string text) => StatusText.Text = text;

    private static int ParseNonNegativeInt(string text, string name)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
            throw new InvalidOperationException($"{name} 必须是非负整数。" );
        return value;
    }

    private static double ParseNonNegativeDouble(string text, string name)
    {
        if (!TryParseDouble(text, out double value) || value < 0)
            throw new InvalidOperationException($"{name} 必须是非负数字。" );
        return value;
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);

    private static string LocateProjectRoot()
    {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            DirectoryInfo? directory = new(Path.GetFullPath(start));
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Firefly.slnx")) ||
                    Directory.Exists(Path.Combine(directory.FullName, "config", "characters")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }
        return Path.GetFullPath(Environment.CurrentDirectory);
    }

    private static string LocateProjectRoot(string databasePath)
    {
        DirectoryInfo? directory = new(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".env")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? Environment.CurrentDirectory;
    }

    protected override void OnClosed(EventArgs e)
    {
        _relationshipStore?.Dispose();
        _eventStore?.Dispose();
        base.OnClosed(e);
    }
}

internal sealed record CharacterOption(CharacterProfile Profile)
{
    public string Id => Profile.Id;
    public string DisplayName => $"{Profile.DisplayName} ({Profile.Id})";
}

internal sealed record EventTimingOption(string Key, string DisplayName);
