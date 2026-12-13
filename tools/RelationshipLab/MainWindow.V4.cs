using Firefly.Companion.Affect;
using Firefly.Companion.Memory;
using Firefly.Companion.Memory.V4;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Firefly.RelationshipLab;

/// <summary>Memory graph v4 and affect v2 tabs.</summary>
public partial class MainWindow
{
    private static readonly Dictionary<string, string> KindLabels = new()
    {
        ["event"] = "经历", ["fact"] = "事实", ["preference"] = "偏好", ["state"] = "近况", ["plan"] = "计划",
        ["person"] = "人物", ["topic"] = "话题", ["skill"] = "技能", ["self"] = "自我", ["context"] = "会话摘要", ["secret"] = "红线",
    };

    private static readonly Dictionary<string, string> StageLabels = new()
    {
        ["active"] = "活跃", ["warm"] = "温", ["cold"] = "冷", ["archive"] = "归档",
    };

    private IMemoryEmbeddingProvider? _labEmbeddings;
    private MemoryGraphStore? _memoryGraph;
    private AffectEngine? _affectEngine;
    private MemoryNode? _selectedV4Node;
    private bool _v4ControlsReady;

    private string AffectCharacterId => _characterProfile?.Id ?? "firefly";

    private async Task AttachV4Async(string databasePath)
    {
        EnsureV4Controls();
        _labEmbeddings ??= (IMemoryEmbeddingProvider?)OnnxEmbeddingProvider.TryCreate(OnnxEmbeddingProvider.DefaultDirectory(_projectRoot), out _)
                           ?? new HashEmbeddingProvider();
        _memoryGraph?.Dispose();
        _memoryGraph = new MemoryGraphStore(databasePath, _labEmbeddings);
        _affectEngine = new AffectEngine(new AffectStore(databasePath));
        try
        {
            await _memoryGraph.EnsureInitializedAsync(CancellationToken.None);
            if (_labEmbeddings is OnnxEmbeddingProvider)
                await _memoryGraph.BackfillEmbeddingsAsync(2000, CancellationToken.None);
            await RefreshV4StatsAsync();
            await ListV4Async();
        }
        catch (Exception ex)
        {
            V4StatsText.Text = $"记忆图读取失败：{ex.Message}";
        }
        await RefreshAffectAsync();
    }

    private void EnsureV4Controls()
    {
        if (_v4ControlsReady)
            return;
        _v4ControlsReady = true;
        V4KindFilter.Items.Add(new ComboBoxItem { Content = "全部类型", Tag = null, IsSelected = true });
        V4StageFilter.Items.Add(new ComboBoxItem { Content = "全部阶段", Tag = null, IsSelected = true });
        foreach (string kind in MemoryNodeKinds.All)
        {
            V4KindFilter.Items.Add(new ComboBoxItem { Content = KindLabels[kind], Tag = kind });
            V4KindBox.Items.Add(new ComboBoxItem { Content = KindLabels[kind], Tag = kind });
        }
        V4KindBox.SelectedIndex = 1; // fact
        foreach (string stage in MemoryStages.All)
            V4StageFilter.Items.Add(new ComboBoxItem { Content = StageLabels[stage], Tag = stage });
        foreach (AffectEventTemplate template in AffectEngine.Templates)
            AffectEventBox.Items.Add(new ComboBoxItem { Content = template.Label, Tag = template.Kind });
        AffectEventBox.SelectedIndex = 0;
    }

    // ------------------------------------------------------------------ memory v4

    private async Task RefreshV4StatsAsync()
    {
        if (_memoryGraph is null)
            return;
        MemoryGraphStats stats = await _memoryGraph.GetStatsAsync(CancellationToken.None);
        string kinds = string.Join("，", stats.ByKind.OrderByDescending(pair => pair.Value).Select(pair => $"{Label(KindLabels, pair.Key)} {pair.Value}"));
        string stages = string.Join("，", stats.ByStage.Select(pair => $"{Label(StageLabels, pair.Key)} {pair.Value}"));
        V4StatsText.Text = $"{stats.Nodes} 个节点，{stats.Edges} 条边。类型：{kinds}。阶段：{stages}。" +
                           $"向量模型 {stats.EmbeddingModel}，缺少向量 {stats.MissingEmbeddings} 个。" +
                           (stats.MigratedFromV3 ? "旧记忆已迁移。" : "旧记忆尚未迁移。");
    }

    private async Task ListV4Async()
    {
        if (_memoryGraph is null)
            return;
        string? kind = (V4KindFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        string? stage = (V4StageFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        IReadOnlyList<MemoryNode> nodes = await _memoryGraph.ListAsync(kind, stage, V4QueryBox.Text, V4IncludeInvalidCheck.IsChecked == true, 500, CancellationToken.None);
        V4Grid.ItemsSource = nodes.Select(node => new MemoryV4Row(node, null, null)).ToList();
        StatusText.Text = $"记忆图：列出 {nodes.Count} 条。";
    }

    private async void V4List_Click(object sender, RoutedEventArgs e) => await RunV4Async(ListV4Async);

    private async void V4Search_Click(object sender, RoutedEventArgs e) => await RunV4Async(async () =>
    {
        if (_memoryGraph is null || string.IsNullOrWhiteSpace(V4QueryBox.Text))
            return;
        IReadOnlyList<MemorySearchHit> hits = await _memoryGraph.SearchAsync(
            V4QueryBox.Text.Trim(),
            new MemorySearchOptions(Limit: 12, Deep: V4DeepCheck.IsChecked == true,
                IncludeInvalid: V4IncludeInvalidCheck.IsChecked == true, RecordHits: false, TokenBudgetChars: 4000),
            CancellationToken.None);
        V4Grid.ItemsSource = hits.Select(hit => new MemoryV4Row(hit.Node, hit.Score, hit.Reason)).ToList();
        StatusText.Text = hits.Count == 0
            ? "这句话没有检索到相关记忆。"
            : $"检索到 {hits.Count} 条，按进入对话的顺序排列（Lab 检索不会强化权重）。";
    });

    private void V4Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (V4Grid.SelectedItem is not MemoryV4Row row)
            return;
        _selectedV4Node = row.Node;
        MemoryNode node = row.Node;
        V4DetailTitle.Text = $"{Label(KindLabels, node.Kind)} · {Label(StageLabels, node.Stage)}";
        V4DetailInfo.Text =
            $"权重 {node.Weight:F2}，重要度 {node.Importance:F2}，命中 {node.HitCount} 次，来源 {node.Origin}。\n" +
            $"发生 {node.OccurredAt.ToLocalTime():yyyy-MM-dd HH:mm}，入库 {node.IngestedAt.ToLocalTime():yyyy-MM-dd HH:mm}" +
            (node.ValidTo is { } validTo ? $"，失效于 {validTo.ToLocalTime():yyyy-MM-dd HH:mm}" : "") +
            (node.ExpiresAt is { } expires ? $"，到期 {expires.ToLocalTime():yyyy-MM-dd}" : "") +
            (row.Reason is null ? "" : $"\n打分：{row.Reason}");
        V4ContentBox.Text = node.Content;
        V4ImportanceBox.Text = node.Importance.ToString("0.##", CultureInfo.InvariantCulture);
        V4ProtectedCheck.IsChecked = node.Protected;
        foreach (ComboBoxItem item in V4KindBox.Items)
            item.IsSelected = (string?)item.Tag == node.Kind;
        _ = LoadV4EdgesAsync(node.Id);
    }

    private async Task LoadV4EdgesAsync(string nodeId)
    {
        if (_memoryGraph is null)
            return;
        IReadOnlyList<(MemoryEdge Edge, MemoryNode? Other)> edges = await _memoryGraph.GetEdgesAsync(nodeId, CancellationToken.None);
        V4EdgesList.ItemsSource = edges.Count == 0
            ? new[] { "（没有关联）" }
            : edges.Select(item => $"{EdgeLabel(item.Edge.Type)} {item.Edge.Weight:F2} → {item.Other?.Content ?? item.Edge.TargetId}").ToArray();
    }

    private void V4New_Click(object sender, RoutedEventArgs e)
    {
        _selectedV4Node = null;
        V4Grid.SelectedItem = null;
        V4DetailTitle.Text = "新建记忆";
        V4DetailInfo.Text = "保存时会和已有记忆对账：完全相同的内容只会被加强，不会重复。";
        V4ContentBox.Text = "";
        V4ImportanceBox.Text = "0.6";
        V4ProtectedCheck.IsChecked = false;
        V4EdgesList.ItemsSource = null;
    }

    private async void V4Save_Click(object sender, RoutedEventArgs e) => await RunV4Async(async () =>
    {
        if (_memoryGraph is null)
            return;
        string content = V4ContentBox.Text.Trim();
        if (content.Length == 0)
        {
            StatusText.Text = "内容不能为空。";
            return;
        }
        double importance = double.TryParse(V4ImportanceBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0.5;
        string kind = (V4KindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? MemoryNodeKinds.Fact;
        if (_selectedV4Node is null)
        {
            MemoryReconcileOutcome outcome = await _memoryGraph.AddManualAsync(kind, content, importance, CancellationToken.None);
            StatusText.Text = outcome.Operation == "ADD" ? "已新建记忆。" : $"已有相同记忆，已加强（{outcome.Reason}）。";
        }
        else
        {
            await _memoryGraph.UpdateNodeAsync(_selectedV4Node.Id, content, kind, importance, V4ProtectedCheck.IsChecked == true, CancellationToken.None);
            StatusText.Text = "已保存修改。";
        }
        await RefreshV4StatsAsync();
        await ListV4Async();
    });

    private async void V4Activate_Click(object sender, RoutedEventArgs e) => await ChangeSelectedAsync(id => _memoryGraph!.SetStageAsync(id, MemoryStages.Active, CancellationToken.None), "已设为活跃，并恢复有效。");

    private async void V4Archive_Click(object sender, RoutedEventArgs e) => await ChangeSelectedAsync(id => _memoryGraph!.SetStageAsync(id, MemoryStages.Archive, CancellationToken.None), "已归档（不参与日常检索，可恢复）。");

    private async void V4Invalidate_Click(object sender, RoutedEventArgs e) => await ChangeSelectedAsync(id => _memoryGraph!.InvalidateNodeAsync(id, CancellationToken.None), "已标记失效（保留为历史，可设为活跃恢复）。");

    private async void V4Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedV4Node is null)
            return;
        MessageBoxResult answer = MessageBox.Show(this,
            $"永久删除这条记忆及其关联？此操作无法撤销。\n\n{_selectedV4Node.Content}",
            "永久删除记忆", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;
        await ChangeSelectedAsync(id => _memoryGraph!.DeleteNodeAsync(id, CancellationToken.None), "已永久删除。");
        V4New_Click(sender, e);
    }

    private async void V4Migrate_Click(object sender, RoutedEventArgs e) => await RunV4Async(async () =>
    {
        if (_memoryGraph is null)
            return;
        SetBusy("正在迁移旧记忆并补全向量…");
        int migrated = await _memoryGraph.MigrateFromV3Async(CancellationToken.None);
        int embedded = await _memoryGraph.BackfillEmbeddingsAsync(5000, CancellationToken.None);
        StatusText.Text = $"迁移 {migrated} 条（已迁移过则为 0），补全向量 {embedded} 个。";
        await RefreshV4StatsAsync();
        await ListV4Async();
    });

    private async Task ChangeSelectedAsync(Func<string, Task> change, string done)
    {
        if (_memoryGraph is null || _selectedV4Node is null)
        {
            StatusText.Text = "请先选择一条记忆。";
            return;
        }
        await RunV4Async(async () =>
        {
            await change(_selectedV4Node.Id);
            StatusText.Text = done;
            await RefreshV4StatsAsync();
            await ListV4Async();
        });
    }

    private async Task RunV4Async(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"记忆图操作失败：{ex.Message}";
        }
    }

    // ------------------------------------------------------------------ affect v2

    private AffectAxes AffectBaseline => AffectEngine.LoadBaseline(AffectCharacterId, _characterProfile?.PersonaDirectory);

    private AffectRelationView AffectRelation => _state is null
        ? AffectRelationView.Neutral
        : new AffectRelationView(_state.Familiarity, _state.Trust, _state.Comfort, _state.Playfulness, _state.Attachment);

    private async Task RefreshAffectAsync()
    {
        if (_affectEngine is null)
            return;
        try
        {
            AffectSnapshot snapshot = await _affectEngine.SnapshotAsync(AffectCharacterId, AffectBaseline, AffectRelation, DateTimeOffset.UtcNow, CancellationToken.None);
            ShowAffect(snapshot);
        }
        catch (Exception ex)
        {
            AffectHintText.Text = $"情感状态读取失败：{ex.Message}";
        }
    }

    private void ShowAffect(AffectSnapshot snapshot)
    {
        AffectTitle.Text = $"{ActiveCharacterName} 的情感状态";
        SetAxis(AffectMoodBar, AffectMoodText, snapshot.Current.Mood, snapshot.Mood.Mood, snapshot.Baseline.Mood);
        SetAxis(AffectEnergyBar, AffectEnergyText, snapshot.Current.Energy, snapshot.Mood.Energy, snapshot.Baseline.Energy);
        SetAxis(AffectControlBar, AffectControlText, snapshot.Current.Control, snapshot.Mood.Control, snapshot.Baseline.Control);
        SetAxis(AffectCertaintyBar, AffectCertaintyText, snapshot.Current.Certainty, snapshot.Mood.Certainty, snapshot.Baseline.Certainty);
        SetAxis(AffectSafetyBar, AffectSafetyText, snapshot.Current.Safety, snapshot.Mood.Safety, snapshot.Baseline.Safety);
        AffectStanceBox.Text = snapshot.Stance.PromptText;
        AffectPulseGrid.ItemsSource = snapshot.ActivePulses.Select(item => new AffectPulseRow(item.Pulse, item.Remaining)).ToList();
        AffectHintText.Text = $"模式「{snapshot.Stance.Mode}」，Live2D 基础表情 {snapshot.Stance.BaseEmotion}，颜文字档位 {snapshot.Stance.EmojiTier}。" +
                              "心情约 12 小时回归基线；基线可在人格文件夹的 affect.yaml 里调整。";
    }

    private static void SetAxis(ProgressBar bar, TextBlock text, double current, double mood, double baseline)
    {
        bar.Value = current;
        text.Text = $"当前 {current:+0.00;-0.00} · 心情 {mood:+0.00;-0.00} · 基线 {baseline:+0.00;-0.00}";
    }

    private async void AffectRefresh_Click(object sender, RoutedEventArgs e) => await RefreshAffectAsync();

    private async void AffectSimulate_Click(object sender, RoutedEventArgs e)
    {
        if (_affectEngine is null || string.IsNullOrWhiteSpace(AffectTestInputBox.Text))
            return;
        try
        {
            IReadOnlyList<string> kinds = AffectEngine.Appraise(AffectTestInputBox.Text, DateTimeOffset.Now, _state?.LastInteractionAt);
            AffectSnapshot snapshot = await _affectEngine.ProcessTurnAsync(
                AffectCharacterId, AffectBaseline, AffectTestInputBox.Text, AffectRelation, _state?.LastInteractionAt, DateTimeOffset.UtcNow, CancellationToken.None);
            ShowAffect(snapshot);
            StatusText.Text = kinds.Count == 0
                ? "这句话没有触发情绪事件。"
                : "触发：" + string.Join("、", kinds.Select(kind => AffectEngine.Templates.First(item => item.Kind == kind).Label));
        }
        catch (Exception ex)
        {
            StatusText.Text = $"模拟失败：{ex.Message}";
        }
    }

    private async void AffectAddPulse_Click(object sender, RoutedEventArgs e)
    {
        if (_affectEngine is null || (AffectEventBox.SelectedItem as ComboBoxItem)?.Tag is not string kind)
            return;
        AffectEventTemplate template = AffectEngine.Templates.First(item => item.Kind == kind);
        await _affectEngine.AddPulseAsync(AffectCharacterId, template, "lab", DateTimeOffset.UtcNow, CancellationToken.None);
        await RefreshAffectAsync();
        StatusText.Text = $"已加入脉冲：{template.Label}。";
    }

    private async void AffectClearPulses_Click(object sender, RoutedEventArgs e)
    {
        if (_affectEngine is null)
            return;
        await _affectEngine.ClearPulsesAsync(AffectCharacterId, CancellationToken.None);
        await RefreshAffectAsync();
        StatusText.Text = "已清空情绪脉冲。";
    }

    private async void AffectReset_Click(object sender, RoutedEventArgs e)
    {
        if (_affectEngine is null)
            return;
        await _affectEngine.ResetAsync(AffectCharacterId, CancellationToken.None);
        await RefreshAffectAsync();
        StatusText.Text = "心情已回到人格基线。";
    }

    private static string Label(Dictionary<string, string> labels, string key) => labels.GetValueOrDefault(key, key);

    private static string EdgeLabel(string type) => type switch
    {
        MemoryEdgeTypes.Mentions => "提到",
        MemoryEdgeTypes.SameEpisode => "同一次对话",
        MemoryEdgeTypes.CoOccurs => "常一起想起",
        MemoryEdgeTypes.Supersedes => "取代了",
        MemoryEdgeTypes.Evidence => "摘要依据",
        _ => type,
    };

    private sealed class MemoryV4Row(MemoryNode node, double? score, string? reason)
    {
        public MemoryNode Node { get; } = node;
        public string? Reason { get; } = reason;
        public string Content => Node.Content;
        public string KindLabel => Label(KindLabels, Node.Kind);
        public string StageLabel => (Node.Protected ? "🔒" : "") + Label(StageLabels, Node.Stage);
        public string WeightText => Node.Weight.ToString("0.00", CultureInfo.InvariantCulture);
        public string ScoreText => score is double value ? value.ToString("0.00", CultureInfo.InvariantCulture) : "";
        public int HitCount => Node.HitCount;
        public string ValidText => Node.IsValidAt(DateTimeOffset.UtcNow) ? "有效" : "已失效";
    }

    private sealed class AffectPulseRow(AffectPulse pulse, double remaining)
    {
        public string Label => AffectEngine.Templates.FirstOrDefault(item => item.Kind == pulse.Kind)?.Label ?? pulse.Kind;
        public string RemainingText => $"{remaining:P0}";
        public string HalfLifeText => pulse.HalfLifeMinutes >= 60 ? $"{pulse.HalfLifeMinutes / 60:0.#} 小时" : $"{pulse.HalfLifeMinutes:0} 分钟";
        public string Source => pulse.Source;
        public string CreatedText => pulse.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
