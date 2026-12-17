using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using AnalyticsService.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Contracts.Analytics;
using Shared.Contracts.Telegram;

internal static class SignalPersistenceChecks
{
    public static async Task Run(IDbContextFactory<AnalyticsDbContext> factory)
    {
        var ct = CancellationToken.None;
        const long chat = -77122;
        const string teamId = "-77122";
        var settings = Options.Create(new AnalyticsOptions { MaxMessages = 1 });
        var store = new AnalyticsStore(factory, settings);
        await store.Accept(new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "signal-check-1",
            SourceInstance = "signal-checks",
            ChatId = chat,
            MessageId = 1,
            SenderId = 7,
            SenderUsername = "dev",
            Text = "Возьму экспорт. API может сорвать релиз. Ещё обсуждаем отчёт."
        }, ct);
        await using var db = factory.CreateDbContext();
        await store.BuildBatches(db, ct);
        var pending = await store.NextBatch(db, ct) ?? throw new InvalidOperationException("Missing signal batch.");
        var evidence = pending.Input.Messages.Select(m => m.EventId).ToArray();
        var create = new AnalysisChange
        {
            ChangeRef = "create",
            Action = "create_task",
            NewTaskRef = "export",
            EmployeeId = 7,
            Title = "Экспорт",
            Confidence = .99,
            EvidenceEventIds = evidence
        };
        var result = new AnalysisResult
        {
            SchemaVersion = 2,
            Ambiguities = [],
            Changes = [create, create with { ChangeRef = "uncertain", NewTaskRef = "report", Title = "Отчёт", Confidence = .6 },
                new() { ChangeRef = "risk", Action = "add_risk", NewTaskRef = "export", Description = "API может сорвать релиз",
                    Confidence = .99, EvidenceEventIds = evidence }],
            Candidates = [new() { Kind = "task", Description = "Проверить отчёт", Reason = "Неизвестен исполнитель", EvidenceEventIds = evidence }]
        };
        var analyzer = new StubAnalyzer(result);
        var worker = new AnalysisWorker(factory, store, analyzer, settings, NullLogger<AnalysisWorker>.Instance);
        await worker.Process(db, pending, ct);
        var batch = await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == pending.Input.BatchId, ct);
        Assert(batch.Status == "applied" && batch.Review != null, "Partial result/review was not committed.");
        var review = AnalysisJson.Read<DeferredAnalysis>(batch.Review!);
        Assert(review.Changes.Length == 1 && review.Candidates.Length == 1, "Deferred signals were lost.");
        Assert(await db.Tasks.CountAsync(t => t.TeamId == teamId, ct) == 1, "Deferred creation was applied.");
        await store.RecalculateRisks(db, ct);
        var task = AnalysisJson.Read<TrackedTask>((await db.Tasks.AsNoTracking().SingleAsync(t => t.TeamId == teamId, ct)).State);
        Assert(task.AtRisk && task.Risks.Count == 1, "Semantic risk was erased by periodic recalculation.");
        var riskPayloads = await db.OutboxMessages.AsNoTracking().Where(o => o.EventType == nameof(TaskAtRisk))
            .Select(o => o.Payload).ToArrayAsync(ct);
        Assert(riskPayloads.Count(payload => JsonSerializer.Deserialize<TaskAtRisk>(payload)!.TaskId == task.Id) == 1,
            "Risk alert missing or duplicated.");
        // Reprocessing an applied result cannot duplicate task changes, signals or events.
        await worker.Process(db, pending with { Result = AnalysisJson.Write(result) }, ct);
        Assert(await db.TaskChanges.CountAsync(c => c.BatchId == batch.Id, ct) == 2, "Applied batch replayed.");

        await store.Accept(new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "signal-check-2",
            SourceInstance = "signal-checks",
            ChatId = chat,
            MessageId = 2,
            SenderId = 7,
            SenderUsername = "dev",
            Text = "Следующий отчёт"
        }, ct);
        await store.BuildBatches(db, ct);
        var next = await store.NextBatch(db, ct);
        Assert(next != null && next.Input.BatchId != batch.Id, "Signal review blocked subsequent discussion.");
        analyzer.Result = new() { SchemaVersion = 2, Changes = [], Ambiguities = [] };
        await worker.Process(db, next!, ct);

        await store.DecideSignals(batch.Id, "correct", "Подтверждён исполнитель отчёта", new()
        {
            SchemaVersion = 2,
            Ambiguities = [],
            Changes = [create with { ChangeRef = "confirmed", NewTaskRef = "report", Title = "Отчёт" }]
        }, ct);
        var correction = await store.NextBatch(db, ct) ?? throw new InvalidOperationException("Missing signal correction.");
        await worker.Process(db, correction, ct);
        Assert(await db.Tasks.CountAsync(t => t.TeamId == teamId, ct) == 2, "Signal correction was not applied exactly once.");
        Assert(await db.AnalysisRevisions.AnyAsync(r => r.BatchId == batch.Id && r.Action == "signals_correct", ct), "Decision audit missing.");
        Assert((await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == batch.Id, ct)).Review == null, "Resolved review still pending.");
        // A confirmed correction must not be sent back to the model after a version conflict.
        var guarded = new AnalysisBatch
        {
            TeamId = teamId,
            SourceInstance = "signal-checks",
            ChatId = chat,
            EvidenceBatchId = batch.Id,
            Result = AnalysisJson.Write(result)
        };
        db.AnalysisBatches.Add(guarded);
        await db.SaveChangesAsync(ct);
        await store.Reanalyse(db, guarded.Id, "state conflict", ct);
        var quarantined = await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == guarded.Id, ct);
        Assert(quarantined.Status == "needs_review" && quarantined.Error == "signal_correction_state_changed"
            && quarantined.Result != null, "Confirmed correction was silently regenerated.");
        await store.Decide(guarded.Id, "skip", "Проверено ограничение конфликта исправления", null, ct);
        Console.WriteLine("PASS: signal review persistence, independent application, queue progress, semantic risk and audited correction");
    }

    private sealed class StubAnalyzer(AnalysisResult result) : IMessageBatchAnalyzer
    {
        public AnalysisResult Result { get; set; } = result;
        public Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken cancellationToken) => Task.FromResult(Result);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
