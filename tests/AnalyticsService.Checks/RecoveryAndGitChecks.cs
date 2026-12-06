using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using AnalyticsService.Processing;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Contracts.Analytics;
using Shared.Contracts.Git;
using Shared.Contracts.Telegram;

internal static class RecoveryAndGitChecks
{
    public static async Task Run(IDbContextFactory<AnalyticsDbContext> factory)
    {
        var ct = CancellationToken.None;
        var settings = Options.Create(new AnalyticsOptions
        {
            MaxMessages = 1,
            RepositoryTeams = new() { ["acme/app"] = "-1100" }
        });
        var store = new AnalyticsStore(factory, settings);
        var fact = new GitPullRequestOpened
        {
            Source = "github",
            CorrelationId = "git-check",
            RepositoryName = "acme/app",
            ActorUsername = "dev",
            PrNumber = 42,
            Title = "Authentication",
            SourceBranch = "feature",
            TargetBranch = "main"
        };
        Assert(await store.AcceptGit(fact, ct), "Configured Git context was not accepted.");
        await store.AcceptGit(fact, ct);
        Assert(!await store.AcceptGit(fact with { EventId = Guid.NewGuid(), RepositoryName = "other/app" }, ct), "Git crossed repository team mapping.");
        var message = new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "git-message",
            ChatId = -1100,
            MessageId = 1,
            SenderId = 7,
            SenderUsername = "dev",
            Text = "Working on https://github.com/acme/app/pull/42 and #42"
        };
        await store.Accept(message, ct);
        PendingAnalysis pending;
        await using (var db = factory.CreateDbContext())
        {
            await store.BuildBatches(db, ct);
            pending = await store.NextBatch(db, ct) ?? throw new InvalidOperationException("Missing Git batch.");
            Assert(pending.Input.ExternalObjects.Any(o => o.Reference.EndsWith("/42", StringComparison.Ordinal) && o.Verified)
                && pending.Input.ExternalObjects.Any(o => o.Reference == "#42" && !o.Verified), "External object namespace is ambiguous.");
            Assert(await db.ExternalFacts.CountAsync(f => f.EventId == fact.EventId, ct) == 1, "Git fact duplicated.");
        }
        var changes = new AnalysisResult
        {
            SchemaVersion = 1,
            Ambiguities = [],
            Changes = [new()
            {
                ChangeRef = "create", Action = "create_task", NewTaskRef = "new", EmployeeId = 7, Title = "Authentication",
                Confidence = 1, EvidenceEventIds = [message.EventId]
            }, new()
            {
                ChangeRef = "link", Action = "link_external", NewTaskRef = "new", ExternalReference = "https://github.com/acme/app/pull/42",
                Confidence = 1, EvidenceEventIds = [message.EventId]
            }]
        };
        var applied = TaskChangeApplier.Apply(pending.Input, changes, .85);
        await using (var db = factory.CreateDbContext()) await AnalyticsStore.Apply(db, pending.Input, applied, ct);
        Assert(applied.Tasks[0].ExternalReferences.Count == 1 && applied.Tasks[0].Status == "in_progress", "Git link completed task without evidence.");
        await CheckOutboxRestart(applied.Tasks[0].Id);
        Console.WriteLine("PASS: scoped Git enrichment, external references and crash after outbox publication");

        async Task CheckOutboxRestart(Guid taskId)
        {
            Guid target;
            await using (var db = factory.CreateDbContext())
            {
                await db.OutboxMessages.ExecuteUpdateAsync(u => u.SetProperty(o => o.PublishedAt, (DateTimeOffset?)DateTimeOffset.UtcNow), ct);
                var candidates = await db.OutboxMessages.Where(o => o.EventType == nameof(NewTaskReported)).ToArrayAsync(ct);
                target = candidates.Single(o => o.Payload.Contains(taskId.ToString())).EventId;
                await db.OutboxMessages.Where(o => o.EventId == target).ExecuteUpdateAsync(u => u.SetProperty(o => o.PublishedAt, (DateTimeOffset?)null), ct);
            }
            var count = 0;
            var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = Bus.Factory.CreateUsingInMemory(config => config.ReceiveEndpoint("outbox-restart-" + Guid.NewGuid().ToString("N"), e =>
                e.Handler<NewTaskReported>(context =>
                {
                    Assert(context.Message.EventId == target && context.MessageId == target, "Retry changed outgoing identity.");
                    if (Interlocked.Increment(ref count) == 2) twice.TrySetResult();
                    return Task.CompletedTask;
                })));
            await bus.StartAsync(ct);
            try
            {
                using var crashing = new OutboxPublisher(factory, bus, NullLogger<OutboxPublisher>.Instance,
                    new DeliveryScenarioChecks.FailOnce("outbox_after_publish"));
                try
                {
                    await using var db = factory.CreateDbContext();
                    await crashing.PublishPending(db, ct);
                    throw new InvalidOperationException("Outbox crash was not injected.");
                }
                catch (DeliveryScenarioChecks.InjectedFailure) { }
                using var restarted = new OutboxPublisher(factory, bus, NullLogger<OutboxPublisher>.Instance);
                await using (var db = factory.CreateDbContext()) await restarted.PublishPending(db, ct);
                await twice.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await using (var db = factory.CreateDbContext())
                    Assert(await db.OutboxMessages.AnyAsync(o => o.EventId == target && o.PublishedAt != null, ct), "Outbox recovery not marked delivered.");
            }
            finally { await bus.StopAsync(ct); }
        }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
