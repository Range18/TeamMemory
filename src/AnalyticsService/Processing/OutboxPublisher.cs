using System.Diagnostics;
using System.Text.Json;
using AnalyticsService.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Shared.Contracts.Analytics;
using Shared.Observability;

namespace AnalyticsService.Processing;

public sealed class OutboxPublisher(IDbContextFactory<AnalyticsDbContext> contextFactory, IBus bus, ILogger<OutboxPublisher> logger,
    IProcessingCheckpoint? checkpoint = null, AnalyticsMetrics? metrics = null, ServiceReadiness? readiness = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (readiness is not null) await readiness.WaitForInitialization(stoppingToken);
        readiness?.WorkerStarted(nameof(OutboxPublisher));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var db = await contextFactory.CreateDbContextAsync(stoppingToken);
                    await using var publisherLock = await DatabaseSessionLock.TryAcquire(db, DatabaseSessionLock.Publisher, stoppingToken);
                    if (publisherLock is not null) await PublishPending(db, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    logger.LogWarning("Outbox delivery failed: {ErrorType}", exception.GetType().Name);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally { readiness?.WorkerStopped(nameof(OutboxPublisher)); }
    }

    public async Task PublishPending(AnalyticsDbContext db, CancellationToken ct)
    {
        var pending = await db.OutboxMessages.AsNoTracking().Where(e => e.PublishedAt == null)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.EventId).Take(100).ToListAsync(ct);
        foreach (var item in pending)
        {
            try
            {
                var type = item.EventType switch
                {
                    nameof(NewTaskReported) => typeof(NewTaskReported),
                    nameof(BlockerDetected) => typeof(BlockerDetected),
                    nameof(TaskAtRisk) => typeof(TaskAtRisk),
                    nameof(TaskUpdated) => typeof(TaskUpdated),
                    _ => throw new InvalidOperationException("Unknown analytics event type.")
                };
                var message = (TaskAnalyticsEvent)JsonSerializer.Deserialize(item.Payload, type)!;
                using var correlation = CorrelationContext.Push(message.CorrelationId);
                using var activity = TeamMemoryTelemetry.StartActivity("analytics.outbox.publish", ActivityKind.Producer, item.TraceParent);
                activity?.SetTag("messaging.event_id", item.EventId);
                activity?.SetTag("messaging.event_type", item.EventType);
                try
                {
                    await bus.Publish(message, type, context => context.MessageId = item.EventId, ct);
                }
                catch (Exception exception)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
                    throw;
                }
                activity?.SetTag("analytics.outbox.published", true);
                logger.LogInformation("Published outbox event {EventId}", item.EventId);
                checkpoint?.Hit("outbox_after_publish");
                // Crash here may redeliver the same EventId. Subscribers must deduplicate by EventId.
                var publishedAt = DateTimeOffset.UtcNow;
                await db.OutboxMessages.Where(e => e.EventId == item.EventId)
                    .ExecuteUpdateAsync(update => update.SetProperty(e => e.PublishedAt, publishedAt), ct);
                metrics?.OutboxDelivery("published");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                metrics?.OutboxDelivery("cancelled");
                throw;
            }
            catch
            {
                metrics?.OutboxDelivery("error");
                throw;
            }
        }
    }
}
