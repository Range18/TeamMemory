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

// Explicit evaluation is read-only and needs only the configured LLM API, not PostgreSQL or RabbitMQ.
if (args.Contains("--evaluate"))
{
    var file = args[Array.IndexOf(args, "--evaluate") + 1];
    builder.Services.AddOptions<AnalyticsService.Analysis.LlmApiOptions>().BindConfiguration("LlmApi")
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddOptions<AnalyticsService.Analysis.AnalyticsOptions>().BindConfiguration("Analytics")
        .ValidateDataAnnotations().ValidateOnStart();
    builder.Services.AddHttpClient(AnalyticsService.Analysis.HttpMessageBatchAnalyzer.HttpClientName,
        client => client.Timeout = Timeout.InfiniteTimeSpan);
    await using var evaluationHost = builder.Build();
    var llm = evaluationHost.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AnalyticsService.Analysis.LlmApiOptions>>();
    var settings = evaluationHost.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AnalyticsService.Analysis.AnalyticsOptions>>().Value;
    var analyzer = new AnalyticsService.Analysis.HttpMessageBatchAnalyzer(
        evaluationHost.Services.GetRequiredService<IHttpClientFactory>(), llm);
    var cases = AnalyticsService.Analysis.AnalysisJson.Read<AnalyticsService.Analysis.AnalysisEvaluationCase[]>(await File.ReadAllTextAsync(file));
    var scores = await AnalyticsService.Analysis.AnalysisEvaluation.Run(cases, analyzer,
        settings.MinimumConfidence, settings.RiskMultiplier, CancellationToken.None);
    var completed = scores.Where(s => s.Error == null).ToArray();
    var detected = new AnalyticsService.Analysis.SignalScore(completed.Sum(s => s.Detected.TruePositive),
        completed.Sum(s => s.Detected.FalsePositive), completed.Sum(s => s.Detected.FalseNegative));
    var report = AnalyticsService.Analysis.AnalysisJson.Write(new
    {
        Model = llm.Value.Model,
        MaxTokens = llm.Value.MaxTokens,
        RiskMultiplier = settings.RiskMultiplier,
        SchemaVersion = 2,
        MinimumConfidence = settings.MinimumConfidence,
        PromptSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(AnalyticsService.Analysis.AnalysisPrompt.SystemInstructions))),
        CasesSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file))),
        CompletedCases = completed.Length,
        QualityAvailable = completed.Length > 0,
        Detected = completed.Length > 0 ? detected : null,
        Applied = completed.Length > 0 ? new AnalyticsService.Analysis.SignalScore(completed.Sum(s => s.Applied.TruePositive),
            completed.Sum(s => s.Applied.FalsePositive), completed.Sum(s => s.Applied.FalseNegative)) : null,
        ByAction = completed.SelectMany(s => s.ByAction).GroupBy(p => p.Key).ToDictionary(g => g.Key,
            g => new AnalyticsService.Analysis.SignalScore(g.Sum(p => p.Value.TruePositive),
                g.Sum(p => p.Value.FalsePositive), g.Sum(p => p.Value.FalseNegative))),
        Errors = scores.Count(s => s.Error != null),
        Cases = scores
    });
    if (args.Contains("--report")) await File.WriteAllTextAsync(args[Array.IndexOf(args, "--report") + 1], report);
    else Console.WriteLine(report);
    Environment.ExitCode = scores.Any(s => s.Error != null || s.Detected.FalsePositive > 0 || s.Detected.FalseNegative > 0) ? 1 : 0;
    return;
}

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
if (args.Contains("--queues") || args.Contains("--batch") || args.Contains("--signals") || args.Contains("--signal-batch"))
{
    var store = host.Services.GetRequiredService<AnalyticsService.Infrastructure.Persistence.AnalyticsStore>();
    await store.Initialize(CancellationToken.None);
    if (args.Contains("--batch") || args.Contains("--signal-batch"))
    {
        string Arg(string name) => args[Array.IndexOf(args, name) + 1];
        var corrected = args.Contains("--result-file")
            ? AnalyticsService.Analysis.AnalysisJson.Read<AnalyticsService.Analysis.AnalysisResult>(await File.ReadAllTextAsync(Arg("--result-file"))) : null;
        if (args.Contains("--signal-batch"))
            await store.DecideSignals(Guid.Parse(Arg("--signal-batch")), Arg("--action"), Arg("--reason"), corrected, CancellationToken.None);
        else await store.Decide(Guid.Parse(Arg("--batch")), Arg("--action"), Arg("--reason"), corrected, CancellationToken.None);
    }
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(args.Contains("--signals") || args.Contains("--signal-batch")
        ? await store.SignalReviews(CancellationToken.None) : await store.QueueStatus(CancellationToken.None)));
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
