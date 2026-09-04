using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Firefly.Companion.Events;

internal sealed record EventPresetDefinition(
    string Id,
    string Title,
    string Category,
    string Description,
    string Intent,
    int Priority = 45)
{
    public string DisplayName => $"{Category} · {Title}";
}

/// <summary>
/// One-shot proactive-interaction intents. Presets deliberately describe an
/// intent instead of containing finished dialogue, so the active character
/// still speaks in their own voice and all normal event safety policy applies.
/// </summary>
internal static class EventPresetLibrary
{
    public static IReadOnlyList<EventPresetDefinition> All { get; } =
    [
        new(
            "gentle_check_in",
            "轻松问候",
            "日常",
            "没有任务压力的普通问候，适合偶尔打破安静。",
            "用轻松、无压力的方式向用户打个招呼，可以带一个很容易回答的小问题；明确允许用户不回复。"),
        new(
            "break_and_water",
            "喝水和伸展",
            "陪伴",
            "工作一阵后给出很短的休息提示，不做健康诊断。",
            "自然提醒用户喝口水、活动一下肩颈或看看远处；不要命令、说教、医疗化，也不要假装知道用户已经工作了多久。",
            55),
        new(
            "project_check_in",
            "项目近况",
            "进展",
            "询问最近在做的事情是否顺利，不假设具体项目内容。",
            "轻松询问用户最近手头的项目或计划是否顺利；不知道具体内容时不要编造，允许用户只回答一句或暂时不谈。",
            50),
        new(
            "small_discovery",
            "今天的小发现",
            "分享",
            "邀请用户分享今天看到、听到或拍到的一件小事。",
            "邀请用户分享今天一个有趣的小发现、一张喜欢的照片或一个微小的开心瞬间；不要声称已经看过尚未提供的内容。"),
        new(
            "playful_prompt",
            "轻松小互动",
            "趣味",
            "抛出一个很短、没有输赢压力的小问题。",
            "发起一个一句话就能参与的轻松小互动，例如二选一、今日颜色或此刻想听的音乐类型；不要考知识，不要连续追问。",
            40),
        new(
            "evening_wrap_up",
            "晚间收尾",
            "日常",
            "在一天结束时邀请记录一件值得记住的小事。",
            "用温和但不煽情的方式问用户今天有没有一件想记住的小事；不要要求复盘，不要评价效率，也不要制造陪伴依赖。",
            50),
        new(
            "celebrate_progress",
            "庆祝一点进展",
            "鼓励",
            "给用户一个主动承认小成果的机会。",
            "邀请用户说说最近完成或推进的一件小事，并准备给予具体、克制的肯定；在用户回答前不要虚构成果。",
            45)
    ];

    public static EventPresetDefinition? Find(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    public static EventCandidate CreateCandidate(
        EventPresetDefinition preset,
        DateTimeOffset scheduledFor,
        DateTimeOffset createdAt)
    {
        string scheduleKey = scheduledFor.ToUniversalTime().ToString("yyyyMMddHHmm");
        return new EventCandidate(
            CompanionEventTypes.Preset,
            preset.Priority,
            $"用户选择了预设互动“{preset.Title}”，计划在合适时机由当前角色自然发起。",
            JsonSerializer.Serialize(new
            {
                source = "event_preset_library",
                preset_id = preset.Id,
                preset_title = preset.Title,
                preset_category = preset.Category,
                preset_intent = preset.Intent
            }),
            $"preset:{preset.Id}:{scheduleKey}",
            createdAt,
            1,
            scheduledFor);
    }
}
