using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shared.Observability;

internal static class HealthChecks
{
    public static async Task RunRabbit()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_HOST") ?? "localhost",
            ["RabbitMq:Port"] = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_PORT") ?? "5673",
            ["RabbitMq:Username"] = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_USER") ?? "teammemory",
            ["RabbitMq:Password"] = "intentionally-wrong-health-secret",
            ["Health:ProbeTimeoutSeconds"] = "1"
        });
        builder.Services.AddTeamMemoryHealth(builder.Configuration);
        await using var app = builder.Build();
        app.UseTeamMemoryHealth();
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(4) };
            using var invalid = await client.GetAsync("/health/ready");
            Assert(invalid.StatusCode == HttpStatusCode.ServiceUnavailable, "AMQP auth failure reported ready.");
            Assert(!(await invalid.Content.ReadAsStringAsync()).Contains("health-secret", StringComparison.Ordinal), "Health response leaked password.");
            builder.Configuration["RabbitMq:Password"] = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_PASSWORD") ?? "teammemory";
            using var recovered = await client.GetAsync("/health/ready");
            Assert(recovered.StatusCode == HttpStatusCode.OK, "AMQP readiness did not recover with valid credentials.");
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("PASS: real AMQP authentication failure and readiness recovery without a consumer");
    }

    public static async Task RunHttp()
    {
        var database = false;
        var broker = false;
        var slowDatabase = false;
        var initialize = false;
        var attempts = 0;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Health:ProbeTimeoutSeconds"] = "1",
            ["Health:InitializationRetrySeconds"] = "1"
        });
        builder.Services.AddTeamMemoryHealth(builder.Configuration, requiresInitialization: true, requiredWorkers: ["test-worker"],
            databaseProbe: async (_, ct) =>
            {
                if (slowDatabase) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return database;
            }, checkRabbitMq: false);
        builder.Services.AddTeamMemoryInitialization((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            if (!initialize) throw new InvalidOperationException("synthetic-secret-must-not-leak");
            return Task.CompletedTask;
        });
        builder.Services.AddHealthChecks().AddCheck("synthetic-broker", () => broker
            ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded("Broker unavailable."));
        await using var app = builder.Build();
        app.UseTeamMemoryHealth();
        app.MapGet("/api/example", () => Results.Ok());
        await app.StartAsync();
        var state = app.Services.GetRequiredService<ServiceReadiness>();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            await Status("/health/live", HttpStatusCode.OK);
            await Status("/health", HttpStatusCode.OK);
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            await Status("/api/example", HttpStatusCode.ServiceUnavailable);
            Assert(!state.IsInitialized, "Initialization failure was reported as ready.");
            initialize = true;
            await state.WaitForInitialization(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(attempts >= 2, "Transient initialization failure did not retry.");
            database = true;
            broker = true;
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            state.WorkerStarted("test-worker");
            await Status("/health/ready", HttpStatusCode.OK);
            await Status("/api/example", HttpStatusCode.OK);
            database = false;
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            await Status("/health/live", HttpStatusCode.OK);
            database = true;
            broker = false;
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            await Status("/health/live", HttpStatusCode.OK);
            broker = true;
            await Status("/health/ready", HttpStatusCode.OK);
            slowDatabase = true;
            var started = Stopwatch.GetTimestamp();
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            Assert(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3), "Dependency probe exceeded its timeout.");
            slowDatabase = false;
            state.WorkerStopped("test-worker");
            await Status("/health/ready", HttpStatusCode.ServiceUnavailable);
            state.WorkerStarted("test-worker");
            await Status("/health/ready", HttpStatusCode.OK);
        }
        finally { await app.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert(!state.IsReady, "Stopping service remained ready.");
        Console.WriteLine("PASS: live/ready separation, initialization retry/gate, worker lifecycle, dependency recovery and bounded probes");

        async Task Status(string path, HttpStatusCode expected)
        {
            using var response = await client.GetAsync(path);
            Assert(response.StatusCode == expected, $"Unexpected health status for {path}: {response.StatusCode}.");
            Assert(!(await response.Content.ReadAsStringAsync()).Contains("synthetic-secret", StringComparison.Ordinal), "Health response leaked provider details.");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
