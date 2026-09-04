using Firefly.Companion.Events;
using Firefly.Companion.Characters;
using Firefly.Companion.Memory;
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
    private MemoryLabStore? _memoryStore;
    private EventStore? _eventStore;
    private RelationshipState? _state;
    private MemoryLabItem? _selectedMemory;
    private CompanionEventRecord? _selectedEvent;
    private bool _updatingControls;
    private bool _updatingMemoryEditor;
    private bool _preserveNoInteraction;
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
        ApplyEventPolicy(_settingsStore.LoadEventPolicy());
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
        Title = $"{profile.DisplayName} · Relationship, Memory & Event Lab";
        LabTitleText.Text = $"{profile.DisplayName} · Relationship, Memory & Event Lab";
        LabDescriptionText.Text = $"管理 {profile.DisplayName} 使用的 Relationship、长期记忆与主动事件设置。切换这里只改变管理对象，不会切换桌宠。";
        CurrentUnderstandingTitle.Text = $"{profile.DisplayName} 当前对你的认识";
        CurrentUnderstandingDescription.Text = "这些是当前有效、可能进入下一轮对话上下文的长期认识。";
        CharacterDataNotice.Text = "同一数据库会共享关系与记忆。";
        EventPolicyHintText.Text = $"保存后会写入主程序的用户设置；{profile.DisplayName} 下次启动时会使用这些主动事件规则。";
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
            SetBusy($"正在读取 {ActiveCharacterName} 的关系状态与长期记忆…");
            string path = Path.GetFullPath(DatabasePathBox.Text.Trim());
            RelationshipStore relationshipCandidate = new(path);
            MemoryLabStore memoryCandidate = new(path);
            EventStore eventCandidate = new(path);
            RelationshipState state = await relationshipCandidate.GetAsync(CancellationToken.None);
            await memoryCandidate.GetSummaryAsync(CancellationToken.None);
            await eventCandidate.GetRecentAsync(1, CancellationToken.None);

            _relationshipStore?.Dispose();
            _eventStore?.Dispose();
            _relationshipStore = relationshipCandidate;
            _memoryStore = memoryCandidate;
            _eventStore = eventCandidate;
            _state = state;
            DatabasePathBox.Text = path;
            ApplyState(state);
            await RefreshMemoryAsync();
            await RefreshEventHistoryAsync();
            StatusText.Text = $"已连接 {ActiveCharacterName} · {path}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"连接失败：{ex.Message}";
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_relationshipStore is null || _state is null)
        {
            StatusText.Text = "请先连接数据库。";
            return;
        }
        try
        {
            SetBusy("正在保存关系状态…");
            int interactionCount = ParseNonNegativeInt(InteractionCountBox.Text, "Interaction count");
            int activeDays = ParseNonNegativeInt(ActiveDaysBox.Text, "Active days");
            double daysSinceInteraction = ParseNonNegativeDouble(DaysSinceInteractionBox.Text, "离线天数");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset? lastInteraction = NeverInteractedCheckBox.IsChecked == true
                ? null
                : now - TimeSpan.FromDays(Math.Min(daysSinceInteraction, 36500));
            RelationshipState edited = (_state with
            {
                Familiarity = FamiliaritySlider.Value,
                Trust = TrustSlider.Value,
                Comfort = ComfortSlider.Value,
                Playfulness = PlayfulnessSlider.Value,
                Attachment = AttachmentSlider.Value,
                InteractionCount = interactionCount,
                ActiveDays = activeDays,
                LastInteractionAt = lastInteraction,
                LastDecayAt = lastInteraction ?? now,
                UpdatedAt = now
            }).Normalize();
            await _relationshipStore.SaveAsync(edited, CancellationToken.None);
            _state = await _relationshipStore.GetAsync(CancellationToken.None);
            ApplyState(_state);
            StatusText.Text = $"关系状态已保存 · {_state.UpdatedAt.ToLocalTime():HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存失败：{ex.Message}";
        }
    }

    private async void SearchMemory_Click(object sender, RoutedEventArgs e) => await RefreshMemoryAsync();

    private async void MemoryFilterChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            await RefreshMemoryAsync();
    }

    private async void ReorganizeMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryStore is null)
            return;
        try
        {
            SetBusy("正在无损整理记忆结构…");
            MemoryReorganizeReport report = await _memoryStore.ReorganizeAsync(CancellationToken.None);
            await RefreshMemoryAsync();
            StatusText.Text = $"整理完成：规范化 {report.KeysNormalized} 条键，修复 {report.ActiveConflictsResolved} 个当前版本冲突。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"整理失败：{ex.Message}";
        }
    }

    private async void SaveMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryStore is null)
        {
            StatusText.Text = "请先连接数据库。";
            return;
        }
        try
        {
            SetBusy("正在保存记忆…");
            MemoryLabEdit edit = BuildMemoryEdit();
            MemoryLabItem saved = await _memoryStore.SaveAsync(edit, _selectedMemory, CancellationToken.None);
            await RefreshMemoryAsync(saved.Id);
            StatusText.Text = saved.IsSemantic
                ? "认识已保存为当前有效版本，并保留旧版本作为来源历史。"
                : "长期事件已保存。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存记忆失败：{ex.Message}";
        }
    }

    private async void RestoreMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryStore is null || _selectedMemory is null || !_selectedMemory.IsSemantic || _selectedMemory.IsCurrent)
            return;
        try
        {
            SetBusy("正在恢复旧版本…");
            MemoryLabItem restored = await _memoryStore.RestoreAsync(_selectedMemory, CancellationToken.None);
            await RefreshMemoryAsync(restored.Id);
            StatusText.Text = "已恢复为当前有效版本；原当前版本已保留为历史。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"恢复失败：{ex.Message}";
        }
    }

    private async void DeleteMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryStore is null || _selectedMemory is null)
            return;
        string prompt = _selectedMemory.IsCurrent && _selectedMemory.IsSemantic
            ? $"这会删除当前有效版本。它不会自动恢复旧版本，{ActiveCharacterName} 将不再把这条认识用于对话。确定删除吗？"
            : "确定删除选中的记忆版本吗？此操作无法自动撤销。";
        if (MessageBox.Show(this, prompt, "删除记忆", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            SetBusy("正在删除记忆…");
            await _memoryStore.DeleteAsync(_selectedMemory, CancellationToken.None);
            await RefreshMemoryAsync();
            NewMemoryEditor();
            StatusText.Text = "记忆版本已删除。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"删除失败：{ex.Message}";
        }
    }

    private void NewMemory_Click(object sender, RoutedEventArgs e) => NewMemoryEditor();

    private void MemoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MemoryGrid.SelectedItem is MemoryLabItem item)
            ApplyMemory(item);
    }

    private void MemoryKindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingMemoryEditor || SemanticEditorPanel is null || EpisodicEditorPanel is null || ConfidenceSlider is null)
            return;
        SetMemoryKindVisibility(GetSelectedValue(MemoryKindBox) == "episodic");
    }

    private void MemoryMetric_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized)
            return;
        ConfidenceValueText.Text = ConfidenceSlider.Value.ToString("P0", CultureInfo.InvariantCulture);
        ImportanceValueText.Text = ImportanceSlider.Value.ToString("P0", CultureInfo.InvariantCulture);
    }

    private void DeveloperModeChanged(object sender, RoutedEventArgs e)
    {
        DeveloperPanel.Visibility = DeveloperModeCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (DeveloperModeCheckBox.IsChecked != true)
            RecallDiagnosticsList.ItemsSource = Array.Empty<string>();
    }

    private async void ExplainRecall_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryStore is null)
            return;
        try
        {
            SetBusy($"正在读取 {ActiveCharacterName} 的实际召回诊断…");
            string root = LocateProjectRoot(DatabasePathBox.Text.Trim());
            IReadOnlyList<MemoryRecallDiagnostic> diagnostics = await _memoryStore.GetRecallDiagnosticsAsync(
                root,
                _selectedMemory,
                CancellationToken.None);
            string filter = RecallQueryBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(filter))
                diagnostics = diagnostics.Where(item => item.Query.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            RecallDiagnosticsList.ItemsSource = diagnostics.Count == 0
                ? [$"没有匹配的真实召回日志。请先与 {ActiveCharacterName} 进行相关对话，再回到此处重新读取。"]
                : diagnostics.Select(item => item.DisplayText).ToArray();
            StatusText.Text = diagnostics.Count == 0
                ? "未找到匹配的真实召回日志。"
                : $"显示 {diagnostics.Count} 条真实召回诊断。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"读取诊断失败：{ex.Message}";
        }
    }

    private async Task RefreshMemoryAsync(string? selectId = null)
    {
        if (_memoryStore is null)
            return;
        MemoryLabSummary summary = await _memoryStore.GetSummaryAsync(CancellationToken.None);
        IReadOnlyList<MemoryLabItem> memories = await _memoryStore.SearchAsync(
            MemorySearchBox.Text,
            ShowHistoryCheckBox.IsChecked == true,
            CancellationToken.None);
        CurrentUnderstandingList.ItemsSource = summary.CurrentUnderstanding.Count == 0
            ? [$"{ActiveCharacterName} 暂时还没有已确认的长期认识。"]
            : summary.CurrentUnderstanding.Select(item => item.DisplayText).ToArray();
        MemoryOverviewText.Text = $"当前有效认识：{summary.CurrentFacts} 条\n" +
                                  $"已覆盖的历史版本：{summary.HistoricalFacts} 条\n" +
                                  $"长期事件：{summary.EpisodicEvents} 条";
        MemoryGrid.ItemsSource = memories;
        MemoryLabItem? target = selectId is null
            ? null
            : memories.FirstOrDefault(item => item.Id == selectId);
        MemoryGrid.SelectedItem = target;
        if (target is null)
            NewMemoryEditor();
    }

    private async void EvaluateEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_relationshipStore is null || _memoryStore is null || _eventStore is null)
        {
            StatusText.Text = "请先连接数据库。";
            return;
        }
        try
        {
            SetBusy("正在用主程序的真实规则评估候选…");
            RelationshipState relationship = await _relationshipStore.GetAsync(CancellationToken.None);
            IReadOnlyList<MemoryEventCandidate> memories = await _memoryStore.GetEventCandidatesAsync(CancellationToken.None);
            EventPolicySettings settings = BuildEventLabSettings();
            EventEvaluationContext context = new(
                DateTimeOffset.UtcNow,
                relationship,
                memories,
                PetVisibleCheckBox.IsChecked == true,
                SessionBusyCheckBox.IsChecked == true);
            EventEvaluator evaluator = new();
            EventPolicy policy = new(_eventStore);
            IReadOnlyList<EventCandidate> candidates = evaluator.Evaluate(context, settings);
            List<string> diagnostics = [];
            foreach (EventCandidate candidate in candidates)
            {
                EventPolicyDecision decision = await policy.EvaluateAsync(
                    candidate,
                    context,
                    settings,
                    BypassProbabilityCheckBox.IsChecked == true,
                    CancellationToken.None);
                diagnostics.Add(
                    $"{(decision.Allowed ? "✅ 允许" : "⛔ 拒绝")} · {candidate.Type}\n" +
                    $"{candidate.TriggerReason}\n策略：{decision.Reason}\n去重键：{candidate.DedupKey}");
            }
            EventCandidateDiagnosticsList.ItemsSource = diagnostics.Count == 0
                ? ["当前没有基础候选。可在“关系状态”模拟离线天数，或在 Memory Lab 添加重要的当前项目/目标后再评估。"]
                : diagnostics;
            StatusText.Text = $"评估完成：{candidates.Count} 个候选。此操作没有调用 LLM，也没有写入事件。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"事件评估失败：{ex.Message}";
        }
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

    private EventPolicySettings BuildEventLabSettings()
    {
        int maxPerDay = ParseNonNegativeInt(EventMaxPerDayBox.Text, "每日事件上限");
        double interval = ParseNonNegativeDouble(EventIntervalBox.Text, "最小间隔");
        double memoryProbability = ParseNonNegativeDouble(MemoryProbabilityBox.Text, "记忆回顾概率");
        double absenceProbability = ParseNonNegativeDouble(AbsenceProbabilityBox.Text, "离开问候概率");
        if (!TimeOnly.TryParse(QuietStartBox.Text, out TimeOnly quietStart) ||
            !TimeOnly.TryParse(QuietEndBox.Text, out TimeOnly quietEnd))
            throw new InvalidOperationException("静默时间必须使用 HH:mm 格式。");
        return new EventPolicySettings(
            EventEnabledCheckBox.IsChecked == true,
            maxPerDay,
            interval,
            quietStart,
            quietEnd,
            memoryProbability,
            absenceProbability).Normalize();
    }

    private void ApplyEventPolicy(EventPolicySettings settings)
    {
        EventEnabledCheckBox.IsChecked = settings.Enabled;
        EventMaxPerDayBox.Text = settings.MaxEventsPerDay.ToString(CultureInfo.InvariantCulture);
        EventIntervalBox.Text = settings.MinimumIntervalHours.ToString("0.##", CultureInfo.InvariantCulture);
        QuietStartBox.Text = settings.QuietHoursStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        QuietEndBox.Text = settings.QuietHoursEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        MemoryProbabilityBox.Text = settings.MemoryCallbackProbability.ToString("0.##", CultureInfo.InvariantCulture);
        AbsenceProbabilityBox.Text = settings.AbsenceProbability.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private void ReloadEventPolicy_Click(object sender, RoutedEventArgs e)
    {
        ApplyEventPolicy(_settingsStore.LoadEventPolicy());
        StatusText.Text = "已重新读取主程序的主动事件设置。";
    }

    private void SaveEventPolicy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EventPolicySettings settings = BuildEventLabSettings();
            _settingsStore.SaveEventPolicy(settings);
            ApplyEventPolicy(settings);
            StatusText.Text = "主动事件设置已保存；重新启动桌宠后即可使用新规则。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存主动事件设置失败：{ex.Message}";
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
            GameExperimentalDisableStaleRejectionCheckBox.IsChecked == true).Normalize();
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
            GameExperimentalDisableStaleRejectionCheckBox.IsChecked = normalized.ExperimentalDisableStaleRejection;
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
            GameExperimentalDisableStaleRejectionCheckBox.IsChecked == true));

    private void GameFrequencyBalanced_Click(object sender, RoutedEventArgs e) =>
        ApplyGameCommentarySettings(new GameCommentaryLabSettings(
            true, 60, 25, 10, 0.50,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            GameExperimentalDisableStaleRejectionCheckBox.IsChecked == true));

    private void GameFrequencyRelaxed_Click(object sender, RoutedEventArgs e) =>
        ApplyGameCommentarySettings(new GameCommentaryLabSettings(
            true, 120, 45, 5, 0.60,
            GameExperimentalAlwaysRespondCheckBox.IsChecked == true,
            GameExperimentalDisableStaleRejectionCheckBox.IsChecked == true));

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
        string experimental = GameExperimentalAlwaysRespondCheckBox?.IsChecked == true ||
                              GameExperimentalDisableStaleRejectionCheckBox?.IsChecked == true
            ? $" 实验：每次观察必回={GameExperimentalAlwaysRespondCheckBox?.IsChecked == true}，关闭 stale={GameExperimentalDisableStaleRejectionCheckBox?.IsChecked == true}。"
            : string.Empty;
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

    private MemoryLabEdit BuildMemoryEdit()
    {
        string kind = GetSelectedValue(MemoryKindBox);
        string predicate = GetSelectedValue(PredicateBox);
        string emotion = GetSelectedValue(EmotionBox);
        IReadOnlyList<string> tags = TagsBox.Text
            .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        return new MemoryLabEdit(
            kind,
            SubjectBox.Text,
            predicate,
            ObjectBox.Text,
            EventContentBox.Text,
            ConfidenceSlider.Value,
            ImportanceSlider.Value,
            emotion,
            tags);
    }

    private void NewMemoryEditor()
    {
        _selectedMemory = null;
        _updatingMemoryEditor = true;
        try
        {
            SelectComboByContent(MemoryKindBox, "semantic");
            SelectComboByContent(PredicateBox, "preference");
            SelectComboByContent(EmotionBox, "neutral");
            SubjectBox.Text = "user";
            ObjectBox.Text = string.Empty;
            EventContentBox.Text = string.Empty;
            TagsBox.Text = string.Empty;
            ConfidenceSlider.Value = 0.85;
            ImportanceSlider.Value = 0.65;
            SourceBox.Text = "新建后会记录为“Memory Lab 手动确认”。";
            MetadataText.Text = "未保存的新记忆。语义记忆将成为当前有效版本；若同一类别已有事实，旧版本会保留为已覆盖历史。";
            MemoryDetailTitle.Text = "新建一条记忆";
            MemoryDetailStatusText.Text = "可用于测试，也可作为人工修正工具。";
            RestoreMemoryButton.IsEnabled = false;
            DeleteMemoryButton.IsEnabled = false;
            SetMemoryKindVisibility(false);
            SyncMemoryMetricLabels();
        }
        finally
        {
            _updatingMemoryEditor = false;
        }
    }

    private void ApplyMemory(MemoryLabItem item)
    {
        _selectedMemory = item;
        _updatingMemoryEditor = true;
        try
        {
            SelectComboByContent(MemoryKindBox, item.Kind);
            SetMemoryKindVisibility(!item.IsSemantic);
            if (item.IsSemantic)
            {
                SubjectBox.Text = item.Subject ?? "user";
                SelectComboByContent(PredicateBox, item.Predicate ?? "preference");
                ObjectBox.Text = item.Object ?? string.Empty;
            }
            else
            {
                EventContentBox.Text = item.Content;
                SelectComboByContent(EmotionBox, item.Emotion ?? "neutral");
                TagsBox.Text = string.Join(", ", item.Tags);
            }
            ConfidenceSlider.Value = item.IsSemantic ? item.Confidence : 0;
            ImportanceSlider.Value = item.Importance;
            SourceBox.Text = item.SourceDisplay;
            MetadataText.Text = item.IsSemantic
                ? $"{item.StatusLabel} · v{item.Version} · 置信度 {item.ConfidenceText} · 重要度 {item.ImportanceText}\n" +
                  $"创建：{item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · 更新：{item.UpdatedText}\n" +
                  $"类别键：{item.NormalizedKey}\nEmbedding：{item.EmbeddingModel}"
                : $"长期事件 · 重要度 {item.ImportanceText}\n" +
                  $"创建：{item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · 最近召回：{item.LastAccessedAt.ToLocalTime():yyyy-MM-dd HH:mm}\n" +
                  $"情绪：{item.Emotion} · Embedding：{item.EmbeddingModel}";
            MemoryDetailTitle.Text = item.IsSemantic ? "编辑认识版本" : "编辑长期事件";
            MemoryDetailStatusText.Text = item.IsSemantic && !item.IsCurrent
                ? "这是被覆盖的旧版本。可以恢复为当前版本，或以它为参考创建新的当前版本。"
                : "保存认识时会保留旧版本，确保“现在知道什么”和“过去知道什么”可追溯。";
            RestoreMemoryButton.IsEnabled = item.IsSemantic && !item.IsCurrent;
            DeleteMemoryButton.IsEnabled = true;
            SyncMemoryMetricLabels();
        }
        finally
        {
            _updatingMemoryEditor = false;
        }
    }

    private void SetMemoryKindVisibility(bool episodic)
    {
        SemanticEditorPanel.Visibility = episodic ? Visibility.Collapsed : Visibility.Visible;
        EpisodicEditorPanel.Visibility = episodic ? Visibility.Visible : Visibility.Collapsed;
        ConfidenceSlider.IsEnabled = !episodic;
        if (episodic)
            ConfidenceValueText.Text = "—";
    }

    private void SyncMemoryMetricLabels()
    {
        ConfidenceValueText.Text = ConfidenceSlider.IsEnabled
            ? ConfidenceSlider.Value.ToString("P0", CultureInfo.InvariantCulture)
            : "—";
        ImportanceValueText.Text = ImportanceSlider.Value.ToString("P0", CultureInfo.InvariantCulture);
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

    private void MetricSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingControls || !IsInitialized)
            return;
        SyncMetricBoxes();
    }

    private void MetricBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box || box.Tag is not string metric)
            return;
        Slider slider = metric switch
        {
            "Familiarity" => FamiliaritySlider,
            "Trust" => TrustSlider,
            "Comfort" => ComfortSlider,
            "Playfulness" => PlayfulnessSlider,
            "Attachment" => AttachmentSlider,
            _ => throw new InvalidOperationException("Unknown relationship metric.")
        };
        if (TryParseDouble(box.Text, out double value))
            slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
        SyncMetricBoxes();
    }

    private void NeverInteractedChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;
        bool neverInteracted = NeverInteractedCheckBox.IsChecked == true;
        DaysSinceInteractionBox.IsEnabled = !neverInteracted;
        if (neverInteracted)
            DaysSinceInteractionBox.Text = "0";
    }

    private void NewUserPreset_Click(object sender, RoutedEventArgs e)
    {
        RelationshipState preset = RelationshipState.CreateNew(DateTimeOffset.UtcNow);
        _state = (_state ?? preset) with
        {
            Familiarity = preset.Familiarity,
            Trust = preset.Trust,
            Comfort = preset.Comfort,
            Playfulness = preset.Playfulness,
            Attachment = preset.Attachment,
            InteractionCount = 0,
            ActiveDays = 0,
            LastInteractionAt = null,
            RecentEvents = []
        };
        ApplyState(_state);
        StatusText.Text = "已载入新用户预设，点击保存关系状态后生效。";
    }

    private void EstablishedPreset_Click(object sender, RoutedEventArgs e)
    {
        ApplyPreset(0.62, 0.56, 0.64, 0.42, 0.38, 180, 28);
        StatusText.Text = "已载入熟悉关系预设，点击保存关系状态后生效。";
    }

    private void MaximumPreset_Click(object sender, RoutedEventArgs e)
    {
        ApplyPreset(0.9, 0.9, 0.9, 0.9, 0.75, 1000, 180);
        StatusText.Text = "已载入最大值预设，点击保存关系状态后生效。";
    }

    private void ClearEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_state is null)
            return;
        _state = _state with { RecentEvents = [] };
        EventsList.ItemsSource = Array.Empty<string>();
        StatusText.Text = "近期事件将在保存关系状态时清空。";
    }

    private void ApplyPreset(
        double familiarity,
        double trust,
        double comfort,
        double playfulness,
        double attachment,
        int interactions,
        int activeDays)
    {
        RelationshipState baseline = _state ?? RelationshipState.CreateNew(DateTimeOffset.UtcNow);
        _state = baseline with
        {
            Familiarity = familiarity,
            Trust = trust,
            Comfort = comfort,
            Playfulness = playfulness,
            Attachment = attachment,
            InteractionCount = interactions,
            ActiveDays = activeDays,
            LastInteractionAt = DateTimeOffset.UtcNow
        };
        ApplyState(_state);
    }

    private void ApplyState(RelationshipState state)
    {
        _updatingControls = true;
        try
        {
            FamiliaritySlider.Value = state.Familiarity;
            TrustSlider.Value = state.Trust;
            ComfortSlider.Value = state.Comfort;
            PlayfulnessSlider.Value = state.Playfulness;
            AttachmentSlider.Value = state.Attachment;
            InteractionCountBox.Text = state.InteractionCount.ToString(CultureInfo.InvariantCulture);
            ActiveDaysBox.Text = state.ActiveDays.ToString(CultureInfo.InvariantCulture);
            _preserveNoInteraction = state.LastInteractionAt is null;
            NeverInteractedCheckBox.IsChecked = _preserveNoInteraction;
            DaysSinceInteractionBox.IsEnabled = !_preserveNoInteraction;
            DaysSinceInteractionBox.Text = state.LastInteractionAt is null
                ? "0"
                : Math.Max(0, (DateTimeOffset.UtcNow - state.LastInteractionAt.Value).TotalDays)
                    .ToString("0.##", CultureInfo.InvariantCulture);
            EventsList.ItemsSource = state.RecentEvents
                .Select(item => $"{item.OccurredAt.ToLocalTime():MM-dd HH:mm}  {item.Label}  ({item.Kind})")
                .ToArray();
            SyncMetricBoxes();
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void SyncMetricBoxes()
    {
        FamiliarityBox.Text = FamiliaritySlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        TrustBox.Text = TrustSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        ComfortBox.Text = ComfortSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        PlayfulnessBox.Text = PlayfulnessSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
        AttachmentBox.Text = AttachmentSlider.Value.ToString("0.000", CultureInfo.InvariantCulture);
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
