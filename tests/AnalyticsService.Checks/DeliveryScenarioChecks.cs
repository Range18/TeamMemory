using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using AnalyticsService.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Contracts.Telegram;

internal static class DeliveryScenarioChecks
{
    public static async Task Run(IDbContextFactory<AnalyticsDbContext> factory)
    {
        var ct = CancellationToken.None;
        var settings = Options.Create(new AnalyticsOptions { MaxMessages = 1 });
        var store = new AnalyticsStore(factory, settings);
        await ClearQueues();
        await CheckQueueOrder();
        await CheckContextAndRevisions();
        await CheckEdits();
        await CheckCrashBoundaries();
        await CheckModelRecovery("model_before_save", 2);
        await CheckModelRecovery("model_after_save", 1);
        await CheckInFlightArrival();
        await CheckWorkerFailures();
        await CheckContextSelection();
        Console.WriteLine("PASS: ordered queues, context/history, revisions, edits, late messages and crash recovery");

        async Task ClearQueues()
        {
            await using var db = factory.CreateDbContext();
            await db.AnalysisBatches.Where(b => b.Status != "applied" && b.Status != "skipped")
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, "skipped"), ct);
        }

        async Task<PendingAnalysis> Next()
        {
            await using var db = factory.CreateDbContext();
            return await store.NextBatch(db, ct) ?? throw new InvalidOperationException("Expected ready batch.");
        }

        async Task Enqueue(TelegramMessageCreated message, AnalyticsStore? target = null)
        {
            await (target ?? store).Accept(message, ct);
            await using var db = factory.CreateDbContext();
            await (target ?? store).BuildBatches(db, ct);
        }

        async Task CheckQueueOrder()
        {
            await Enqueue(Message(-1001, 1));
            var first = await Next();
            await Enqueue(Message(-1001, 2));
            await Enqueue(Message(-1002, 1));
            await using var db = factory.CreateDbContext();
            await AnalyticsStore.RetryBatch(db, first.Input.BatchId, 1, ct);
            Assert((await Next()).Input.ChatId == -1002, "Delayed batch was overtaken within its queue or blocked another queue.");
            await AnalyticsStore.FailBatch(db, first.Input.BatchId, "needs_review", "test", ct);
            Assert((await Next()).Input.ChatId == -1002, "Review batch did not block its queue.");
            await store.Decide(first.Input.BatchId, "skip", "test explicit skip", null, ct);
            var released = await Next();
            Assert(released.Input.ChatId == -1001 && released.Input.Messages.Single().MessageId == 2, "Skip did not release queue.");
            Assert(await db.AnalysisRevisions.AnyAsync(r => r.BatchId == first.Input.BatchId && r.Action == "skip", ct), "Decision has no audit.");
            await ClearQueues();
        }

        async Task CheckContextAndRevisions()
        {
            var firstMessage = Message(-1003, 1) with { Text = "Fix authentication", OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2) };
            await Enqueue(firstMessage);
            var first = await Next();
            var result = Creation(first.Input);
            await using (var db = factory.CreateDbContext())
                await AnalyticsStore.Apply(db, first.Input, TaskChangeApplier.Apply(first.Input, result, .85), ct);
            await Enqueue(Message(-1003, 2) with { SenderId = 9, Text = "Done" });
            var second = await Next();
            Assert(second.Input.ContextMessages.Any(c => c.EventId == firstMessage.EventId
                    && c.Reasons.Contains("recent") && c.Reasons.Contains("history") && c.TaskIds.Length == 1),
                "Recent/history context missing.");
            Assert(second.Input.TaskHistory.Any(h => h.Action == "create_task") && second.Input.Tasks.Length == 1,
                "Continuation missed task history/other author's task.");
            await using (var db = factory.CreateDbContext())
            {
                var entity = await db.Tasks.SingleAsync(t => t.Id == second.Input.Tasks[0].Id, ct);
                var task = AnalysisJson.Read<TrackedTask>(entity.State);
                task.Version++;
                entity.Version = task.Version;
                entity.State = AnalysisJson.Write(task);
                await db.SaveChangesAsync(ct);
                var done = Completion(second.Input);
                await AnalyticsStore.SaveResult(db, second.Input.BatchId, done, ct);
            }
            var resumed = await Next();
            var noCall = new CountingAnalyzer();
            using (var worker = new AnalysisWorker(factory, store, noCall, settings, NullLogger<AnalysisWorker>.Instance))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, resumed, ct);
            Assert(noCall.Calls == 0, "Saved model result was requested again.");
            var fresh = await Next();
            Assert(fresh.Input.Revision == 2 && fresh.Input.Tasks[0].Version > second.Input.Tasks[0].Version,
                "Conflict did not refresh input revision.");
            await using (var db = factory.CreateDbContext())
                Assert(await db.AnalysisRevisions.AnyAsync(r => r.BatchId == second.Input.BatchId && r.Input != null && r.Result != null, ct),
                    "Previous revision was not archived.");
            await store.Decide(fresh.Input.BatchId, "correct", "confirmed completion", Completion(fresh.Input), ct);
            var corrected = await Next();
            using (var worker = new AnalysisWorker(factory, store, noCall, settings, NullLogger<AnalysisWorker>.Instance))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, corrected, ct);
            Assert(noCall.Calls == 0, "Corrected result called LLM.");
            await Enqueue(Message(-1003, 3) with { OccurredAt = firstMessage.OccurredAt.AddSeconds(-1) });
            await using (var db = factory.CreateDbContext())
            {
                Assert(await store.NextBatch(db, ct) is null, "Late message silently applied.");
                Assert(await db.AnalysisBatches.AnyAsync(b => b.ChatId == -1003 && b.Status == "needs_review"
                    && b.Error == "late_message_requires_review", ct), "Late delivery lacks review reason.");
            }
            await ClearQueues();
        }

        async Task CheckEdits()
        {
            var original = Message(-1004, 1) with { OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-2) };
            var edit = new TelegramMessageEdited
            {
                Source = "telegram",
                CorrelationId = "edit",
                ChatId = -1004,
                MessageId = 1,
                SenderId = 7,
                EditedByUsername = "dev",
                NewText = "Latest text",
                OccurredAt = original.OccurredAt.AddMinutes(1)
            };
            await store.AcceptEdit(edit, ct);
            await store.Accept(original, ct);
            await store.AcceptEdit(edit, ct);
            var sameSecondNewer = edit with { EventId = Guid.NewGuid(), SourceUpdateId = 200, NewText = "Latest text" };
            await store.AcceptEdit(sameSecondNewer, ct);
            await store.AcceptEdit(edit with { EventId = Guid.NewGuid(), SourceUpdateId = 199, NewText = "Stale same-second text" }, ct);
            await using (var db = factory.CreateDbContext())
            {
                await store.BuildBatches(db, ct);
                Assert(await db.InboxEvents.CountAsync(e => e.ChatId == -1004, ct) == 4, "Duplicate edit or same-second revisions were lost.");
            }
            var latest = await Next();
            Assert(latest.Input.Messages.Single().Text == "Latest text", "Creation overwrote newer edit.");
            await using (var db = factory.CreateDbContext())
                await AnalyticsStore.Apply(db, latest.Input, TaskChangeApplier.Apply(latest.Input, Creation(latest.Input), .85), ct);
            await store.AcceptEdit(edit with { EventId = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow }, ct);
            await using (var db = factory.CreateDbContext())
            {
                await store.BuildBatches(db, ct);
                Assert(await store.NextBatch(db, ct) is null, "Edit of applied evidence bypassed review.");
                Assert(await db.AnalysisBatches.AnyAsync(b => b.ChatId == -1004 && b.Error == "edited_message_requires_review", ct),
                    "Edit review reason missing.");
            }
            await Enqueue(Message(-1005, 1) with { OccurredAt = DateTimeOffset.UtcNow.AddHours(1) });
            await using (var db = factory.CreateDbContext())
            {
                Assert(await store.NextBatch(db, ct) is null, "Future clock event was analysed.");
                Assert(await db.AnalysisBatches.AnyAsync(b => b.ChatId == -1005 && b.Error == "source_clock_in_future", ct), "Clock review missing.");
            }
            await ClearQueues();
        }

        async Task CheckCrashBoundaries()
        {
            var before = new AnalyticsStore(factory, settings, checkpoint: new FailOnce("inbox_before_commit"));
            var after = new AnalyticsStore(factory, settings, checkpoint: new FailOnce("inbox_after_commit"));
            var message = Message(-1006, 1);
            await Crashes(() => before.Accept(message, ct));
            await using (var db = factory.CreateDbContext()) Assert(!await db.InboxEvents.AnyAsync(e => e.EventId == message.EventId, ct), "Inbox commit was partial.");
            await Crashes(() => after.Accept(message, ct));
            await store.Accept(message, ct);
            var failingBuild = new AnalyticsStore(factory, settings, checkpoint: new FailOnce("batch_before_commit"));
            await using (var db = factory.CreateDbContext()) await Crashes(() => failingBuild.BuildBatches(db, ct));
            await using (var db = factory.CreateDbContext())
            {
                Assert((await db.InboxEvents.SingleAsync(e => e.EventId == message.EventId, ct)).BatchId == null, "Batch transaction leaked assignment.");
                await store.BuildBatches(db, ct);
            }
            var pending = await Next();
            var applied = TaskChangeApplier.Apply(pending.Input, Creation(pending.Input), .85);
            await using (var db = factory.CreateDbContext()) await Crashes(() => AnalyticsStore.Apply(db, pending.Input, applied, ct, new FailOnce("apply_before_commit")));
            await using (var db = factory.CreateDbContext()) Assert(!await db.Tasks.AnyAsync(t => t.Id == applied.Tasks[0].Id, ct), "Apply transaction leaked task.");
            await using (var db = factory.CreateDbContext()) await Crashes(() => AnalyticsStore.Apply(db, pending.Input, applied, ct, new FailOnce("apply_after_commit")));
            await using (var db = factory.CreateDbContext())
            {
                await AnalyticsStore.Apply(db, pending.Input, applied, ct);
                Assert(await db.TaskChanges.CountAsync(c => c.TaskId == applied.Tasks[0].Id, ct) == 1, "Post-commit restart duplicated history.");
                Assert(await db.InboxEvents.CountAsync(e => e.EventId == message.EventId, ct) == 1, "Post-commit inbox retry duplicated message.");
            }
        }

        async Task CheckModelRecovery(string stage, int expectedCalls)
        {
            await Enqueue(Message(stage == "model_before_save" ? -1007 : -1008, 1));
            var pending = await Next();
            var analyzer = new CountingAnalyzer();
            using (var worker = new AnalysisWorker(factory, store, analyzer, settings, NullLogger<AnalysisWorker>.Instance, new FailOnce(stage)))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, pending, ct);
            await using (var db = factory.CreateDbContext())
                await db.AnalysisBatches.Where(b => b.Id == pending.Input.BatchId)
                    .ExecuteUpdateAsync(u => u.SetProperty(b => b.NextAttemptAt, DateTimeOffset.UtcNow), ct);
            var resumed = await Next();
            using (var worker = new AnalysisWorker(factory, store, analyzer, settings, NullLogger<AnalysisWorker>.Instance))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, resumed, ct);
            Assert(analyzer.Calls == expectedCalls, "Wrong model recovery boundary.");
        }

        async Task CheckInFlightArrival()
        {
            await Enqueue(Message(-1011, 1));
            var pending = await Next();
            var frozen = AnalysisJson.Write(pending.Input);
            var analyzer = new CallbackAnalyzer(async () => await Enqueue(Message(-1011, 2)));
            using (var worker = new AnalysisWorker(factory, store, analyzer, settings, NullLogger<AnalysisWorker>.Instance))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, pending, ct);
            var next = await Next();
            Assert(next.Input.Messages.Length == 1 && next.Input.Messages[0].MessageId == 2, "In-flight arrival leaked into sent batch or was lost.");
            await using (var db = factory.CreateDbContext())
            {
                // The column is jsonb, so PostgreSQL reorders keys and reformats the text.
                // Compare through the same serializer to check the saved snapshot semantically.
                var stored = (await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == pending.Input.BatchId, ct)).Input;
                Assert(AnalysisJson.Write(AnalysisJson.Read<AnalysisInput>(stored!)) == frozen,
                    "Saved input changed after arrival.");
            }
            await ClearQueues();
        }

        async Task CheckContextSelection()
        {
            var time = DateTimeOffset.UtcNow.AddMinutes(-5);
            for (var id = 1; id <= 3; id++)
                await Enqueue(Message(-1016, id) with { OccurredAt = time.AddSeconds(id), ReplyToMessageId = id == 1 ? 3 : id - 1 });
            await Enqueue(Message(-1016, 99) with { OccurredAt = DateTimeOffset.UtcNow });
            await ClearQueues();
            await Enqueue(Message(-1016, 4) with { OccurredAt = time.AddMinutes(1), ReplyToMessageId = 3 });
            var chain = await Next();
            Assert(chain.Input.ContextMessages.Count(c => c.Reasons.Contains("reply")) == 3, "Reply depth or cycle protection failed.");
            Assert(!chain.Input.ContextMessages.Any(c => c.MessageId == 99), "Future context leaked into an older message.");
            Assert(chain.Input.ContextMessages.Select(c => c.MessageId).Distinct().Count() == chain.Input.ContextMessages.Length,
                "Recent and reply context duplicated messages.");
            await ClearQueues();
            var limited = new AnalyticsStore(factory, Options.Create(new AnalyticsOptions { MaxMessages = 3 }));
            foreach (var id in new long[] { 111, 109, 110, 112 }) await limited.Accept(Message(-1017, id) with { OccurredAt = time }, ct);
            await using (var db = factory.CreateDbContext()) await limited.BuildBatches(db, ct);
            var ordered = await Next();
            Assert(ordered.Input.Messages.Select(m => m.MessageId).SequenceEqual(new long[] { 109, 110, 111 }),
                "Source order with equal timestamps is unstable.");
            await using (var db = factory.CreateDbContext())
            {
                Assert(await db.InboxEvents.CountAsync(e => e.ChatId == -1017 && e.BatchId == null, ct) == 1, "Message limit lost the remainder.");
                await store.BuildBatches(db, ct);
            }
            await ClearQueues();
        }

        async Task CheckWorkerFailures()
        {
            foreach (var permanent in new[] { false, true })
            {
                await Enqueue(Message(permanent ? -1013 : -1012, 1));
                var pending = await Next();
                var failing = new CallbackAnalyzer(() => throw new LlmDeliveryException(permanent
                    ? System.Net.HttpStatusCode.Unauthorized : System.Net.HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(2)));
                using (var worker = new AnalysisWorker(factory, store, failing, settings, NullLogger<AnalysisWorker>.Instance))
                await using (var db = factory.CreateDbContext()) await worker.Process(db, pending, ct);
                await using (var db = factory.CreateDbContext())
                {
                    var batch = await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == pending.Input.BatchId, ct);
                    Assert(permanent ? batch.Status == "failed" : batch.Status == "ready" && batch.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(110),
                        "Permanent HTTP error or Retry-After policy failed.");
                }
                await ClearQueues();
            }
            await Enqueue(Message(-1014, 1));
            var exhausted = await Next();
            var noCall = new CountingAnalyzer();
            using (var worker = new AnalysisWorker(factory, store, noCall, settings, NullLogger<AnalysisWorker>.Instance))
            await using (var db = factory.CreateDbContext()) await worker.Process(db, exhausted with { Attempts = settings.Value.MaxAttempts }, ct);
            Assert(noCall.Calls == 0, "Exhausted batch called LLM.");
            await using (var db = factory.CreateDbContext())
                Assert((await db.AnalysisBatches.SingleAsync(b => b.Id == exhausted.Input.BatchId, ct)).Status == "failed", "Attempt limit not terminal.");
            await ClearQueues();
            await Enqueue(Message(-1015, 1));
            var conflict = await Next();
            await using (var db = factory.CreateDbContext())
            {
                for (var i = 0; i <= settings.Value.MaxReanalyses; i++) await store.Reanalyse(db, conflict.Input.BatchId, "test", ct);
                Assert((await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.Id == conflict.Input.BatchId, ct)).Status == "needs_review",
                    "Repeated conflicts can loop forever.");
            }
            await ClearQueues();
        }
    }

    private static TelegramMessageCreated Message(long chat, long id) => new()
    {
        Source = "telegram",
        CorrelationId = "delivery-check",
        ChatId = chat,
        MessageId = id,
        SenderId = 7,
        SenderUsername = "dev",
        Text = "Work update"
    };
    private static AnalysisResult Creation(AnalysisInput input) => new()
    {
        SchemaVersion = 1,
        Ambiguities = [],
        Changes = [new()
        {
            ChangeRef = "create", Action = "create_task", NewTaskRef = "new", EmployeeId = input.Messages[0].EmployeeId,
            Title = "Task", Confidence = 1, EvidenceEventIds = [input.Messages[0].EventId]
        }]
    };
    private static AnalysisResult Completion(AnalysisInput input) => new()
    {
        SchemaVersion = 1,
        Ambiguities = [],
        Changes = [new()
        {
            ChangeRef = "done", Action = "set_status", TaskId = input.Tasks[0].Id, Status = "done",
            Confidence = 1, EvidenceEventIds = [input.Messages[0].EventId]
        }]
    };
    private static async Task Crashes(Func<Task> action)
    {
        try { await action(); } catch (InjectedFailure) { return; }
        throw new InvalidOperationException("Failure checkpoint was not reached.");
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    internal sealed class InjectedFailure : Exception;
    internal sealed class FailOnce(string target) : IProcessingCheckpoint
    {
        private bool fired;
        public void Hit(string stage) { if (!fired && stage == target) { fired = true; throw new InjectedFailure(); } }
    }
    private sealed class CountingAnalyzer : IMessageBatchAnalyzer
    {
        public int Calls { get; private set; }
        public Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken ct)
        { Calls++; return Task.FromResult(new AnalysisResult { SchemaVersion = 1, Changes = [], Ambiguities = [] }); }
    }
    private sealed class CallbackAnalyzer(Func<Task> callback) : IMessageBatchAnalyzer
    {
        public async Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken ct)
        { await callback(); return new() { SchemaVersion = 1, Changes = [], Ambiguities = [] }; }
    }
}
