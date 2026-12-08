using System.Diagnostics;
using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shared.Observability;

namespace AnalyticsService.Processing;

public sealed class AnalysisWorker(IDbContextFactory<AnalyticsDbContext> contextFactory, AnalyticsStore store,
    IMessageBatchAnalyzer analyzer, IOptions<AnalyticsOptions> options, ILogger<AnalysisWorker> logger,
    IProcessingCheckpoint? checkpoint = null, AnalyticsMetrics? metrics = null, ServiceReadiness? readiness = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (readiness is not null) await readiness.WaitForInitialization(stoppingToken);
        readiness?.WorkerStarted(nameof(AnalysisWorker));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var db = await contextFactory.CreateDbContextAsync(stoppingToken);
                    await using var workerLock = await DatabaseSessionLock.TryAcquire(db, DatabaseSessionLock.Worker, stoppingToken);
                    if (workerLock is not null)
                    {
                        await store.RecalculateRisks(db, stoppingToken);
                        await store.BuildBatches(db, stoppingToken);
                        var batch = await store.NextBatch(db, stoppingToken);
                        if (batch is not null) await Process(db, batch, stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    logger.LogError("Analytics iteration failed: {ErrorType}", exception.GetType().Name);
                }
                try { await Task.Delay(TimeSpan.FromSeconds(options.Value.PollSeconds), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally { readiness?.WorkerStopped(nameof(AnalysisWorker)); }
    }

    public async Task Process(AnalyticsDbContext db, PendingAnalysis batch, CancellationToken ct)
    {
        var id = batch.Input.BatchId;
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        using var activity = TeamMemoryTelemetry.StartActivity("analytics.batch.process", ActivityKind.Internal, batch.TraceParent);
        var correlationId = await db.InboxEvents.AsNoTracking().Where(e => e.BatchId == id)
            .OrderBy(e => e.ReceivedAt).ThenBy(e => e.EventId).Select(e => e.CorrelationId).FirstOrDefaultAsync(ct);
        using var correlation = CorrelationContext.Push(correlationId ?? id.ToString("N"));
        activity?.SetTag("analytics.batch.id", id);
        activity?.SetTag("analytics.batch.revision", batch.Input.Revision);
        activity?.SetTag("analytics.batch.attempt", batch.Attempts);
        activity?.SetTag("analytics.batch.messages", batch.Input.Messages.Length);
        activity?.SetTag("analytics.team_id", batch.Input.TeamId);
        activity?.SetTag("analytics.chat_id", batch.Input.ChatId);
        activity?.SetTag("analytics.thread_id", batch.Input.ThreadId);
        try
        {
            if (batch.Result is null && batch.Attempts >= options.Value.MaxAttempts)
            {
                await AnalyticsStore.FailBatch(db, id, "failed", "Maximum attempts reached.", ct);
                outcome = "failed";
                return;
            }
            AnalysisResult result;
            if (batch.Result is not null) result = AnalysisJson.Read<AnalysisResult>(batch.Result);
            else
            {
                await AnalyticsStore.BeginAttempt(db, id, ct);
                metrics?.BeginAttempt();
                result = await analyzer.Analyze(batch.Input, ct);
                checkpoint?.Hit("model_before_save");
                await AnalyticsStore.SaveResult(db, id, result, ct);
                checkpoint?.Hit("model_after_save");
            }
            var applied = AnalysisPlanner.Plan(batch.Input, result, options.Value.MinimumConfidence, options.Value.RiskMultiplier);
            await AnalyticsStore.Apply(db, batch.Input, applied, ct, checkpoint);
            outcome = "applied";
            logger.LogInformation("Applied batch {BatchId} revision {Revision}, team {TeamId}, source {SourceInstance}, chat {ChatId}, thread {ThreadId}, attempt {Attempt}, changes {ChangeCount}, context {ContextCount}, unavailable {UnavailableCount}, truncations {Truncations}",
                id, batch.Input.Revision, batch.Input.TeamId, batch.Input.SourceInstance, batch.Input.ChatId, batch.Input.ThreadId,
                batch.Attempts + (batch.Result is null ? 1 : 0), applied.Changes.Length, batch.Input.ContextMessages.Length,
                batch.Input.ContextMessages.Count(c => c.ContentUnavailable), string.Join(",", batch.Input.Truncations));
            activity?.SetTag("analytics.batch.status", "applied");
            activity?.SetTag("analytics.batch.changes", applied.Changes.Length);
            activity?.SetTag("analytics.batch.deferred_changes", applied.Review?.Changes.Length ?? 0);
            activity?.SetTag("analytics.batch.candidates", applied.Review?.Candidates.Length ?? 0);
            if (applied.Review is not null)
                logger.LogInformation("Batch {BatchId} retained {DeferredCount} changes and {CandidateCount} candidates for signal review",
                    id, applied.Review.Changes.Length, applied.Review.Candidates.Length);
        }
        catch (AnalysisConflictException)
        {
            db.ChangeTracker.Clear();
            await store.Reanalyse(db, id, "state_changed_during_analysis", ct);
            outcome = "reanalyse";
            activity?.SetTag("analytics.batch.status", "reanalyse");
            logger.LogWarning("Reanalysing batch {BatchId}, revision {Revision}", id, batch.Input.Revision);
        }
        catch (LlmDeliveryException exception) when (exception.Permanent)
        {
            db.ChangeTracker.Clear();
            await AnalyticsStore.FailBatch(db, id, "failed", "llm_configuration_or_authorization", ct);
            outcome = "failed";
            activity?.SetTag("analytics.batch.status", "failed");
            activity?.SetTag("analytics.batch.error_type", exception.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, "llm_configuration_or_authorization");
        }
        catch (Exception exception) when (exception is AnalysisValidationException or JsonException)
        {
            db.ChangeTracker.Clear();
            await AnalyticsStore.FailBatch(db, id, "needs_review",
                exception is JsonException ? "invalid_model_json" : exception.Message, ct);
            outcome = "needs_review";
            activity?.SetTag("analytics.batch.status", "needs_review");
            activity?.SetTag("analytics.batch.error_type", exception.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            logger.LogWarning("Batch {BatchId} requires review", id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            var failed = batch.Attempts + 1 >= options.Value.MaxAttempts;
            if (failed)
                await AnalyticsStore.FailBatch(db, id, "failed", "Maximum attempts reached.", ct);
            else
            {
                await AnalyticsStore.RetryBatch(db, id, batch.Attempts + 1, ct);
                if (exception is LlmDeliveryException { RetryAfter: { } delay })
                {
                    var next = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600));
                    await db.AnalysisBatches.Where(b => b.Id == id && b.NextAttemptAt < next)
                        .ExecuteUpdateAsync(u => u.SetProperty(b => b.NextAttemptAt, next), ct);
                }
            }
            activity?.SetTag("analytics.batch.status", failed ? "failed" : "retry");
            outcome = failed ? "failed" : "retry";
            activity?.SetTag("analytics.batch.error_type", exception.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            logger.LogWarning("Batch {BatchId} attempt failed: {ErrorType}", id, exception.GetType().Name);
        }
        finally
        {
            metrics?.CompleteBatch(outcome, Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }
}
