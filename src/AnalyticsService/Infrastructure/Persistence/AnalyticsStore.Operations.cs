using AnalyticsService.Analysis;
using Microsoft.EntityFrameworkCore;

namespace AnalyticsService.Infrastructure.Persistence;

public sealed partial class AnalyticsStore
{
    public async Task Reanalyse(AnalyticsDbContext db, Guid id, string reason, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.AnalysisBatches.SingleAsync(b => b.Id == id, ct);
        if (batch.Status is "applied" or "skipped") throw new InvalidOperationException("Batch is already terminal.");
        if (batch.Revision - 1 >= options.Value.MaxReanalyses)
        {
            batch.Status = "needs_review";
            batch.Error = "reanalysis_limit_reached";
        }
        else
        {
            Archive(db, batch, "reanalyse", reason);
            batch.Revision++;
            batch.Input = null;
            batch.Result = null;
            batch.Attempts = 0;
            batch.NextAttemptAt = DateTimeOffset.UtcNow;
            batch.Status = "ready";
            batch.Error = null;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    public async Task<object> QueueStatus(CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var batches = await db.AnalysisBatches.AsNoTracking().Where(b => b.Status != "applied" && b.Status != "skipped")
            .OrderBy(b => b.CreatedAt).ThenBy(b => b.Sequence)
            .Select(b => new
            {
                b.Id,
                b.TeamId,
                b.SourceInstance,
                b.ChatId,
                b.ThreadId,
                b.Status,
                b.Revision,
                b.Attempts,
                b.Error,
                b.CreatedAt,
                b.Sequence,
                b.NextAttemptAt
            }).Take(1000).ToArrayAsync(ct);
        var queues = batches.GroupBy(b => new { b.TeamId, b.SourceInstance, b.ChatId, b.ThreadId }).Select(g => new
        {
            Key = g.Key,
            HeadBatchId = g.First().Id,
            Blocked = g.First().Status is "failed" or "needs_review" || g.First().NextAttemptAt > now,
            Reason = g.First().Error,
            WaitingBatches = g.Count() - 1
        }).ToArray();
        var outbox = await db.OutboxMessages.AsNoTracking().Where(o => o.PublishedAt == null)
            .OrderBy(o => o.CreatedAt).Select(o => (DateTimeOffset?)o.CreatedAt).FirstOrDefaultAsync(ct);
        var counts = await db.AnalysisBatches.AsNoTracking().GroupBy(b => b.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Attempts = g.Sum(b => b.Attempts) }).ToArrayAsync(ct);
        return new
        {
            Batches = batches,
            Queues = queues,
            StatusCounts = counts,
            OldestBatchAgeSeconds = batches.Length == 0 ? 0 : (now - batches[0].CreatedAt).TotalSeconds,
            OldestOutboxAgeSeconds = outbox == null ? 0 : (now - outbox.Value).TotalSeconds
        };
    }

    public async Task Decide(Guid id, string action, string reason, AnalysisResult? corrected, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 2000) throw new ArgumentException("A reason of 1..2000 characters is required.");
        if (action is not ("retry" or "reanalyse" or "skip" or "correct")) throw new ArgumentException("Unknown batch action.");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var workerLock = await DatabaseSessionLock.Acquire(db, DatabaseSessionLock.Worker, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.AnalysisBatches.SingleAsync(b => b.Id == id, ct);
        if (batch.Status is "applied" or "skipped") throw new InvalidOperationException("Batch is already terminal.");
        Archive(db, batch, action, reason);
        if (action == "skip") batch.Status = "skipped";
        else
        {
            if (action is "reanalyse" or "correct")
            {
                batch.Revision++;
                batch.Input = null;
                batch.Result = null;
                await db.InboxEvents.Where(e => e.BatchId == id)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.ReviewReason, (string?)null), ct);
            }
            batch.Attempts = 0;
            batch.Status = "ready";
            batch.Error = null;
            batch.NextAttemptAt = DateTimeOffset.UtcNow;
            if (action == "correct")
            {
                var input = await CreateInput(db, batch, ct);
                TaskChangeApplier.Apply(input, corrected ?? throw new ArgumentException("Corrected result required."), options.Value.MinimumConfidence);
                batch.Input = AnalysisJson.Write(input);
                batch.Result = AnalysisJson.Write(corrected);
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void Archive(AnalyticsDbContext db, AnalysisBatch batch, string action, string reason) =>
        db.AnalysisRevisions.Add(new AnalysisRevision
        {
            BatchId = batch.Id,
            Revision = batch.Revision,
            Action = action,
            Reason = reason,
            Actor = Environment.UserName,
            Input = batch.Input,
            Result = batch.Result
        });
}
