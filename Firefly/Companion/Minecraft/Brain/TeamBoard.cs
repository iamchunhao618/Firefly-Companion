using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Firefly.Companion.Minecraft.Brain;

internal static class TeamGoalStatus
{
    public const string Proposed = "proposed";
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Done = "done";
    public const string Declined = "declined";
    public const string Abandoned = "abandoned";
}

/// <summary>One verifiable step of a team goal, executed with the existing safe typed skills.</summary>
internal sealed record TeamMilestone(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("skill")] string Skill,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("status")] string Status = "pending",
    [property: JsonPropertyName("attempts")] int Attempts = 0);

internal sealed record TeamGoal(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("why")] string Why,
    [property: JsonPropertyName("origin")] string Origin,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("milestones")] IReadOnlyList<TeamMilestone> Milestones,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt)
{
    public TeamMilestone? NextMilestone => Milestones.FirstOrDefault(item => item.Status is "pending" or "active");
    public int DoneCount => Milestones.Count(item => item.Status == "done");
    public string ProgressText => $"{DoneCount}/{Milestones.Count}";
}

internal sealed record TeamPlace(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("z")] int Z,
    [property: JsonPropertyName("at")] DateTimeOffset At);

/// <summary>A goal that worked before, reused as an example the next time (Voyager-style skill library).</summary>
internal sealed record LearnedPlan(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("milestones")] IReadOnlyList<TeamMilestone> Milestones,
    [property: JsonPropertyName("successes")] int Successes,
    [property: JsonPropertyName("last_used")] DateTimeOffset LastUsed);

internal sealed class TeamBoardData
{
    [JsonPropertyName("goals")] public List<TeamGoal> Goals { get; set; } = [];
    [JsonPropertyName("places")] public List<TeamPlace> Places { get; set; } = [];
    [JsonPropertyName("library")] public List<LearnedPlan> Library { get; set; } = [];
    [JsonPropertyName("journal")] public List<string> Journal { get; set; } = [];
}

/// <summary>
/// The teammate's blackboard: shared goals, remembered places, learned plans and a short
/// journal. Persisted as JSON next to the bridge runtime files so it survives restarts.
/// </summary>
internal sealed class TeamBoard
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string? _path;
    private readonly object _gate = new();
    private TeamBoardData _data;

    public TeamBoard(string? path)
    {
        _path = path;
        _data = Load(path);
    }

    public static string DefaultPath(string projectRoot) =>
        Path.Combine(projectRoot, ".runtime", "minecraft-agent-bridge", "team-board.json");

    public TeamGoal? Active { get { lock (_gate) return _data.Goals.LastOrDefault(goal => goal.Status is TeamGoalStatus.Active or TeamGoalStatus.Paused); } }
    public TeamGoal? Proposal { get { lock (_gate) return _data.Goals.LastOrDefault(goal => goal.Status == TeamGoalStatus.Proposed); } }
    public IReadOnlyList<TeamGoal> Goals { get { lock (_gate) return _data.Goals.ToList(); } }
    public IReadOnlyList<TeamPlace> Places { get { lock (_gate) return _data.Places.ToList(); } }
    public IReadOnlyList<LearnedPlan> Library { get { lock (_gate) return _data.Library.ToList(); } }
    public IReadOnlyList<string> Journal { get { lock (_gate) return _data.Journal.ToList(); } }

    public TeamGoal Upsert(TeamGoal goal)
    {
        lock (_gate)
        {
            int index = _data.Goals.FindIndex(item => item.Id == goal.Id);
            if (index >= 0)
                _data.Goals[index] = goal;
            else
                _data.Goals.Add(goal);
            if (_data.Goals.Count > 40)
                _data.Goals.RemoveRange(0, _data.Goals.Count - 40);
            Save();
            return goal;
        }
    }

    public void SetPlace(string name, int x, int y, int z, DateTimeOffset at)
    {
        lock (_gate)
        {
            _data.Places.RemoveAll(place => place.Name == name);
            _data.Places.Add(new TeamPlace(name, x, y, z, at));
            Save();
        }
    }

    public void Learn(TeamGoal goal, DateTimeOffset at)
    {
        lock (_gate)
        {
            LearnedPlan? known = _data.Library.FirstOrDefault(plan => plan.Title == goal.Title);
            _data.Library.RemoveAll(plan => plan.Title == goal.Title);
            _data.Library.Add(new LearnedPlan(
                goal.Title,
                goal.Milestones.Select(item => item with { Status = "pending", Attempts = 0 }).ToList(),
                (known?.Successes ?? 0) + 1,
                at));
            Save();
        }
    }

    public void Note(string line, DateTimeOffset at)
    {
        lock (_gate)
        {
            _data.Journal.Add($"{at.ToLocalTime():MM-dd HH:mm} {line}");
            if (_data.Journal.Count > 60)
                _data.Journal.RemoveRange(0, _data.Journal.Count - 60);
            Save();
        }
    }

    /// <summary>What the character knows about the shared play, for prompts and chat replies.</summary>
    public string BuildContext()
    {
        StringBuilder text = new();
        TeamGoal? active = Active;
        TeamGoal? proposal = Proposal;
        if (active is not null)
        {
            text.AppendLine($"我们的共同目标：{active.Title}（{(active.Status == TeamGoalStatus.Paused ? "暂停中" : "进行中")}，进度 {active.ProgressText}；{(active.Origin == "player" ? "玩家提出" : "你提出、玩家同意")}）");
            foreach (TeamMilestone milestone in active.Milestones)
                text.AppendLine($"- [{milestone.Status}] {milestone.Title}");
        }
        if (proposal is not null)
            text.AppendLine($"你刚向玩家提议：{proposal.Title}（{proposal.Why}），还在等他回答。");
        List<string> finished = Goals.Where(goal => goal.Status == TeamGoalStatus.Done).TakeLast(3).Select(goal => goal.Title).ToList();
        if (finished.Count > 0)
            text.AppendLine($"一起完成过：{string.Join("、", finished)}");
        if (Places.Count > 0)
            text.AppendLine("记住的地点：" + string.Join("；", Places.Select(place => $"{place.Name} ({place.X}, {place.Y}, {place.Z})")));
        IReadOnlyList<string> journal = Journal;
        if (journal.Count > 0)
            text.AppendLine("最近发生：" + string.Join("；", journal.TakeLast(5)));
        return text.ToString().TrimEnd();
    }

    private void Save()
    {
        if (_path is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_data, JsonOptions), Encoding.UTF8);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static TeamBoardData Load(string? path)
    {
        if (path is null || !File.Exists(path))
            return new TeamBoardData();
        try
        {
            return JsonSerializer.Deserialize<TeamBoardData>(File.ReadAllText(path), JsonOptions) ?? new TeamBoardData();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new TeamBoardData();
        }
    }
}
