using System;
using System.Collections.Generic;

namespace Firefly.Companion.Memory.V4;

internal static class MemoryNodeKinds
{
    public const string Event = "event";
    public const string Fact = "fact";
    public const string Preference = "preference";
    public const string State = "state";
    public const string Plan = "plan";
    public const string Person = "person";
    public const string Topic = "topic";
    public const string Skill = "skill";
    public const string Self = "self";
    public const string Context = "context";
    public const string Secret = "secret";

    public static readonly IReadOnlyList<string> All =
        [Event, Fact, Preference, State, Plan, Person, Topic, Skill, Self, Context, Secret];

    /// <summary>Kinds that are never archived automatically.</summary>
    public static bool IsProtectedByDefault(string kind) =>
        kind is Person or Skill or Self or Secret;

    public static bool IsKnowledge(string kind) => kind is Fact or Preference or Skill or State or Plan;
}

internal static class MemoryStages
{
    public const string Active = "active";
    public const string Warm = "warm";
    public const string Cold = "cold";
    public const string Archive = "archive";

    public static readonly IReadOnlyList<string> All = [Active, Warm, Cold, Archive];

    public static double Prior(string stage, bool isProtected) =>
        isProtected ? 1.25 : stage switch
        {
            Active => 1.10,
            Warm => 1.00,
            Cold => 0.85,
            _ => 0.70,
        };
}

internal static class MemoryEdgeTypes
{
    public const string Mentions = "mentions";
    public const string SameEpisode = "same_episode";
    public const string CoOccurs = "co_occurs";
    public const string Supersedes = "supersedes";
    public const string Evidence = "evidence";
}

internal sealed record MemoryNode
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Content { get; init; }
    public string Summary { get; init; } = "";
    public string Scope { get; init; } = "user_shared";
    public string Perspective { get; init; } = "none";
    public double Importance { get; init; }
    public double Weight { get; init; }
    public string Stage { get; init; } = MemoryStages.Active;
    public bool Protected { get; init; }
    public double Confidence { get; init; } = 0.8;
    public double Valence { get; init; }
    public double Arousal { get; init; }
    public string? StateKey { get; init; }
    public string? Subject { get; init; }
    public string? Predicate { get; init; }
    public string? Object { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public DateTimeOffset IngestedAt { get; init; }
    public DateTimeOffset? ValidTo { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string SourceMessageId { get; init; } = "";
    public int HitCount { get; init; }
    public DateTimeOffset? LastHitAt { get; init; }
    public float[]? Embedding { get; init; }
    public string? EmbeddingModel { get; init; }
    public string ContentHash { get; init; } = "";
    public string Origin { get; init; } = "";

    public bool IsValidAt(DateTimeOffset now) =>
        (ValidTo is null || ValidTo > now) && (ExpiresAt is null || ExpiresAt > now);
}

internal sealed record MemoryEdge(
    string SourceId,
    string TargetId,
    string Type,
    double Weight,
    DateTimeOffset UpdatedAt);

/// <summary>One scored retrieval result with the score parts kept for the Lab.</summary>
internal sealed record MemorySearchHit(
    MemoryNode Node,
    double Score,
    double Lexical,
    double Semantic,
    double Spread,
    double Prior,
    string Reason);

internal sealed record MemorySearchOptions(
    int Limit = 6,
    bool Deep = false,
    bool IncludeArchived = false,
    bool IncludeInvalid = false,
    bool RecordHits = true,
    int TokenBudgetChars = 900);

internal sealed record MemoryGraphStats(
    int Nodes,
    int Edges,
    IReadOnlyDictionary<string, int> ByKind,
    IReadOnlyDictionary<string, int> ByStage,
    int MissingEmbeddings,
    bool MigratedFromV3,
    string EmbeddingModel);

/// <summary>Result of reconciling one extracted candidate against the graph.</summary>
internal sealed record MemoryReconcileOutcome(string Operation, string NodeId, string? TargetId, string Reason);

internal enum MemoryReconcileOperation
{
    Add,
    Update,
    Invalidate,
    Noop,
}

internal sealed record MemoryReconcileDecision(MemoryReconcileOperation Operation, string? TargetId, string Reason);

/// <summary>
/// Optional judge for ambiguous writes (Mem0-style ADD / UPDATE / INVALIDATE / NOOP).
/// The app implements it with the fast LLM; the Lab and tests run without it.
/// </summary>
internal interface IMemoryReconcileJudge
{
    System.Threading.Tasks.Task<MemoryReconcileDecision?> DecideAsync(
        string candidate,
        IReadOnlyList<MemoryNode> similar,
        System.Threading.CancellationToken cancellationToken);
}
