using System.ComponentModel.DataAnnotations;
using System.Data;
using AnalyticsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AnalyticsService.Processing;

public sealed class MetricsOptions
{
    [Range(1, 300)] public int RefreshSeconds { get; set; } = 15;
    [Range(1, 30)] public int QueryTimeoutSeconds { get; set; } = 5;
}

/// <summary>Scrapes do not query or lock the business database; refresh happens independently.</summary>
public sealed class BacklogMetricsWorker(IDbContextFactory<AnalyticsDbContext> contextFactory,
    AnalyticsMetrics metrics, IOptions<MetricsOptions> options, ILogger<BacklogMetricsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Refresh(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                metrics.SnapshotFailed();
                logger.LogWarning("Backlog metrics refresh failed: {ErrorType}", exception.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(options.Value.RefreshSeconds), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task Refresh(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.QueryTimeoutSeconds));
        var token = timeout.Token;
        await using var db = await contextFactory.CreateDbContextAsync(token);
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var counts = await db.AnalysisBatches.AsNoTracking().GroupBy(b => b.Status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() }).ToDictionaryAsync(g => g.Status, g => g.Count, token);
        var inbox = await db.InboxEvents.LongCountAsync(e => e.BatchId == null && !e.Superseded, token);
        var outbox = await db.OutboxMessages.LongCountAsync(e => e.PublishedAt == null, token);
        await snapshot.CommitAsync(token);
        metrics.Snapshot(counts, inbox, outbox);
    }
}
