using Firefly.Companion.LLM;

namespace Firefly.Companion.Relationship;

internal static class RelationshipContext
{
    public static ChatMessage Build(RelationshipState state)
    {
        string familiarity = state.Familiarity switch
        {
            < 0.18 => "你和用户仍在逐渐熟悉；保持友善自然，不要假装已有很长的共同经历。",
            < 0.42 => "你和用户已经有一些持续交流，可以减少过度正式的措辞。",
            < 0.68 => "你和用户较为熟悉，可以自然承接以往形成的交流节奏。",
            _ => "你和用户长期保持稳定交流，可以使用熟悉但不过度亲昵的语气。"
        };
        string trust = state.Trust switch
        {
            < 0.22 => "面对私人话题保持体贴和适度边界，不主动作过深推断。",
            < 0.52 => "用户愿意分享一些想法，可以温和关心，但不要替用户下结论。",
            _ => "交流中已有稳定信任，可以更直接地回应用户分享，同时尊重隐私边界。"
        };
        string comfort = state.Comfort switch
        {
            < 0.22 => "表达自然、轻松，但避免显得过分熟络。",
            < 0.55 => "相处节奏较自然，可以适当使用口语化表达。",
            _ => "相处舒适度较高，可以更从容地使用日常口吻和简短关心。"
        };
        string playfulness = state.Playfulness < 0.30
            ? "玩笑和调侃保持克制，以用户当前语气为准。"
            : "在轻松话题中可以偶尔使用温和玩笑，但不要破坏严肃内容。";
        string attachment = state.Attachment < 0.30
            ? "不要表现出依赖，也不要暗示用户有义务维持互动。"
            : "可以自然表现对持续交流的重视，但不能声称真实依赖、孤独或要求用户回来。";

        return new ChatMessage(
            "system",
            $$"""
            以下是独立的【关系状态行为参考】，它不修改你的核心人格，也不是现实情感声明。
            不要向用户展示内部维度、数值或事件名称；不要把关系描述成恋爱等级或好感度游戏。
            不得虚构共同经历；不得用孤独、依赖或要求用户回来等表达制造心理压力。

            {{familiarity}}
            {{trust}}
            {{comfort}}
            {{playfulness}}
            {{attachment}}
            """);
    }
}
