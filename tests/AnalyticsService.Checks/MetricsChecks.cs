using System.Globalization;
using System.Text;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using AnalyticsService.Processing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Contracts.Telegram;
using Shared.Observability;
using Npgsql;

internal static class MetricsChecks
{
    public static async Task RunDatabaseStandalone()
    {
        var connection = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_CONNECTION")
            ?? "Host=localhost;Port=5433;Username=teammemory;Password=teammemory")
        {
            Database = "analytics_metrics_checks_" + Guid.NewGuid().ToString("N")
        };
        var factory = new CheckContextFactory(new DbContextOptionsBuilder<AnalyticsDbContext>().UseNpgsql(connection.ConnectionString).Options);
        await using var db = factory.CreateDbContext();
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync();
        try
        {
            await new AnalyticsStore(factory, Options.Create(new AnalyticsOptions())).Initialize(CancellationToken.None);
            await RunDatabase(factory);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    public static async Task RunHttp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddTeamMemoryMetrics("metrics-check");
        await using var app = builder.Build();
        app.UseTeamMemoryMetrics();
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            catch { context.Response.StatusCode = 500; }
        });
        app.MapGet("/checks/{id:long}", (long id) => id == 3 ? Results.BadRequest() : Results.Ok());
        app.MapGet("/checks/unauthorized", () => Results.Unauthorized());
        app.MapGet("/checks/error", (RequestDelegate)(_ => throw new InvalidOperationException("synthetic")));
        app.MapGet("/health/live", () => Results.Ok());
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            await client.GetAsync("/checks/1?token=do-not-export");
            await client.GetAsync("/checks/2");
            await client.GetAsync("/checks/3");
            await client.GetAsync("/checks/unauthorized");
            await client.GetAsync("/checks/error");
            await client.GetAsync("/unknown/12345");
            await client.GetAsync("/unknown/67890");
            await client.GetAsync("/health/live");
            using var response = await client.GetAsync("/metrics");
            Assert(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/plain", "Invalid scrape response.");
            var text = await response.Content.ReadAsStringAsync();
            Assert(Value(text, "http_requests_total", ("route", "/checks/{id:long}"), ("status_code", "200")) == 2, "Route IDs created separate series.");
            Assert(Value(text, "http_requests_total", ("status_code", "400")) == 1, "HTTP 400 not counted.");
            Assert(Value(text, "http_requests_total", ("status_code", "401")) == 1, "HTTP 401 not counted.");
            Assert(Value(text, "http_requests_total", ("status_code", "500")) == 1, "HTTP 500 not counted.");
            Assert(Value(text, "http_requests_total", ("route", "unmatched")) == 2, "Unmatched paths were not bounded.");
            Assert(Value(text, "http_request_duration_seconds_count", ("status_code", "200")) == 2, "HTTP duration missing.");
            Assert(!text.Contains("do-not-export") && !text.Contains("/unknown/12345") && !text.Contains("route=\"/health/live\"")
                && !text.Contains("route=\"/metrics\""), "Unbounded/sensitive labels or self-observation detected.");
            var next = await client.GetStringAsync("/metrics");
            Assert(text == next, "Scrapes should not change HTTP metrics.");
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS: HTTP scrape, success/errors/duration, bounded route labels, health/scrape exclusions");
    }

    public static async Task RunDatabase(IDbContextFactory<AnalyticsDbContext> factory)
    {
        var registry = new TeamMemoryMetrics("metrics-db-check");
        var metrics = new AnalyticsMetrics(registry);
        Assert(double.IsNaN(Value(await Scrape(registry), "tasks_pending_total")), "Unknown backlog was exported as zero.");
        var worker = new BacklogMetricsWorker(factory, metrics, Options.Create(new MetricsOptions()), NullLogger<BacklogMetricsWorker>.Instance);
        await worker.Refresh(CancellationToken.None);
        await using var db = factory.CreateDbContext();
        var expected = await db.AnalysisBatches.LongCountAsync(b => b.Status == "ready");
        var before = await Scrape(registry);
        Assert(Value(before, "tasks_pending_total") == expected, "Pending jobs differs from PostgreSQL.");
        Assert(Value(before, "analytics_outbox_pending") == await db.OutboxMessages.LongCountAsync(b => b.PublishedAt == null), "Outbox snapshot mismatch.");
        Assert(Value(before, "analytics_backlog_collect_success") == 1, "Snapshot not marked successful.");
        metrics.SnapshotFailed();
        var stale = await Scrape(registry);
        Assert(Value(stale, "tasks_pending_total") == expected && Value(stale, "analytics_backlog_collect_success") == 0,
            "Snapshot failure erased the last known backlog.");

        var options = Options.Create(new AnalyticsOptions { MaxMessages = 1 });
        var store = new AnalyticsStore(factory, options);
        const long chat = -919191;
        for (var index = 1; index <= 2; index++)
        {
            var message = new TelegramMessageCreated
            {
                Source = "telegram",
                CorrelationId = "metrics-check",
                ChatId = chat - index,
                MessageId = 1,
                SenderId = 7,
                SenderUsername = "synthetic",
                Text = "Metrics fixture"
            };
            await store.Accept(message, CancellationToken.None);
            await store.BuildBatches(db, CancellationToken.None);
            var batchEntity = await db.AnalysisBatches.AsNoTracking().SingleAsync(b => b.ChatId == chat - index);
            await db.AnalysisBatches.Where(b => b.Id != batchEntity.Id && b.Status == "ready")
                .ExecuteUpdateAsync(update => update.SetProperty(b => b.Status, "skipped"));
            var batch = await store.NextBatch(db, CancellationToken.None) ?? throw new InvalidOperationException("Missing metrics batch.");
            var analyzer = new MetricsAnalyzer(index == 2);
            var processor = new AnalysisWorker(factory, store, analyzer, options, NullLogger<AnalysisWorker>.Instance, metrics: metrics);
            await processor.Process(db, batch, CancellationToken.None);
        }
        await worker.Refresh(CancellationToken.None);
        var processed = await Scrape(registry);
        Assert(Value(processed, "analytics_batch_attempts_total") == 2, "LLM attempts not recorded.");
        Assert(Value(processed, "analytics_batch_process_total", ("result", "applied")) == 1, "Success outcome not recorded.");
        Assert(Value(processed, "analytics_batch_process_total", ("result", "needs_review")) == 1, "Invalid analysis not recorded.");
        Assert(Value(processed, "analytics_batch_duration_seconds_count", ("result", "needs_review")) == 1, "Failed job duration missing.");
        Console.WriteLine("PASS: backlog matches PostgreSQL, stale snapshot semantics, real worker success/failure/attempts/duration");
    }

    private sealed class MetricsAnalyzer(bool invalid) : IMessageBatchAnalyzer
    {
        public Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken ct) => invalid
            ? throw new AnalysisValidationException("synthetic review")
            : Task.FromResult(new AnalysisResult { SchemaVersion = 1, Changes = [], Ambiguities = [] });
    }

    private static async Task<string> Scrape(TeamMemoryMetrics metrics)
    {
        using var buffer = new MemoryStream();
        await metrics.Registry.CollectAndExportAsTextAsync(buffer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static double Value(string text, string name, params (string Name, string Value)[] labels)
    {
        var sample = text.Split('\n').Single(line => line.StartsWith(name + "{", StringComparison.Ordinal)
            && labels.All(label => line.Contains($"{label.Name}=\"{label.Value}\"", StringComparison.Ordinal)));
        return double.Parse(sample[(sample.LastIndexOf('}') + 1)..].Trim(), CultureInfo.InvariantCulture);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
