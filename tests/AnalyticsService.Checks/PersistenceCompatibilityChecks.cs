using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shared.Contracts.Analytics;
using Shared.Contracts.Telegram;

internal static class PersistenceCompatibilityChecks
{
    public static async Task Run(IDbContextFactory<AnalyticsDbContext> source)
    {
        await using var template = source.CreateDbContext();
        var connection = new NpgsqlConnectionStringBuilder(template.Database.GetConnectionString()!);
        await CheckUpgrade(connection.ConnectionString);
        await CheckDashboard(connection.ConnectionString);
        await GroupRegistrationChecks.Run(connection.ConnectionString);
    }

    private static async Task CheckUpgrade(string template)
    {
        var connection = new NpgsqlConnectionStringBuilder(template) { Database = "analytics_upgrade_checks_" + Guid.NewGuid().ToString("N") };
        var factory = new Factory(new DbContextOptionsBuilder<AnalyticsDbContext>().UseNpgsql(connection.ConnectionString).Options);
        var store = new AnalyticsStore(factory, Options.Create(new AnalyticsOptions()));
        try
        {
            // Initialize takes a session lock before EnsureCreated, so the database must exist first.
            await using (var created = factory.CreateDbContext())
                await created.GetService<IRelationalDatabaseCreator>().CreateAsync(CancellationToken.None);
            await store.Initialize(CancellationToken.None);
            var message = new TelegramMessageCreated
            { Source = "telegram", CorrelationId = "upgrade", ChatId = -1, MessageId = 1, SenderId = 7, SenderUsername = "dev", Text = "Keep this" };
            await store.Accept(message, CancellationToken.None);
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DROP TABLE analysis_revisions;
                    DROP TABLE external_facts;
                    ALTER TABLE inbox_events DROP COLUMN message_version, DROP COLUMN source_revision, DROP COLUMN superseded, DROP COLUMN review_reason;
                    ALTER TABLE analysis_batches DROP COLUMN revision, DROP COLUMN "sequence", DROP COLUMN review, DROP COLUMN evidence_batch_id;
                    CREATE UNIQUE INDEX legacy_inbox_identity ON inbox_events(source_instance,chat_id,message_id);
                    """);
            }
            await store.Initialize(CancellationToken.None);
            await store.Initialize(CancellationToken.None);
            await store.AcceptEdit(new TelegramMessageEdited
            { Source = "telegram", CorrelationId = "upgrade-edit", ChatId = -1, MessageId = 1, SenderId = 7, EditedByUsername = "dev", NewText = "Changed" }, CancellationToken.None);
            await using (var db = factory.CreateDbContext())
            {
                Assert(await db.InboxEvents.CountAsync() == 2, "Upgrade lost data or retained old unique identity index.");
                Assert((await db.InboxEvents.SingleAsync(e => e.EventId == message.EventId)).Text == "Keep this", "Upgrade overwrote original text.");
            }
        }
        finally
        {
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureDeletedAsync();
        }
        Console.WriteLine("PASS: additive legacy schema upgrade, repeated startup and preserved original revisions");
    }

    private static async Task CheckDashboard(string template)
    {
        var connection = new NpgsqlConnectionStringBuilder(template) { Database = "analytics_dashboard_checks_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new AppDbContext(options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            var message = new TaskUpdated
            {
                Source = "analytics",
                CorrelationId = "dashboard",
                TeamId = "-100",
                TaskId = Guid.NewGuid(),
                Title = "Authentication",
                EmployeeId = 7,
                Description = "done",
                EvidenceEventIds = [Guid.NewGuid()],
                Version = 2,
                Status = "done"
            };
            var inbox = new AnalyticsEventInbox(db, TimeProvider.System, NullLogger<AnalyticsEventInbox>.Instance);
            await inbox.Save(message, CancellationToken.None);
            await inbox.Save(message, CancellationToken.None);
            Assert(await db.AnalyticsEvents.CountAsync() == 1 && await db.DigestNotifications.CountAsync() == 1,
                "Repeated publication duplicated dashboard events/notifications.");
            var digest = DigestFormatter.Format(-100, "Group", DateOnly.FromDateTime(DateTime.UtcNow), new DigestOptions(),
                await db.AnalyticsEvents.ToArrayAsync(), DateTimeOffset.UtcNow);
            Assert(digest.Updates.Length == 1 && digest.Text.Contains("done"), "Completion update did not reach digest.");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
        Console.WriteLine("PASS: Dashboard task updates, duplicate suppression and digest output");
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Factory(DbContextOptions<AnalyticsDbContext> options) : IDbContextFactory<AnalyticsDbContext>
    { public AnalyticsDbContext CreateDbContext() => new(options); }
}
