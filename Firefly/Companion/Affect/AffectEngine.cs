using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Affect;

/// <summary>
/// Emotion layer v2 (appraisal → pulses → mood → stance), after the OCC
/// appraisal idea and ALMA's three time scales: short pulses decay by
/// half-life, a slow mood with inertia drifts back to the character's
/// baseline, and each turn produces a stance card that shapes wording,
/// emoji tier and avatar expression. Numbers are never meant to be spoken.
/// </summary>
internal sealed class AffectEngine
{
    public static readonly IReadOnlyList<AffectEventTemplate> Templates =
    [
        new("praise", "被夸奖", new(0.35, 0.10, 0.10, 0.05, 0.05), 30),
        new("gratitude", "被感谢", new(0.25, 0.05, 0.05, 0.05, 0.10), 30),
        new("share_good", "对方分享好消息", new(0.30, 0.10, 0, 0, 0.05), 45),
        new("joke", "一起玩笑", new(0.15, 0.10, 0, 0, 0.05), 20),
        new("distress", "对方难过或疲惫（共情）", new(-0.15, -0.05, -0.05, -0.05, 0), 60),
        new("criticism", "被批评或嫌弃", new(-0.30, -0.05, -0.15, -0.10, -0.25), 120),
        new("conflict", "争执", new(-0.35, 0.05, -0.10, -0.10, -0.30), 120),
        new("apology", "对方道歉（修复）", new(0.15, 0, 0.05, 0.05, 0.20), 60),
        new("absence_return", "久别重逢", new(0.30, 0.15, 0, 0, 0.05), 90),
        new("late_night", "深夜还在聊", new(0, -0.25, 0, 0, 0), 360),
    ];

    private static readonly (string Kind, string[] Words)[] Lexicon =
    [
        ("praise", ["好厉害", "真厉害", "太强了", "可爱", "聪明", "真棒", "好棒", "喜欢你", "夸夸", "太牛了"]),
        ("gratitude", ["谢谢", "多谢", "感谢", "谢啦", "辛苦了"]),
        ("share_good", ["好消息", "成功了", "通过了", "拿到了", "录取", "升职", "赢了", "做完了"]),
        ("joke", ["哈哈", "笑死", "hhh", "233", "逗你"]),
        ("distress", ["好累", "累死", "难过", "想哭", "哭了", "崩溃", "压力", "撑不住", "失眠", "焦虑", "不开心", "烦死", "好烦", "郁闷", "孤独"]),
        ("criticism", ["笨蛋", "好笨", "真蠢", "讨厌你", "烦人", "闭嘴", "没用", "差劲"]),
        ("conflict", ["吵架", "生气了", "别管我", "你根本不懂", "给我滚"]),
        ("apology", ["对不起", "抱歉", "不好意思", "我错了"]),
    ];

    private readonly AffectStore _store;

    public AffectEngine(AffectStore store) => _store = store;

    // ------------------------------------------------------------------ baseline

    public static AffectAxes DefaultBaseline(string characterId) => characterId switch
    {
        "march7" => new(0.35, 0.45, 0.10, 0.10, 0.30),
        "firefly" => new(0.15, 0.00, 0.00, 0.10, 0.25),
        _ => new(0.20, 0.20, 0.05, 0.10, 0.25),
    };

    /// <summary>Optional `affect.yaml` (flat `mood: 0.35` lines) in the persona folder overrides the default.</summary>
    public static AffectAxes LoadBaseline(string characterId, string? personaDirectory)
    {
        AffectAxes baseline = DefaultBaseline(characterId);
        string? path = personaDirectory is null ? null : Path.Combine(personaDirectory, "affect.yaml");
        if (path is null || !File.Exists(path))
            return baseline;
        Dictionary<string, double> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in File.ReadLines(path, Encoding.UTF8))
        {
            string line = raw.Split('#')[0].Trim();
            int colon = line.IndexOf(':');
            if (colon > 0 && double.TryParse(line[(colon + 1)..].Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value))
                values[line[..colon].Trim()] = Math.Clamp(value, -1, 1);
        }
        return new AffectAxes(
            values.GetValueOrDefault("mood", baseline.Mood),
            values.GetValueOrDefault("energy", baseline.Energy),
            values.GetValueOrDefault("control", baseline.Control),
            values.GetValueOrDefault("certainty", baseline.Certainty),
            values.GetValueOrDefault("safety", baseline.Safety)).Clamp();
    }

    // ------------------------------------------------------------------ appraisal

    /// <summary>Rule-based appraisal of one user turn. Returns the event kinds it detected.</summary>
    public static IReadOnlyList<string> Appraise(string userText, DateTimeOffset localNow, DateTimeOffset? lastInteractionAt)
    {
        List<string> kinds = [];
        string text = (userText ?? "").ToLowerInvariant();
        foreach ((string kind, string[] words) in Lexicon)
        {
            if (words.Any(word => text.Contains(word, StringComparison.Ordinal)))
                kinds.Add(kind);
        }
        // an apology outweighs the criticism words it often contains ("对不起，我刚才太凶了")
        if (kinds.Contains("apology"))
            kinds.RemoveAll(kind => kind is "criticism" or "conflict");
        if (lastInteractionAt is { } last && (localNow - last).TotalDays >= 3)
            kinds.Add("absence_return");
        if (localNow.Hour is >= 0 and < 5)
            kinds.Add("late_night");
        return kinds.Distinct().ToList();
    }

    // ------------------------------------------------------------------ turn

    /// <summary>
    /// Appraises the user turn, records pulses, folds a little of each pulse
    /// into the slow mood, and returns the snapshot for this turn.
    /// </summary>
    public async Task<AffectSnapshot> ProcessTurnAsync(
        string characterId,
        AffectAxes baseline,
        string userText,
        AffectRelationView relation,
        DateTimeOffset? lastInteractionAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        DateTimeOffset localNow = now.ToLocalTime();
        IReadOnlyList<string> kinds = Appraise(userText, localNow, lastInteractionAt);
        AffectAxes mood = await LoadMoodAsync(characterId, baseline, now, cancellationToken);
        IReadOnlyList<AffectPulse> active = await _store.GetActivePulsesAsync(characterId, now, cancellationToken);
        // The conversation moved on: a turn without new distress ages lingering
        // distress by one half-life, so comfort mode ends after about two ordinary
        // turns instead of lasting an hour.
        // Other conversational pulses (praise, jokes…) age by half a half-life, so
        // excitement fades over a few turns rather than colouring the whole session.
        foreach (AffectPulse pulse in active.Where(pulse => !kinds.Contains(pulse.Kind) && pulse.Kind is not ("late_night" or "absence_return")))
        {
            double factor = pulse.Kind == "distress" ? 1.0 : 0.5;
            await _store.AgePulseAsync(pulse.Id, pulse.CreatedAt.AddMinutes(-pulse.HalfLifeMinutes * factor), cancellationToken);
        }
        foreach (string kind in kinds)
        {
            AffectEventTemplate template = Templates.First(item => item.Kind == kind);
            // a long-lived pulse of the same kind is refreshed, not stacked (late night, reunion)
            if (kind is "late_night" or "absence_return" && active.Any(pulse => pulse.Kind == kind && pulse.RemainingAt(now) > 0.5))
                continue;
            await AddPulseAsync(characterId, template, "appraisal", now, cancellationToken);
            mood = mood.Add(template.Delta, 0.15).Clamp(); // inertia: mood absorbs a small share
        }
        await _store.SaveStateAsync(characterId, mood, now, cancellationToken);
        return await SnapshotAsync(characterId, baseline, relation, now, cancellationToken);
    }

    public Task AddPulseAsync(string characterId, AffectEventTemplate template, string source, DateTimeOffset now, CancellationToken cancellationToken) =>
        _store.AddPulseAsync(new AffectPulse(
            Guid.CreateVersion7().ToString("N"), characterId, template.Kind, template.Delta,
            template.HalfLifeMinutes, now, source), cancellationToken);

    public async Task<AffectSnapshot> SnapshotAsync(
        string characterId,
        AffectAxes baseline,
        AffectRelationView relation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        AffectAxes mood = await LoadMoodAsync(characterId, baseline, now, cancellationToken);
        IReadOnlyList<AffectPulse> pulses = await _store.GetActivePulsesAsync(characterId, now, cancellationToken);
        List<(AffectPulse, double)> active = pulses.Select(pulse => (pulse, pulse.RemainingAt(now))).ToList();
        AffectAxes current = mood;
        foreach ((AffectPulse pulse, double remaining) in active)
            current = current.Add(pulse.Delta, remaining * 0.6); // several pulses from one sentence should not pin an axis
        current = Saturate(current.Add(new AffectAxes(0, Circadian(now.ToLocalTime()), 0, 0, 0)));
        StanceCard stance = ComposeStance(current, active, relation, now);
        return new AffectSnapshot(characterId, baseline, mood, current, active, relation, stance, now);
    }

    public Task ResetAsync(string characterId, CancellationToken cancellationToken) => _store.ResetStateAsync(characterId, cancellationToken);

    public Task ClearPulsesAsync(string characterId, CancellationToken cancellationToken) => _store.ClearPulsesAsync(characterId, cancellationToken);

    /// <summary>Mood regresses toward the baseline with a 12 h time constant (ALMA-style).</summary>
    private async Task<AffectAxes> LoadMoodAsync(string characterId, AffectAxes baseline, DateTimeOffset now, CancellationToken cancellationToken)
    {
        (AffectAxes State, DateTimeOffset UpdatedAt)? stored = await _store.GetStateAsync(characterId, cancellationToken);
        if (stored is null)
            return baseline;
        double hours = Math.Max(0, (now - stored.Value.UpdatedAt).TotalHours);
        return stored.Value.State.Lerp(baseline, 1 - Math.Exp(-hours / 12)).Clamp();
    }

    /// <summary>Soft saturation: stacked pulses approach ±1 without pinning to it.</summary>
    private static AffectAxes Saturate(AffectAxes raw)
    {
        static double S(double value) => Math.Tanh(value); // slope 1 near zero, approaches ±1 without pinning
        return new AffectAxes(S(raw.Mood), S(raw.Energy), S(raw.Control), S(raw.Certainty), S(raw.Safety)).Clamp();
    }

    private static double Circadian(DateTimeOffset local) => local.Hour switch
    {
        >= 0 and < 6 => -0.15,
        >= 6 and < 9 => -0.05,
        >= 9 and < 19 => 0.05,
        _ => 0,
    };

    // ------------------------------------------------------------------ stance

    internal static StanceCard ComposeStance(
        AffectAxes current,
        IReadOnlyList<(AffectPulse Pulse, double Remaining)> active,
        AffectRelationView relation,
        DateTimeOffset now)
    {
        bool comfort = active.Any(item => item.Pulse.Kind == "distress" && item.Remaining > 0.35);
        bool hurt = current.Safety < -0.15 || active.Any(item => item.Pulse.Kind is "criticism" or "conflict" && item.Remaining > 0.4);
        bool reunion = active.Any(item => item.Pulse.Kind == "absence_return" && item.Remaining > 0.4);
        // Excitement is event-driven like comfort: a cheerful baseline (三月七 sits at
        // mood 0.35) must not by itself keep every turn in 兴奋.
        double uplift = active
            .Where(item => item.Pulse.Kind is "praise" or "gratitude" or "share_good" or "joke")
            .Sum(item => item.Remaining);
        bool excited = uplift >= 0.8 && current.Mood > 0.3 && current.Energy > 0.2;
        bool tired = current.Energy < -0.15;

        string mode = comfort ? "安慰" : hurt ? "收敛" : reunion ? "重逢" : excited ? "兴奋" : "日常";
        string verbosity = comfort || tired ? "简短" : excited || reunion ? "可以多说一点" : "正常";
        string playfulness = comfort || hurt ? "低" : (current.Mood > 0.3 && relation.Playfulness > 0.35) || excited ? "高" : "中";
        int emojiTier = comfort || hurt ? 0 : excited && relation.Familiarity > 0.35 ? 2 : 1;
        bool allowTease = !comfort && !hurt && relation.Familiarity > 0.3 && relation.Trust > 0.25;
        string baseEmotion = comfort ? "sad" : hurt ? "worried" : excited || reunion ? "happy" : current.Mood > 0.2 ? "happy" : current.Mood < -0.2 ? "sad" : "neutral";

        StringBuilder text = new("当前姿态（内部参考，不要说出这些词或任何数值）：");
        text.Append(comfort ? "注意力都在对方身上" : hurt ? "心里有点不是滋味" : DescribeMood(current)).Append('；');
        text.Append(relation.Familiarity > 0.55 ? "和对方很熟" : relation.Familiarity > 0.25 ? "和对方挺熟" : "还在慢慢熟悉对方");
        text.Append(allowTease ? "，可以互相拆台" : "，玩笑点到为止").Append("。\n");
        text.Append($"本轮：模式「{mode}」，话长「{verbosity}」，玩闹度「{playfulness}」，颜文字档位 {emojiTier}。");
        if (comfort)
            text.Append("对方刚说了难过或疲惫的事：先陪着，不开玩笑，不急着给建议。");
        else if (hurt)
            text.Append("刚才的话让你有点受伤：可以直说，但不冷战、不阴阳怪气，对方缓和就接受。");
        else if (reunion)
            text.Append("隔了几天再见：可以明显高兴，但不要怪对方不来。");
        if (tired)
            text.Append("你有点困了，语气可以慵懒一点。");
        return new StanceCard(mode, verbosity, playfulness, emojiTier, allowTease, baseEmotion, text.ToString());
    }

    private static string DescribeMood(AffectAxes a)
    {
        string mood = a.Mood > 0.5 ? "心情很好" : a.Mood > 0.15 ? "心情不错" : a.Mood > -0.15 ? "心情平稳" : a.Mood > -0.45 ? "有点低落" : "心情很差";
        string energy = a.Energy > 0.4 ? "精神十足" : a.Energy > 0 ? "精神还行" : a.Energy > -0.3 ? "有点倦" : "很困";
        return $"{mood}，{energy}";
    }
}
