using AnalyticsService.Configuration;
using AnalyticsService.Processing;
using DotNetEnv;
using Npgsql;
using Shared.Observability;
using Shared.Web;
using AnalyticsService.Api;
using OpenTelemetry.Trace;

if (Environment.GetEnvironmentVariable("TEAMMEMORY_DISABLE_DOTENV") != "1")
    Env.NoClobber().TraversePath().Load(Path.Combine(AppContext.BaseDirectory, ".env"));

var builder = WebApplication.CreateBuilder(args);

builder.AddTeamMemoryTracing("teammemory-analytics", tracing =>
{
    tracing.AddNpgsql();
    tracing.AddAspNetCoreInstrumentation(options => options.Filter = context =>
        !context.Request.Path.StartsWithSegments("/health") && !context.Request.Path.StartsWithSegments("/metrics"));
});
builder.Services.AddTeamMemoryMetrics("teammemory-analytics");

builder.AddTeamMemoryLogging("teammemory-analytics");
builder.Services.AddTeamMemoryHttpErrors();
builder.Services.AddTasksApi(builder.Configuration);

builder.Services.AddAnalytics(builder.Configuration);
builder.Services.AddTeamMemoryHealth(builder.Configuration, requiresInitialization: true,
    requiredWorkers: [nameof(AnalysisWorker), nameof(OutboxPublisher)], databaseProbe: async (services, ct) =>
    {
        await using var db = await services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<AnalyticsService.Infrastructure.Persistence.AnalyticsDbContext>>().CreateDbContextAsync(ct);
        return await db.Database.CanConnectAsync(ct);
    });
builder.Services.AddTeamMemoryInitialization((services, ct) =>
    services.GetRequiredService<AnalyticsService.Infrastructure.Persistence.AnalyticsStore>().Initialize(ct));
builder.Services.AddAnalyticsMessaging(builder.Configuration);
builder.Services.AddHostedService<AnalysisWorker>();
builder.Services.AddHostedService<OutboxPublisher>();
builder.Services.AddSingleton<AnalyticsMetrics>();
builder.Services.AddOptions<MetricsOptions>().BindConfiguration("Metrics").ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddHostedService<BacklogMetricsWorker>();

var host = builder.Build();
if (args.Contains("--queues") || args.Contains("--batch"))
{
    var store = host.Services.GetRequiredService<AnalyticsService.Infrastructure.Persistence.AnalyticsStore>();
    await store.Initialize(CancellationToken.None);
    if (args.Contains("--batch"))
    {
        string Arg(string name) => args[Array.IndexOf(args, name) + 1];
        var corrected = args.Contains("--result-file")
            ? AnalyticsService.Analysis.AnalysisJson.Read<AnalyticsService.Analysis.AnalysisResult>(await File.ReadAllTextAsync(Arg("--result-file"))) : null;
        await store.Decide(Guid.Parse(Arg("--batch")), Arg("--action"), Arg("--reason"), corrected, CancellationToken.None);
    }
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(await store.QueueStatus(CancellationToken.None)));
    return;
}
host.UseTeamMemoryMetrics();
host.UseTeamMemoryCorrelation();
host.UseTeamMemoryHttpErrors();
host.UseTeamMemoryHealth();
host.UseAuthentication();
host.UseAuthorization();
host.MapControllers();
host.Run();

namespace AnalyticsService { public sealed class ApiEntryPoint; }
