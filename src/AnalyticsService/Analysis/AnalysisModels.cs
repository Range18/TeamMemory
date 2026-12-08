using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnalyticsService.Analysis;

public static class AnalysisJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new JsonException("Expected a JSON object.");
}

public sealed class AnalyticsOptions : IValidatableObject
{
    public Dictionary<string, string> ChatTeams { get; set; } = [];
    public Dictionary<string, string> RepositoryTeams { get; set; } = [];
    [Range(0, 100)] public int RecentMessages { get; set; } = 10;
    [Range(0, 20)] public int TaskHistoryLimit { get; set; } = 5;
    [Range(1, 10)] public int ReplyDepth { get; set; } = 3;
    [Range(1000, 1000000)] public int RequestByteBudget { get; set; } = 96000;
    [Range(0, 10)] public int MaxReanalyses { get; set; } = 2;
    [Range(1, 1440)] public int FutureClockSkewMinutes { get; set; } = 5;

    public string GetTeamId(long chatId)
    {
        var id = chatId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (ChatTeams.TryGetValue(id, out var teamId) && !string.IsNullOrWhiteSpace(teamId))
            return teamId;

        return id;
    }

    [Range(1, int.MaxValue)]
    public int IdleSeconds { get; set; } = 60;

    [Range(1, int.MaxValue)]
    public int MaxWaitSeconds { get; set; } = 300;

    [Range(1, 100)]
    public int MaxMessages { get; set; } = 20;

    [Range(1, 10)]
    public int PollSeconds { get; set; } = 5;

    [Range(1, int.MaxValue)]
    public int MaxAttempts { get; set; } = 5;

    [Range(0d, 1d)]
    public double MinimumConfidence { get; set; } = .85;

    [Range(double.Epsilon, double.MaxValue)]
    public double RiskMultiplier { get; set; } = 1.5;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxWaitSeconds < IdleSeconds)
            yield return new ValidationResult("MaxWaitSeconds must be at least IdleSeconds.",
                [nameof(MaxWaitSeconds), nameof(IdleSeconds)]);
    }
}

public sealed record AnalysisMessage(Guid EventId, long MessageId, long EmployeeId,
    string Author, string Text, DateTimeOffset OccurredAt, long? ReplyToMessageId = null);

public sealed record AnalysisReplyContext(long MessageId, Guid? EventId, long? EmployeeId,
    string? Author, string? Text, DateTimeOffset? OccurredAt, bool ContentUnavailable)
{
    public Guid[] TaskIds { get; init; } = [];
    public bool TextTruncated { get; init; }
    public long? ReplyToMessageId { get; init; }
    public string[] Reasons { get; init; } = ["reply"];
}

public sealed record AnalysisParticipant(long EmployeeId, string[] Names);
public sealed record AnalysisTaskHistory(Guid TaskId, string Action, string? Description,
    DateTimeOffset EffectiveAt, Guid[] EvidenceEventIds);
public sealed record AnalysisExternalObject(string Reference, bool Verified, string? Kind, string? Details,
    Guid[] TaskIds);

public sealed class TrackedTask
{
    public bool Archived { get; set; }
    public Guid Id { get; set; }
    public string TeamId { get; set; } = "";
    public long EmployeeId { get; set; }
    public string Title { get; set; } = "";
    public string Status { get; set; } = "in_progress";
    public string? NextStep { get; set; }
    public double? EstimateDays { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
    public bool AtRisk { get; set; }
    public int Version { get; set; }
    public List<string> Blockers { get; set; } = [];
    public List<string> Risks { get; set; } = [];
    public List<string> ExternalReferences { get; set; } = [];
}

public sealed record AnalysisInput(Guid BatchId, string TeamId,
    AnalysisMessage[] Messages, TrackedTask[] Tasks)
{
    public string? SourceInstance { get; init; }
    public long? ChatId { get; init; }
    public long? ThreadId { get; init; }
    public AnalysisReplyContext[] ContextMessages { get; init; } = [];
    public int InputSchemaVersion { get; init; } = 2;
    public int Revision { get; init; } = 1;
    public AnalysisTaskHistory[] TaskHistory { get; init; } = [];
    public AnalysisParticipant[] Participants { get; init; } = [];
    public AnalysisExternalObject[] ExternalObjects { get; init; } = [];
    public string[] Truncations { get; init; } = [];
}

public sealed record AnalysisResult
{
    public required int SchemaVersion { get; init; }
    public required AnalysisChange[] Changes { get; init; }
    public required string[] Ambiguities { get; init; }
    public AnalysisCandidate[] Candidates { get; init; } = [];
}

public sealed record AnalysisCandidate
{
    public required string Kind { get; init; }
    public required string Description { get; init; }
    public required string Reason { get; init; }
    public required Guid[] EvidenceEventIds { get; init; }
    public Guid? TaskId { get; init; }
}

public sealed record DeferredAnalysis(AnalysisChange[] Changes, AnalysisCandidate[] Candidates, string[] Reasons);

public sealed record AnalysisChange
{
    public required string ChangeRef { get; init; }
    public required string Action { get; init; }
    public Guid? TaskId { get; init; }
    public string? NewTaskRef { get; init; }
    public long? EmployeeId { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? Status { get; init; }
    public double? EstimateDays { get; init; }
    public string? ExternalReference { get; init; }
    public string? AssignmentMention { get; init; }
    public string[] DependsOn { get; init; } = [];
    public required Guid[] EvidenceEventIds { get; init; }
    public required double Confidence { get; init; }
}

public interface IMessageBatchAnalyzer
{
    Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken cancellationToken);
}

public class AnalysisValidationException(string message) : Exception(message);
public sealed class AnalysisConflictException(string message) : AnalysisValidationException(message);
