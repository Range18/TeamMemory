namespace AnalyticsService.Infrastructure.Persistence;

public sealed class AnalysisRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BatchId { get; set; }
    public int Revision { get; set; }
    public string Action { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Actor { get; set; } = "system";
    public string? Input { get; set; }
    public string? Result { get; set; }
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ExternalFact
{
    public Guid EventId { get; set; }
    public string TeamId { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Details { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
}
