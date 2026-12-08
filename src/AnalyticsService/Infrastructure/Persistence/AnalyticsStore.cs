using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Shared.Contracts.Analytics;
using Shared.Contracts.Telegram;
using Shared.Observability;
using AnalyticsService.Processing;

namespace AnalyticsService.Infrastructure.Persistence;

public sealed partial class AnalyticsStore(IDbContextFactory<AnalyticsDbContext> contextFactory, IOptions<AnalyticsOptions> options,
    IOptions<LlmApiOptions>? llmOptions = null, IProcessingCheckpoint? checkpoint = null)
{
    public async Task Initialize(CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var initializerLock = await DatabaseSessionLock.Acquire(db, DatabaseSessionLock.Initializer, ct);
        // Existing tables keep their data and JSON format; a fresh database is created from the EF model.
        await db.Database.EnsureCreatedAsync(ct);
        await using var upgrade = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(SchemaUpgrade.Sql, ct);
        await upgrade.CommitAsync(ct);
    }

    public Task Accept(TelegramMessageCreated message, CancellationToken ct) => AcceptMessage(message, 0, ct);

    private async Task AcceptMessage(TelegramMessageCreated message, long version, CancellationToken ct, long sourceRevision = 0)
    {
        var dto = TelegramMessageDto.FromEvent(message, options.Value.GetTeamId(message.ChatId));
        dto.Validate();

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var identity = $"{dto.SourceInstance}:{dto.ChatId}:{dto.MessageId}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({identity},0))", ct);
        if (await db.InboxEvents.AnyAsync(e => e.EventId == dto.EventId || (e.SourceInstance == dto.SourceInstance
            && e.ChatId == dto.ChatId && e.MessageId == dto.MessageId && e.MessageVersion == version
            && e.SourceRevision == sourceRevision), ct)) return;
        var previous = await db.InboxEvents.Where(e => e.SourceInstance == dto.SourceInstance
            && e.ChatId == dto.ChatId && e.MessageId == dto.MessageId).ToArrayAsync(ct);
        var reason = dto.OccurredAt > DateTimeOffset.UtcNow.AddMinutes(options.Value.FutureClockSkewMinutes)
            ? "source_clock_in_future" : null;
        if (await (from e in db.InboxEvents
                   join b in db.AnalysisBatches on e.BatchId equals b.Id
                   where e.TeamId == dto.TeamId && e.SourceInstance == dto.SourceInstance && e.ChatId == dto.ChatId
                       && e.ThreadId == dto.ThreadId && e.OccurredAt > dto.OccurredAt && b.Status == "applied"
                   select e.EventId).AnyAsync(ct)) reason ??= "late_message_requires_review";
        var oldBatches = previous.Where(e => e.BatchId != null).Select(e => e.BatchId!.Value).ToArray();
        if (version > 0 && await db.AnalysisBatches.AnyAsync(b => oldBatches.Contains(b.Id) && b.Status == "applied", ct))
            reason ??= "edited_message_requires_review";
        db.InboxEvents.Add(new InboxEvent
        {
            EventId = dto.EventId,
            MessageVersion = version,
            SourceRevision = sourceRevision,
            Superseded = previous.Any(e => e.MessageVersion > version || (e.MessageVersion == version && e.SourceRevision > sourceRevision)),
            ReviewReason = reason,
            SourceInstance = dto.SourceInstance,
            ChatId = dto.ChatId,
            MessageId = dto.MessageId,
            ThreadId = dto.ThreadId,
            TeamId = dto.TeamId!,
            EmployeeId = dto.SenderId!.Value,
            Author = dto.SenderUsername,
            Text = dto.Text,
            OccurredAt = dto.OccurredAt,
            CorrelationId = CorrelationContext.Current ?? dto.CorrelationId,
            Payload = JsonSerializer.Serialize(message),
            TraceParent = TeamMemoryTelemetry.CurrentTraceParent
        });
        foreach (var old in previous.Where(e => e.MessageVersion < version
            || (e.MessageVersion == version && e.SourceRevision < sourceRevision))) old.Superseded = true;
        await db.SaveChangesAsync(ct);
        checkpoint?.Hit("inbox_before_commit");
        await transaction.CommitAsync(ct);
        checkpoint?.Hit("inbox_after_commit");
    }

    public async Task AcceptEdit(TelegramMessageEdited message, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var original = await db.InboxEvents.AsNoTracking()
            .Where(e => e.SourceInstance == message.SourceInstance && e.ChatId == message.ChatId && e.MessageId == message.MessageId)
            .OrderByDescending(e => e.MessageVersion).ThenByDescending(e => e.SourceRevision).FirstOrDefaultAsync(ct);
        await AcceptMessage(new TelegramMessageCreated
        {
            EventId = message.EventId,
            Source = message.Source,
            SourceInstance = message.SourceInstance,
            CorrelationId = message.CorrelationId,
            ChatId = message.ChatId,
            MessageId = message.MessageId,
            SenderId = message.SenderId ?? original?.EmployeeId,
            SenderUsername = message.EditedByUsername,
            Text = message.NewText,
            SenderAliases = message.SenderAliases is { Length: > 0 } ? message.SenderAliases
                : original is null ? [] : ReplyContextBuilder.ReadEvent(original).SenderAliases ?? [],
            ThreadId = message.ThreadId ?? original?.ThreadId,
            ReplyToMessageId = message.ReplyToMessageId ?? (original is null ? null : ReplyContextBuilder.ReadEvent(original).ReplyToMessageId),
            ReplyToMessage = message.ReplyToMessage,
            OccurredAt = message.OccurredAt
        }, Math.Max(1, message.OccurredAt.ToUnixTimeMilliseconds()), ct, message.SourceUpdateId ?? 0);
    }

    public async Task BuildBatches(AnalyticsDbContext db, CancellationToken ct)
    {
        var settings = options.Value;
        var now = DateTimeOffset.UtcNow;
        var idleBefore = now.AddSeconds(-settings.IdleSeconds);
        var waitingBefore = now.AddSeconds(-settings.MaxWaitSeconds);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var groups = await db.InboxEvents.Where(e => e.BatchId == null && !e.Superseded)
            .GroupBy(e => new { e.TeamId, e.SourceInstance, e.ChatId, e.ThreadId })
            .Where(g => g.Max(e => e.ReceivedAt) <= idleBefore
                || g.Min(e => e.ReceivedAt) <= waitingBefore || g.Count() >= settings.MaxMessages)
            .OrderBy(g => g.Min(e => e.ReceivedAt))
            .Select(g => g.Key).Take(20).ToListAsync(ct);

        foreach (var group in groups)
        {
            var batch = new AnalysisBatch
            {
                TeamId = group.TeamId,
                SourceInstance = group.SourceInstance,
                ChatId = group.ChatId,
                ThreadId = group.ThreadId
            };
            var messages = await db.InboxEvents.Where(e => e.BatchId == null && !e.Superseded && e.TeamId == group.TeamId
                    && e.SourceInstance == group.SourceInstance && e.ChatId == group.ChatId && e.ThreadId == group.ThreadId)
                .OrderBy(e => e.ReceivedAt).ThenBy(e => e.EventId).Take(settings.MaxMessages).ToListAsync(ct);
            batch.TraceParent = messages.FirstOrDefault(m => m.TraceParent is not null)?.TraceParent;
            db.AnalysisBatches.Add(batch);
            foreach (var message in messages) message.BatchId = batch.Id;
        }
        await db.SaveChangesAsync(ct);
        checkpoint?.Hit("batch_before_commit");
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    public async Task<PendingAnalysis?> NextBatch(AnalyticsDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var batch = await db.AnalysisBatches.AsNoTracking()
            .Where(b => b.Status == "ready" && b.NextAttemptAt <= now
                && !db.AnalysisBatches.Any(older => older.TeamId == b.TeamId && older.SourceInstance == b.SourceInstance
                    && older.ChatId == b.ChatId && older.ThreadId == b.ThreadId
                    && older.Status != "applied" && older.Status != "skipped"
                    && (older.CreatedAt < b.CreatedAt || (older.CreatedAt == b.CreatedAt && older.Sequence < b.Sequence))))
            .OrderBy(b => b.CreatedAt).ThenBy(b => b.Sequence).FirstOrDefaultAsync(ct);
        if (batch is null) return null;
        if (batch.Input is not null)
            return new(AnalysisJson.Read<AnalysisInput>(batch.Input), batch.Result, batch.Attempts, batch.TraceParent);

        try
        {
            var input = await CreateInput(db, batch, ct);
            if (input.Messages.Length == 0)
            {
                await FailBatch(db, batch.Id, "skipped", "All messages superseded.", ct);
                return null;
            }
            var json = AnalysisJson.Write(input);
            await db.AnalysisBatches.Where(b => b.Id == batch.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(b => b.Input, json), ct);
            return new(input, null, batch.Attempts, batch.TraceParent);
        }
        catch (AnalysisValidationException exception)
        {
            await FailBatch(db, batch.Id, "needs_review", exception.Message, ct);
            return null;
        }
    }

    public static Task<int> BeginAttempt(AnalyticsDbContext db, Guid id, CancellationToken ct) =>
        db.AnalysisBatches.Where(b => b.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(b => b.Attempts, b => b.Attempts + 1), ct);

    public static Task<int> SaveResult(AnalyticsDbContext db, Guid id, AnalysisResult result, CancellationToken ct)
    {
        var json = AnalysisJson.Write(result);
        return db.AnalysisBatches.Where(b => b.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(b => b.Result, json), ct);
    }

    public static async Task Apply(AnalyticsDbContext db, AnalysisInput input, AppliedAnalysis result, CancellationToken ct,
        IProcessingCheckpoint? checkpoint = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.AnalysisBatches.SingleAsync(b => b.Id == input.BatchId, ct);
        if (batch.Status != "ready") return;
        if (batch.Revision != input.Revision) throw new AnalysisConflictException("Input revision changed.");
        var evidenceIds = input.Messages.Select(m => m.EventId)
            .Concat(input.ContextMessages.Where(m => m.EventId != null).Select(m => m.EventId!.Value)).Distinct().ToArray();
        var evidenceRows = await db.InboxEvents.AsNoTracking().Where(e => evidenceIds.Contains(e.EventId))
            .OrderBy(e => e.SourceInstance).ThenBy(e => e.ChatId).ThenBy(e => e.MessageId).ToArrayAsync(ct);
        foreach (var row in evidenceRows.DistinctBy(e => new { e.SourceInstance, e.ChatId, e.MessageId }))
        {
            var identity = $"{row.SourceInstance}:{row.ChatId}:{row.MessageId}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({identity},0))", ct);
        }
        if (await db.InboxEvents.AnyAsync(e => evidenceIds.Contains(e.EventId) && e.Superseded, ct))
            throw new AnalysisConflictException("Message was edited during analysis.");

        foreach (var task in result.Tasks)
        {
            var entity = new TaskEntity
            {
                Id = task.Id,
                TeamId = task.TeamId,
                EmployeeId = task.EmployeeId,
                Version = task.Version,
                State = AnalysisJson.Write(task)
            };
            if (input.Tasks.SingleOrDefault(t => t.Id == task.Id) is { } original)
            {
                var entry = db.Tasks.Attach(entity);
                entry.Property(t => t.State).IsModified = true;
                entry.Property(t => t.EmployeeId).IsModified = true;
                entry.Property(t => t.Version).IsModified = true;
                entry.Property(t => t.Version).OriginalValue = original.Version;
            }
            else db.Tasks.Add(entity);
        }
        db.TaskChanges.AddRange(result.Changes.Select(change => new TaskChange
        {
            TaskId = change.Task.Id,
            BatchId = input.BatchId,
            ChangeRef = change.Change.ChangeRef,
            Action = change.Change.Action,
            Payload = AnalysisJson.Write(change.Change),
            EffectiveAt = change.EffectiveAt.ToUniversalTime()
        }));
        foreach (var message in result.Events)
            Enqueue(db, message with { CorrelationId = CorrelationContext.Current ?? message.CorrelationId });
        batch.Status = "applied";
        batch.Review = result.Review is null ? null : AnalysisJson.Write(result.Review);
        batch.Error = null;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw new AnalysisConflictException("Task version or batch status changed since analysis.");
        }
        checkpoint?.Hit("apply_before_commit");
        await transaction.CommitAsync(ct);
        checkpoint?.Hit("apply_after_commit");
        db.ChangeTracker.Clear();
    }

    public static Task<int> FailBatch(AnalyticsDbContext db, Guid id, string status, string error, CancellationToken ct) =>
        db.AnalysisBatches.Where(b => b.Id == id && b.Status == "ready")
            .ExecuteUpdateAsync(update => update.SetProperty(b => b.Status, status).SetProperty(b => b.Error, error), ct);

    public static Task<int> RetryBatch(AnalyticsDbContext db, Guid id, int attempt, CancellationToken ct)
    {
        var nextAttempt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(300, Math.Pow(2, Math.Clamp(attempt, 0, 6)) * 5));
        return db.AnalysisBatches.Where(b => b.Id == id && b.Status == "ready").ExecuteUpdateAsync(update => update
            .SetProperty(b => b.NextAttemptAt, nextAttempt).SetProperty(b => b.Error, "Analysis attempt failed"), ct);
    }

    public async Task RecalculateRisks(AnalyticsDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var entity in await db.Tasks.Where(t => !t.Archived).ToListAsync(ct))
        {
            var task = AnalysisJson.Read<TrackedTask>(entity.State);
            var atRisk = TaskChangeApplier.IsAtRisk(task, now, options.Value.RiskMultiplier);
            if (atRisk == task.AtRisk) continue;
            task.AtRisk = atRisk;
            task.Version++;
            entity.State = AnalysisJson.Write(task);
            entity.Version = task.Version;
            db.TaskChanges.Add(new TaskChange
            {
                TaskId = task.Id,
                ChangeRef = $"risk-{task.Version}",
                Action = "set_risk",
                Payload = AnalysisJson.Write(new { atRisk }),
                EffectiveAt = now
            });
            if (atRisk) Enqueue(db, new TaskAtRisk
            {
                Source = "analytics",
                CorrelationId = task.Id.ToString(),
                TeamId = task.TeamId,
                TaskId = task.Id,
                Title = task.Title,
                EmployeeId = task.EmployeeId,
                Description = TaskChangeApplier.DescribeRisk(task, options.Value.RiskMultiplier),
                EvidenceEventIds = []
            });
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static void Enqueue(AnalyticsDbContext db, TaskAnalyticsEvent message) =>
        db.OutboxMessages.Add(new OutboxMessage
        {
            EventId = message.EventId,
            EventType = message.GetType().Name,
            Payload = JsonSerializer.Serialize(message, message.GetType()),
            TraceParent = TeamMemoryTelemetry.CurrentTraceParent
        });
}

public sealed record PendingAnalysis(AnalysisInput Input, string? Result, int Attempts, string? TraceParent = null);
