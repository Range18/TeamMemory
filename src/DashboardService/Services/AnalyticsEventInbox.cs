using System.Globalization;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Entities;
using Microsoft.EntityFrameworkCore;
using Shared.Contracts.Analytics;
using System.Diagnostics;
using Shared.Observability;

namespace GroupDashboard.Api.Services;

public sealed class AnalyticsEventInbox(AppDbContext db,
    TimeProvider timeProvider, ILogger<AnalyticsEventInbox> logger)
{
    public async Task Save(TaskAnalyticsEvent message, CancellationToken ct)
    {
        var kind = message switch
        {
            NewTaskReported => "new_task",
            BlockerDetected => "blocker",
            TaskAtRisk => "risk",
            TaskUpdated => "update",
            _ => throw new InvalidDataException("Unsupported analytics event.")
        };
        // Analytics publishes TeamId as a string. By default it equals the numeric
        // Telegram chat id; a custom Analytics:ChatTeams mapping must stay numeric.
        if (!long.TryParse(message.TeamId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chatId)
            || chatId == 0)
            throw new InvalidDataException("Analytics event TeamId must be a numeric chat id.");

        if (message.EventId == Guid.Empty || message.TaskId == Guid.Empty || message.EmployeeId <= 0
            || message.Source != "analytics"
            || string.IsNullOrWhiteSpace(message.CorrelationId)
            || string.IsNullOrWhiteSpace(message.Title) || message.Title.Length > 2000
            || message.EmployeeName is { Length: > 200 }
            || string.IsNullOrWhiteSpace(message.Description) || message.Description.Length > 10000
            || message.OccurredAt == default || message.EvidenceEventIds is null
            || message.EvidenceEventIds.Length > 1000 || message.EvidenceEventIds.Contains(Guid.Empty))
            throw new InvalidDataException("Invalid analytics event fields.");

        var occurredAt = message.OccurredAt.ToUniversalTime();
        if (message is TaskUpdated update && (update.Version < 1 || update.Status is not ("in_progress" or "blocked" or "done")))
            throw new InvalidDataException("Invalid task update.");
        var receivedAt = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO analytics_events(event_id,chat_id,task_id,employee_id,employee_name,kind,title,description,
                evidence_event_ids,occurred_at_utc,received_at_utc)
            VALUES({message.EventId},{chatId},{message.TaskId},{message.EmployeeId},{message.EmployeeName},{kind},
                {message.Title},{message.Description},{message.EvidenceEventIds},{occurredAt},{receivedAt})
            ON CONFLICT(event_id) DO NOTHING
            """, ct);
        if (inserted == 1)
        {
            db.DigestNotifications.Add(new DigestNotificationEntity
            {
                EventId = message.EventId,
                ChatId = chatId,
                OccurredAtUtc = occurredAt,
                CreatedAtUtc = receivedAt,
                TraceParent = TeamMemoryTelemetry.CurrentTraceParent,
                TraceState = Activity.Current?.TraceStateString,
                CorrelationId = CorrelationContext.Current ?? message.CorrelationId
            });
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        if (inserted == 1)
            logger.LogInformation("Saved analytics event {EventId}.", message.EventId);
    }
}
