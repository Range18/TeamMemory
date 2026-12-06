using System.Diagnostics;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shared.Contracts.Telegram;
using Shared.Observability;

internal static class TraceContextChecks
{
    public static async Task Run(IDbContextFactory<AnalyticsDbContext> factory)
    {
        var ct = CancellationToken.None;
        var store = new AnalyticsStore(factory, Options.Create(new AnalyticsOptions { MaxMessages = 1 }));
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TeamMemoryTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = TeamMemoryTelemetry.ActivitySource.StartActivity("test.trace", ActivityKind.Server)
            ?? throw new InvalidOperationException("Could not start test activity.");
        var message = new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "trace-check",
            ChatId = -1999,
            MessageId = 1,
            SenderId = 7,
            SenderUsername = "dev",
            Text = "Trace context check"
        };
        await store.Accept(message, ct);

        await using var db = factory.CreateDbContext();
        var inbox = await db.InboxEvents.AsNoTracking().SingleAsync(e => e.EventId == message.EventId, ct);
        Assert(inbox.TraceParent == activity.Id, "Inbox did not store trace parent.");

        await db.InboxEvents.Where(e => e.EventId == message.EventId)
            .ExecuteUpdateAsync(update => update.SetProperty(e => e.ReceivedAt, DateTimeOffset.UtcNow.AddSeconds(-3600)), ct);
        await store.BuildBatches(db, ct);
        var batch = await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.ChatId == -1999, ct);
        Assert(batch.TraceParent == activity.Id, "Batch did not inherit trace parent.");
        await AnalyticsStore.FailBatch(db, batch.Id, "skipped", "trace check", ct);
        Console.WriteLine("PASS: trace parent is stored in inbox and inherited by the batch");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
