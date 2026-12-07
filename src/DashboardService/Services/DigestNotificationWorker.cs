using Shared.Observability;
using System.Diagnostics;
using System.Globalization;
using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Contracts;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GroupDashboard.Api.Services;

public sealed class DigestNotificationWorker(IServiceScopeFactory scopes, IHubContext<GroupsHub> hub,
    IOptions<DigestOptions> options, TimeProvider timeProvider, ILogger<DigestNotificationWorker> logger, ServiceReadiness? readiness = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (readiness is not null) await readiness.WaitForInitialization(stoppingToken);
        readiness?.WorkerStarted(nameof(DigestNotificationWorker));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await Dispatch(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { logger.LogWarning("Could not send pending digest notifications: {ErrorType}", exception.GetType().Name); }
                try { await Task.Delay(TimeSpan.FromSeconds(options.Value.NotificationPollSeconds), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally { readiness?.WorkerStopped(nameof(DigestNotificationWorker)); }
    }

    public async Task Dispatch(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var access = scope.ServiceProvider.GetRequiredService<GroupAccessPolicy>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Competing workers skip claimed rows. A failed send rolls back, keeping the notification pending.
        var pending = await db.DigestNotifications.FromSqlRaw("""
            SELECT * FROM digest_notifications WHERE sent_at_utc IS NULL
            ORDER BY created_at_utc,event_id LIMIT 50 FOR UPDATE SKIP LOCKED
            """).ToArrayAsync(ct);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);
        foreach (var group in pending.GroupBy(n => n.ChatId))
        {
            var managers = await db.GroupManagers.AsNoTracking().Where(m => m.ChatId == group.Key)
                .Select(m => m.ManagerTelegramId).ToArrayAsync(ct);
            foreach (var dated in group.GroupBy(n => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(n.OccurredAtUtc, zone).DateTime)))
            {
                var causes = dated.Select(n => (Notification: n, Context: ParseContext(n.TraceParent, n.TraceState)))
                    .Where(n => n.Context != default).ToArray();
                var primary = causes.FirstOrDefault();
                using var correlation = CorrelationContext.Push(primary.Notification?.CorrelationId
                    ?? dated.First().CorrelationId ?? dated.First().EventId.ToString("N"));
                using var activity = TeamMemoryTelemetry.ActivitySource.StartActivity("dashboard.signalr.send", ActivityKind.Producer,
                    primary.Context, links: causes.Skip(1).Select(c => new ActivityLink(c.Context,
                        new ActivityTagsCollection { ["messaging.event_id"] = c.Notification.EventId.ToString() })));
                activity?.SetTag("messaging.system", "signalr");
                activity?.SetTag("messaging.operation.name", "DigestUpdated");
                activity?.SetTag("messaging.batch.message_count", dated.Count());
                var recipients = access.NotificationRecipients(managers).ToArray();
                activity?.SetTag("messaging.destination.recipient_count", recipients.Length);
                var notification = new DigestUpdatedMessage(group.Key.ToString(CultureInfo.InvariantCulture),
                    dated.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                try
                {
                    foreach (var manager in recipients)
                        // SignalR groups contain only authenticated active sessions of this manager.
                        await hub.Clients.Group(GroupsHub.ManagerGroup(manager)).SendAsync("DigestUpdated", notification, ct);
                    activity?.SetStatus(ActivityStatusCode.Ok);
                    logger.LogInformation("SignalR send completed for {NotificationCount} notifications, {RecipientCount} recipients", dated.Count(), recipients.Length);
                }
                catch (Exception exception)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
                    logger.LogWarning("SignalR send failed: {ErrorType}", exception.GetType().Name);
                    throw;
                }
            }
            foreach (var item in group) item.SentAtUtc = timeProvider.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static ActivityContext ParseContext(string? parent, string? state) =>
        ActivityContext.TryParse(parent, state, isRemote: true, out var context) ? context : default;
}
