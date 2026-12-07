using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Entities;
using GroupDashboard.Api.Hubs;
using GroupDashboard.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shared.Contracts.Analytics;
using Shared.Observability;

internal static class TelemetryChecks
{
    public static async Task RunHttp()
    {
        string[] secrets = ["bot-secret-control", "initData-secret-control", "api-key-control", "password-control", "message-text-control", "prompt-control"];
        var original = Console.Out;
        using var capture = new StringWriter(CultureInfo.InvariantCulture);
        Console.SetOut(capture);
        try
        {
            foreach (var service in new[] { "teammemory-ingestion", "teammemory-analytics", "teammemory-dashboard" })
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    ContentRootPath = AppContext.BaseDirectory,
                    EnvironmentName = Environments.Production,
                    Args = []
                });
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.AddTeamMemoryLogging(service);
                await using var app = builder.Build();
                app.UseTeamMemoryCorrelation();
                app.MapGet("/hubs/groups", () =>
                {
                    using var scope = app.Logger.BeginScope(new Dictionary<string, object?> { ["initData"] = secrets[1] });
                    app.Logger.LogError(new InvalidOperationException(string.Join(' ', secrets)),
                        "Synthetic failure {BotToken} {InitData} {ApiKey} {Password} {Text} {Prompt}",
                        secrets[0], secrets[1], secrets[2], secrets[3], secrets[4], secrets[5]);
                    return "ok";
                });
                await app.StartAsync();
                try
                {
                    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                    using var client = new HttpClient { BaseAddress = new Uri(address) };
                    client.DefaultRequestHeaders.Add(CorrelationContext.HeaderName, "telemetry-http-check");
                    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + secrets[2]);
                    using var response = await client.GetAsync("/hubs/groups?initData=" + secrets[1]);
                    Assert(response.Headers.GetValues(CorrelationContext.HeaderName).Single() == "telemetry-http-check", "Valid correlation not returned.");
                    client.DefaultRequestHeaders.Remove(CorrelationContext.HeaderName);
                    client.DefaultRequestHeaders.Add(CorrelationContext.HeaderName, new string('x', 65));
                    using var invalid = await client.GetAsync("/hubs/groups");
                    Assert(CorrelationContext.IsValid(invalid.Headers.GetValues(CorrelationContext.HeaderName).Single()), "Invalid correlation not replaced.");
                    client.DefaultRequestHeaders.Remove(CorrelationContext.HeaderName);
                    using var missing = await client.GetAsync("/hubs/groups");
                    Assert(CorrelationContext.IsValid(missing.Headers.GetValues(CorrelationContext.HeaderName).Single()), "Missing correlation not generated.");
                }
                finally { await app.StopAsync(); }
            }
        }
        finally { Console.SetOut(original); }
        var output = capture.ToString();
        Assert(!secrets.Any(s => output.Contains(s, StringComparison.Ordinal)), "Secret leaked to JSON stdout.");
        var records = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonDocument.Parse(s)).ToArray();
        try
        {
            var failures = records.Where(r => r.RootElement.GetProperty("messageTemplate").GetString()!.StartsWith("Synthetic failure", StringComparison.Ordinal)).ToArray();
            Assert(failures.Length == 9, "Duplicate or missing logging provider output.");
            Assert(failures.All(r => r.RootElement.GetProperty("exceptionType").GetString() == nameof(InvalidOperationException)), "Missing structured error type.");
            Assert(failures.All(r => r.RootElement.GetProperty("properties").TryGetProperty("traceId", out _)), "Missing Activity trace ID.");
        }
        finally { foreach (var record in records) record.Dispose(); }
        Assert(!CorrelationContext.IsValid("invalid/value") && !CorrelationContext.IsValid("invalid\nvalue"), "Correlation format not constrained.");
        Console.WriteLine("PASS: three services JSON stdout, one provider, HTTP correlations, synthetic secret exclusion");
    }

    public static async Task RunDatabase(string template)
    {
        var connection = new NpgsqlConnectionStringBuilder(template) { Database = "dashboard_telemetry_checks_" + Guid.NewGuid().ToString("N") };
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection.ConnectionString));
        var environment = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, Args = [] }).Environment;
        services.AddSingleton(new GroupAccessPolicy(environment));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TeamMemoryTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            await db.Database.EnsureCreatedAsync();
            db.Groups.Add(new GroupEntity { ChatId = -100, Title = "Synthetic", Status = "connected", UpdatedAtUtc = DateTimeOffset.UtcNow });
            db.Users.Add(new UserEntity { TelegramId = 7, CreatedAtUtc = DateTimeOffset.UtcNow, LastSeenAtUtc = DateTimeOffset.UtcNow });
            db.GroupManagers.Add(new GroupManagerEntity { ChatId = -100, ManagerTelegramId = 7, ConnectedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            var inbox = new AnalyticsEventInbox(db, TimeProvider.System, NullLogger<AnalyticsEventInbox>.Instance);
            var legacy = Event(DateTimeOffset.UtcNow.AddDays(-1));
            await inbox.Save(legacy, CancellationToken.None);
            var later = DateTimeOffset.UtcNow.AddHours(1);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE digest_notifications SET created_at_utc={later} WHERE event_id={legacy.EventId}");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE digest_notifications DROP COLUMN trace_parent, DROP COLUMN trace_state, DROP COLUMN correlation_id");
            using var stream = typeof(AppDbContext).Assembly.GetManifestResourceStream("DashboardService.Data.digest-schema.sql")!;
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync();
            await db.Database.ExecuteSqlRawAsync(sql);
            await db.Database.ExecuteSqlRawAsync(sql);
            db.ChangeTracker.Clear();
            var causes = new List<ActivityContext>();
            for (var i = 0; i < 2; i++)
            {
                using var activity = TeamMemoryTelemetry.ActivitySource.StartActivity("synthetic.origin", ActivityKind.Consumer)!;
                activity.TraceStateString = "vendor=synthetic";
                causes.Add(activity.Context);
                using var correlation = CorrelationContext.Push("notification-check-" + i);
                var message = Event(DateTimeOffset.UtcNow);
                await inbox.Save(message, CancellationToken.None);
                await inbox.Save(message, CancellationToken.None); // Duplicate must preserve the first context.
            }
            var proxy = new RecordingProxy { Fail = true };
            var hub = new TestHub(proxy);
            DigestNotificationWorker Worker() => new(provider.GetRequiredService<IServiceScopeFactory>(), hub,
                Options.Create(new DigestOptions()), TimeProvider.System, NullLogger<DigestNotificationWorker>.Instance);
            async Task DispatchWithoutContext()
            {
                Task task;
                using (ExecutionContext.SuppressFlow()) task = Task.Run(() => Worker().Dispatch(CancellationToken.None));
                await task;
            }
            try { await DispatchWithoutContext(); throw new InvalidOperationException("Expected send failure."); }
            catch (SyntheticSendException) { }
            Assert(await db.DigestNotifications.AsNoTracking().AllAsync(n => n.SentAtUtc == null), "Failed send acknowledged notifications.");
            // A new worker and a new DbContext read only persisted context after rollback.
            await DispatchWithoutContext();
            Assert(await db.DigestNotifications.AsNoTracking().AllAsync(n => n.SentAtUtc != null), "Retry or legacy notification not acknowledged.");
            var sends = spans.Where(s => s.OperationName == "dashboard.signalr.send").ToArray();
            var combined = sends.Single(s => s.Status == ActivityStatusCode.Ok && s.Links.Any());
            Assert(causes.Any(c => c.TraceId == combined.TraceId && c.SpanId == combined.ParentSpanId), "Lost durable primary parent.");
            Assert(causes.All(c => (c.TraceId == combined.TraceId && c.SpanId == combined.ParentSpanId)
                || combined.Links.Any(l => l.Context.TraceId == c.TraceId && l.Context.SpanId == c.SpanId)), "Coalescing lost a causal context.");
            Assert(combined.TraceStateString == "vendor=synthetic", "Tracestate lost after restart.");
            Assert(sends.Any(s => s.Status == ActivityStatusCode.Error), "Failed send span has no error outcome.");
            var failed = sends.Single(s => s.Status == ActivityStatusCode.Error);
            Assert(failed.TraceId == combined.TraceId && failed.ParentSpanId == combined.ParentSpanId
                && failed.Links.Count() == combined.Links.Count(), "Retry changed persisted causal context.");
            Assert(proxy.Correlations.Take(2).All(c => c == proxy.Correlations[0])
                && proxy.Correlations[0]!.StartsWith("notification-check-", StringComparison.Ordinal), "Lost durable correlation after retry.");
            Assert(sends.Any(s => s.Status == ActivityStatusCode.Ok && s.ParentSpanId == default), "Legacy send did not start a root span.");
            Assert(proxy.Groups.All(g => g == GroupsHub.ManagerGroup(7)), "Recipient authorization changed.");
            Console.WriteLine($"PASS: durable SignalR context, coalescing links, restart, retry, legacy schema; trace={combined.TraceId}");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static NewTaskReported Event(DateTimeOffset occurred) => new()
    {
        Source = "analytics",
        CorrelationId = Guid.NewGuid().ToString("N"),
        TeamId = "-100",
        TaskId = Guid.NewGuid(),
        EmployeeId = 7,
        Title = "Synthetic task",
        Description = "Synthetic description",
        OccurredAt = occurred,
        EvidenceEventIds = []
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SyntheticSendException : Exception;
    private sealed class TestHub(RecordingProxy proxy) : IHubContext<GroupsHub>
    {
        public IHubClients Clients { get; } = new TestClients(proxy);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class TestClients(RecordingProxy proxy) : IHubClients
    {
        public IClientProxy Group(string groupName) { proxy.Groups.Add(groupName); return proxy; }
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class RecordingProxy : IClientProxy
    {
        public List<string> Groups { get; } = [];
        public List<string?> Correlations { get; } = [];
        public bool Fail { get; set; }
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Assert(method == "DigestUpdated" && args.Length == 1, "Client protocol changed.");
            Correlations.Add(CorrelationContext.Current);
            if (Fail) { Fail = false; throw new SyntheticSendException(); }
            return Task.CompletedTask;
        }
    }
}
