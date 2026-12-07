using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Api;
using AnalyticsService.Infrastructure.Persistence;
using AnalyticsService.Processing;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Entities;
using GroupDashboard.Api.Services;
using MassTransit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shared.Contracts.Analytics;
using Shared.Contracts.Telegram;
using Shared.Observability;
using Telegram.Bot;

[assembly: WebApplicationFactoryContentRoot("AnalyticsService", ".", "AnalyticsService.dll", "-1")]
[assembly: WebApplicationFactoryContentRoot("DashboardService", ".", "DashboardService.dll", "-1")]
[assembly: WebApplicationFactoryContentRoot("IngestionService", ".", "IngestionService.dll", "-1")]

namespace AnalyticsService.Checks;

internal static class HttpApiChecks
{
    private const string Token = "123456789:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Secret = "synthetic-http-secret-must-not-leak";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static async Task Run(string template)
    {
        var overrides = new Dictionary<string, string>
        {
            ["TEAMMEMORY_DISABLE_DOTENV"] = "1",
            ["TELEGRAM_BOT_TOKEN"] = Token,
            ["TelegramWebhook__SecretToken"] = "http-check"
        };
        var previous = overrides.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        foreach (var pair in overrides) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        var dashboardConnection = new NpgsqlConnectionStringBuilder(template) { Database = "dashboard_http_checks_" + Guid.NewGuid().ToString("N") }.ConnectionString;
        var analyticsConnection = new NpgsqlConnectionStringBuilder(template) { Database = "analytics_http_checks_" + Guid.NewGuid().ToString("N") }.ConnectionString;
        var dashboardOptions = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(dashboardConnection).Options;
        var analyticsOptions = new DbContextOptionsBuilder<AnalyticsDbContext>().UseNpgsql(analyticsConnection).Options;
        await using var dashboardDb = new AppDbContext(dashboardOptions);
        await using var analyticsDb = new AnalyticsDbContext(analyticsOptions);
        try
        {
            await DashboardSchema.Initialize(dashboardDb, CancellationToken.None);
            dashboardDb.Users.AddRange(new UserEntity { TelegramId = 7, CreatedAtUtc = Now, LastSeenAtUtc = Now },
                new UserEntity { TelegramId = 8, CreatedAtUtc = Now, LastSeenAtUtc = Now });
            dashboardDb.Groups.AddRange(new GroupEntity { ChatId = -100, Title = "Team A", Status = "connected", UpdatedAtUtc = Now },
                new GroupEntity { ChatId = -200, Title = "Team B", Status = "connected", UpdatedAtUtc = Now });
            dashboardDb.GroupManagers.AddRange(new GroupManagerEntity { ChatId = -100, ManagerTelegramId = 7, ConnectedAtUtc = Now },
                new GroupManagerEntity { ChatId = -200, ManagerTelegramId = 8, ConnectedAtUtc = Now });
            await dashboardDb.SaveChangesAsync();
            await dashboardDb.Database.ExecuteSqlRawAsync("ALTER TABLE group_managers DROP CONSTRAINT fk_group_managers_users; DROP TABLE users");
            await DashboardSchema.Initialize(dashboardDb, CancellationToken.None);
            await DashboardSchema.Initialize(dashboardDb, CancellationToken.None);
            dashboardDb.ChangeTracker.Clear();
            Assert(await dashboardDb.Users.CountAsync() == 2 && await dashboardDb.GroupManagers.CountAsync() == 2, "Users backfill lost memberships.");
            try
            {
                await dashboardDb.Database.ExecuteSqlRawAsync("INSERT INTO group_managers(chat_id,manager_telegram_id,connected_at_utc) VALUES(-100,99999,now())");
                throw new InvalidOperationException("Missing Users foreign key.");
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation) { }
            await analyticsDb.Database.EnsureCreatedAsync();
            var telegram = new TelegramHandler();
            await using var dashboard = new ApiFactory<DashboardService.ApiEntryPoint>(dashboardConnection, analyticsConnection, telegram: telegram);
            using var dash = dashboard.CreateClient();
            await CheckAuth(dash, dashboardDb);
            dash.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(7));
            await Expect(dash, HttpMethod.Get, "/api/groups", 200, null, body => body.Contains("Team A", StringComparison.Ordinal) && !body.Contains("Team B", StringComparison.Ordinal));
            await Expect(dash, HttpMethod.Get, "/api/groups/-100", 200);
            await Expect(dash, HttpMethod.Get, "/api/groups/-200", 404);
            await Expect(dash, HttpMethod.Get, "/api/groups/-200/digest", 404);
            await Expect(dash, HttpMethod.Get, "/api/groups/-100/digest", 200);
            await Expect(dash, HttpMethod.Get, "/api/groups/-100/digest?date=1800-01-01", 400);
            await Expect(dash, HttpMethod.Post, "/api/groups/connect-request", 200, null, body => body.Contains("prepared-check", StringComparison.Ordinal));
            telegram.Fail = true;
            await Expect(dash, HttpMethod.Post, "/api/groups/connect-request", 502);
            telegram.Fail = false;
            await CheckErrors(dash);
            await using var analytics = new ApiFactory<AnalyticsService.ApiEntryPoint>(dashboardConnection, analyticsConnection, dashboard: dashboard);
            using var api = analytics.CreateClient();
            await Expect(api, HttpMethod.Get, "/api/tasks", 401);
            api.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(7));
            await CheckCrud(api, analytics.Services, dashboard, analyticsDb, dashboardDb);
            await CheckWebhook(dashboardConnection, analyticsConnection);
            await using var development = new ApiFactory<DashboardService.ApiEntryPoint>(dashboardConnection, analyticsConnection, environment: Environments.Development);
            using var dev = development.CreateClient();
            await Expect(dev, HttpMethod.Get, "/api/auth/me", 200);
            Assert(!await dashboardDb.Users.AnyAsync(u => u.TelegramId == 123456789), "Development bypass created a verified user.");
            dev.DefaultRequestHeaders.Add("X-Telegram-Init-Data", "invalid");
            await Expect(dev, HttpMethod.Get, "/api/auth/me", 401);
            Console.WriteLine("PASS: real HTTP pipelines, Telegram auth, Users/backfill, isolation, CRUD/version/outbox, ProblemDetails and webhook failures");
        }
        finally
        {
            await analyticsDb.Database.EnsureDeletedAsync();
            await dashboardDb.Database.EnsureDeletedAsync();
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private static async Task CheckAuth(HttpClient client, AppDbContext db)
    {
        await Expect(client, HttpMethod.Get, "/api/auth/me", 401); // Production bypass configured, but forbidden.
        foreach (var signature in new[] { "invalid", Signed(999) + "0", Signed(999, Now.AddDays(-2)), Signed(999, Now.AddMinutes(2)) })
        {
            client.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");
            client.DefaultRequestHeaders.Add("X-Telegram-Init-Data", signature);
            await Expect(client, HttpMethod.Get, "/api/auth/me", 401);
        }
        Assert(await db.Users.CountAsync() == 2, "Invalid auth created users.");
        client.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");
        client.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(9));
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Expect(client, HttpMethod.Get, "/api/auth/me", 200)));
        Assert(await db.Users.CountAsync(u => u.TelegramId == 9) == 1, "Concurrent login duplicated user.");
        Assert(await db.GroupManagers.CountAsync(m => m.ManagerTelegramId == 9) == 0, "Login granted group membership.");
        client.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");
    }

    private static async Task CheckCrud(HttpClient api, IServiceProvider services, ApiFactory<DashboardService.ApiEntryPoint> dashboard,
        AnalyticsDbContext db, AppDbContext dashboardDb)
    {
        var id = Guid.NewGuid();
        var create = new { chatId = -100, title = "HTTP task", employeeId = 7, estimateDays = 2 };
        api.DefaultRequestHeaders.Add("Idempotency-Key", id.ToString());
        await Expect(api, HttpMethod.Post, "/api/tasks", 400, new { chatId = -100, title = "", employeeId = 7 });
        await Expect(api, HttpMethod.Post, "/api/tasks", 400, new { chatId = -100, title = "Invalid assignee", employeeId = 0 });
        await Expect(api, HttpMethod.Post, "/api/tasks", 400, new { chatId = -100, title = "Fake manager", employeeId = 7, managerId = 8 });
        await Expect(api, HttpMethod.Post, "/api/tasks", 403, new { chatId = -200, title = "Forbidden", employeeId = 7 });
        var created = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Send(api, HttpMethod.Post, "/api/tasks", create)));
        Assert(created.Count(r => r.Status == 201) == 1 && created.Count(r => r.Status == 200) == 2, "Concurrent idempotent creation failed.");
        Assert(await db.Tasks.CountAsync() == 1 && await db.TaskChanges.CountAsync() == 1 && await db.OutboxMessages.CountAsync() == 1, "Creation is not atomic/idempotent.");
        await Expect(api, HttpMethod.Post, "/api/tasks", 409, new { chatId = -100, title = "Changed request", employeeId = 7 });
        await Expect(api, HttpMethod.Get, "/api/tasks/" + id, 200);
        await Expect(api, HttpMethod.Get, "/api/tasks/" + Guid.NewGuid(), 404);
        await Expect(api, HttpMethod.Get, "/api/tasks?pageSize=101", 400);
        await Expect(api, HttpMethod.Get, "/api/tasks?chatId=-200", 403);
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 400, new { version = 1, status = "arbitrary" });
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 400, new { version = 1, teamId = "-200" });
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + Guid.NewGuid(), 404, new { version = 1, title = "Missing" });
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 200, new { version = 1, title = "Updated", nextStep = "Check" });
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 409, new { version = 1, title = "Stale" });
        var competing = await Task.WhenAll(Send(api, HttpMethod.Patch, "/api/tasks/" + id, new { version = 2, title = "Race A" }),
            Send(api, HttpMethod.Patch, "/api/tasks/" + id, new { version = 2, title = "Race B" }));
        Assert(competing.Count(r => r.Status == 200) == 1 && competing.Count(r => r.Status == 409) == 1, "Concurrent updates silently overwrote each other.");
        using var foreign = dashboard.CreateClient();
        foreign.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(8));
        await Expect(foreign, HttpMethod.Get, "/api/groups", 200, null, body => body.Contains("Team B", StringComparison.Ordinal) && !body.Contains("Team A", StringComparison.Ordinal));
        api.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");
        api.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(8));
        await Expect(api, HttpMethod.Get, "/api/tasks/" + id, 404);
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 404, new { version = 3, title = "Steal" });
        await Expect(api, HttpMethod.Delete, "/api/tasks/" + id + "?version=3", 404);
        api.DefaultRequestHeaders.Remove("X-Telegram-Init-Data");
        api.DefaultRequestHeaders.Add("X-Telegram-Init-Data", Signed(7));
        var second = Guid.NewGuid();
        api.DefaultRequestHeaders.Remove("Idempotency-Key");
        api.DefaultRequestHeaders.Add("Idempotency-Key", second.ToString());
        await Expect(api, HttpMethod.Post, "/api/tasks", 201, create);
        await Expect(api, HttpMethod.Get, "/api/tasks?pageSize=1", 200, null, body => JsonDocument.Parse(body).RootElement.GetProperty("hasMore").GetBoolean());
        await Expect(api, HttpMethod.Delete, "/api/tasks/" + id + "?version=2", 409);
        await Expect(api, HttpMethod.Delete, "/api/tasks/" + id + "?version=3", 204);
        await Expect(api, HttpMethod.Delete, "/api/tasks/" + id + "?version=3", 204);
        await Expect(api, HttpMethod.Get, "/api/tasks/" + id, 200, null, body => JsonDocument.Parse(body).RootElement.GetProperty("archived").GetBoolean());
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + id, 409, new { version = 4, title = "Restore" });
        await Expect(api, HttpMethod.Get, "/api/tasks", 200, null, body => !body.Contains(id.ToString(), StringComparison.Ordinal));
        Assert(await db.TaskChanges.CountAsync(c => c.TaskId == id) == 4 && await db.OutboxMessages.CountAsync() == 5, "Archive or conflict produced extra history/events.");

        var store = services.GetRequiredService<AnalyticsStore>();
        var message = new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "http-llm-check",
            ChatId = -100,
            SenderId = 7,
            SenderUsername = "Synthetic",
            MessageId = 1,
            Text = "Complete the task",
            OccurredAt = Now.AddMinutes(1)
        };
        await store.Accept(message, CancellationToken.None);
        await db.InboxEvents.Where(e => e.EventId == message.EventId).ExecuteUpdateAsync(s => s.SetProperty(e => e.ReceivedAt, Now.AddHours(-1)));
        await store.BuildBatches(db, CancellationToken.None);
        var batch = await store.NextBatch(db, CancellationToken.None) ?? throw new InvalidOperationException("Missing LLM batch.");
        Assert(batch.Input.Tasks.Any(t => t.Id == second) && batch.Input.Tasks.All(t => t.Id != id), "LLM sees archived task or misses REST task.");
        Assert(batch.Input.TaskHistory.Any(h => h.Action == "manual_create"), "LLM misses manual task history.");
        var result = new AnalysisResult
        {
            SchemaVersion = 1,
            Ambiguities = [],
            Changes = [new AnalysisChange
        { ChangeRef = "followup", Action = "set_status", TaskId = second, Status = "done", EvidenceEventIds = [message.EventId], Confidence = 1 }]
        };
        await Expect(api, HttpMethod.Patch, "/api/tasks/" + second, 200, new { version = 1, nextStep = "Manual update" });
        try
        {
            await AnalyticsStore.Apply(db, batch.Input, TaskChangeApplier.Apply(batch.Input, result, .85), CancellationToken.None);
            throw new InvalidOperationException("Stale LLM snapshot overwrote REST.");
        }
        catch (AnalysisConflictException) { db.ChangeTracker.Clear(); }
        await store.Reanalyse(db, batch.Input.BatchId, "rest_version_conflict", CancellationToken.None);
        batch = await store.NextBatch(db, CancellationToken.None) ?? throw new InvalidOperationException("Missing rebased LLM batch.");
        await AnalyticsStore.Apply(db, batch.Input, TaskChangeApplier.Apply(batch.Input, result, .85), CancellationToken.None);
        Assert(AnalysisJson.Read<TrackedTask>((await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == second)).State).Status == "done", "LLM follow-up failed after REST.");
        var count = await db.OutboxMessages.CountAsync();
        var bus = Bus.Factory.CreateUsingInMemory(config => config.ReceiveEndpoint("http-events-" + Guid.NewGuid().ToString("N"), endpoint =>
        {
            endpoint.Handler<NewTaskReported>(async context =>
            {
                await using var scope = dashboard.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AnalyticsEventInbox>().Save(context.Message, context.CancellationToken);
            });
            endpoint.Handler<TaskUpdated>(async context =>
            {
                await using var scope = dashboard.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AnalyticsEventInbox>().Save(context.Message, context.CancellationToken);
            });
        }));
        await bus.StartAsync();
        try
        {
            var publisher = new OutboxPublisher(services.GetRequiredService<IDbContextFactory<AnalyticsDbContext>>(), bus, NullLogger<OutboxPublisher>.Instance);
            await publisher.PublishPending(db, CancellationToken.None);
            var pending = await db.OutboxMessages.AsNoTracking().FirstAsync();
            if (pending.EventType == nameof(NewTaskReported))
                await bus.Publish(JsonSerializer.Deserialize<NewTaskReported>(pending.Payload)!); // Duplicate transport delivery.
            for (var i = 0; i < 100 && await dashboardDb.AnalyticsEvents.CountAsync() < count; i++) await Task.Delay(50);
            Assert(await dashboardDb.AnalyticsEvents.CountAsync() == count, "Dashboard event delivery/deduplication failed.");
        }
        finally { await bus.StopAsync(); }
    }

    private static async Task CheckErrors(HttpClient client)
    {
        foreach (var status in new[] { 400, 409, 500, 503 })
        {
            var original = Console.Out;
            using var capture = new StringWriter(CultureInfo.InvariantCulture);
            (int Status, string Body, string? Correlation, string? ContentType) response;
            Console.SetOut(capture);
            try { response = await Send(client, HttpMethod.Get, "/api/__http_checks/error/" + status); }
            finally { Console.SetOut(original); }
            Assert(response.Status == status && !response.Body.Contains(Secret, StringComparison.Ordinal), "Unsafe error response.");
            using var body = JsonDocument.Parse(response.Body);
            Assert(body.RootElement.GetProperty("status").GetInt32() == status && body.RootElement.TryGetProperty("traceId", out _)
                && body.RootElement.TryGetProperty("correlationId", out _), "ProblemDetails has no diagnostic context.");
            Assert(response.ContentType == "application/problem+json" && body.RootElement.GetProperty("correlationId").GetString() == response.Correlation, "ProblemDetails/header correlation mismatch.");
            if (status == 500)
            {
                var logs = capture.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert(logs.Length == 1 && !capture.ToString().Contains(Secret, StringComparison.Ordinal), "Unexpected exception logged more than once or leaked secret.");
                using var record = JsonDocument.Parse(logs[0]);
                Assert(record.RootElement.GetProperty("properties").GetProperty("correlationId").GetString() == response.Correlation, "Error log lost correlation.");
            }
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try
        {
            using var response = await client.GetAsync("/api/__http_checks/error/cancel", cancellation.Token);
            Assert((int)response.StatusCode != 500, "Client cancellation became 500.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        using var startedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/__http_checks/error/started");
        using var startedResponse = await client.SendAsync(startedRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert(startedResponse.StatusCode == HttpStatusCode.OK, "Started response status was rewritten.");
        try
        {
            var body = await startedResponse.Content.ReadAsStringAsync();
            Assert(!body.Contains("problem", StringComparison.OrdinalIgnoreCase), "ProblemDetails appended to started response.");
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException) { } // Interrupted response stream.
    }

    private static async Task CheckWebhook(string dashboardConnection, string analyticsConnection)
    {
        var publisher = DispatchProxy.Create<IPublishEndpoint, HttpPublishProbe>();
        await using var factory = new ApiFactory<IngestionService.ApiEntryPoint>(dashboardConnection, analyticsConnection, publisher: publisher);
        using var client = factory.CreateClient();
        var update = new
        {
            update_id = 1,
            message = new
            {
                message_id = 1,
                date = Now.ToUnixTimeSeconds(),
                from = new { id = 7, is_bot = false, first_name = "Synthetic" },
                chat = new { id = -100, type = "supergroup", title = "Synthetic" },
                text = "Synthetic"
            }
        };
        await Expect(client, HttpMethod.Post, "/api/telegram/webhook", 401, update);
        client.DefaultRequestHeaders.Add("X-Telegram-Bot-Api-Secret-Token", "http-check");
        await Expect(client, HttpMethod.Post, "/api/telegram/webhook", 200, update);
        ((HttpPublishProbe)publisher).Fail = true;
        await Expect(client, HttpMethod.Post, "/api/telegram/webhook", 503, update);
    }

    private static string Signed(long id, DateTimeOffset? date = null)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        { ["auth_date"] = (date ?? Now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ["user"] = JsonSerializer.Serialize(new { id, first_name = "Synthetic" }) };
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(Token));
        fields["hash"] = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(string.Join('\n', fields.Select(f => f.Key + "=" + f.Value))))).ToLowerInvariant();
        return string.Join('&', fields.Select(f => Uri.EscapeDataString(f.Key) + "=" + Uri.EscapeDataString(f.Value)));
    }

    private static async Task<(int Status, string Body, string? Correlation, string? ContentType)> Send(HttpClient client, HttpMethod method, string path, object? value = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (value is not null) request.Content = JsonContent.Create(value);
        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.TryGetValues(CorrelationContext.HeaderName, out var ids) ? ids.Single() : null, response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task Expect(HttpClient client, HttpMethod method, string path, int status, object? value = null, Func<string, bool>? check = null)
    {
        var result = await Send(client, method, path, value);
        Assert(result.Status == status && (check is null || check(result.Body)), $"HTTP {method} {path}: expected {status}, got {result.Status}: {result.Body}");
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class TelegramHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Fail
            ? throw new HttpRequestException(Secret)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"id\":\"prepared-check\",\"expiration_date\":1999999999}}", Encoding.UTF8, "application/json") });
    }

    private sealed class ApiFactory<T>(string dashboardConnection, string analyticsConnection, string environment = "Production",
        TelegramHandler? telegram = null, ApiFactory<DashboardService.ApiEntryPoint>? dashboard = null, IPublishEndpoint? publisher = null) : WebApplicationFactory<T> where T : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseContentRoot(AppContext.BaseDirectory).UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telegram:BotToken"] = Token,
                ["TELEGRAM_BOT_TOKEN"] = Token,
                ["TelegramWebhook:SecretToken"] = "http-check",
                ["ConnectionStrings:Postgres"] = dashboardConnection,
                ["ConnectionStrings:Analytics"] = analyticsConnection,
                ["MiniApp:DevelopmentManagerId"] = "123456789",
                ["Analytics:MaxMessages"] = "1",
                ["LlmApi:Endpoint"] = "http://mock.invalid/chat/completions",
                ["LlmApi:Model"] = "mock",
                ["Logging:LogLevel:Default"] = "Warning",
                ["Telemetry:SamplingRatio"] = "0",
                ["WEBHOOK_BASE_URL"] = ""
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton(new ServiceReadiness(false, []));
                services.AddSingleton<TimeProvider>(new Clock());
                services.AddControllers().AddApplicationPart(typeof(HttpErrorProbeController).Assembly);
                if (typeof(T) == typeof(DashboardService.ApiEntryPoint))
                {
                    services.RemoveAll<DbContextOptions<AppDbContext>>();
                    services.RemoveAll<AppDbContext>();
                    services.AddDbContext<AppDbContext>(o => o.UseNpgsql(dashboardConnection));
                    if (telegram is not null) services.AddSingleton<ITelegramBotClient>(new TelegramBotClient(Token, new HttpClient(telegram)));
                }
                if (typeof(T) == typeof(AnalyticsService.ApiEntryPoint))
                {
                    services.RemoveAll<DbContextOptions<AnalyticsDbContext>>();
                    services.RemoveAll<IDbContextFactory<AnalyticsDbContext>>();
                    services.AddDbContextFactory<AnalyticsDbContext>(o => o.UseNpgsql(analyticsConnection));
                    services.AddHttpClient<ManagedTaskAccess>().ConfigurePrimaryHttpMessageHandler(() => dashboard!.Server.CreateHandler());
                }
                if (publisher is not null) services.AddSingleton(publisher);
            });
        }
    }
}

[ApiController, AllowAnonymous, Route("api/__http_checks/error")]
public sealed class HttpErrorProbeController : ControllerBase
{
    [HttpGet("cancel")]
    public Task Cancel() => Task.Delay(Timeout.InfiniteTimeSpan, HttpContext.RequestAborted);

    [HttpGet("started")]
    public async Task Started()
    {
        await Response.WriteAsync("partial");
        await Response.Body.FlushAsync();
        throw new InvalidOperationException("synthetic-http-secret-must-not-leak");
    }

    [HttpGet("{status:int}")]
    public IActionResult Error(int status)
    {
        Response.Headers["X-Error-Probe"] = "1";
        return status switch
        {
            400 => throw new System.ComponentModel.DataAnnotations.ValidationException("synthetic-http-secret-must-not-leak"),
            409 => throw new Shared.Web.ApiException(409),
            503 => throw new HttpRequestException("synthetic-http-secret-must-not-leak"),
            _ => throw new InvalidOperationException("synthetic-http-secret-must-not-leak")
        };
    }
}

public class HttpPublishProbe : DispatchProxy
{
    public bool Fail { get; set; }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.ReturnType == typeof(Task)
        ? Fail ? Task.FromException(new IOException("synthetic-http-secret-must-not-leak")) : Task.CompletedTask
        : throw new NotSupportedException();
}
