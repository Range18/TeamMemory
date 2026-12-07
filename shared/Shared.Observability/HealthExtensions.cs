using System.ComponentModel.DataAnnotations;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Shared.Observability;

public sealed class ServiceHealthOptions
{
    [Range(1, 10)] public int ProbeTimeoutSeconds { get; set; } = 2;
    [Range(1, 300)] public int InitializationTimeoutSeconds { get; set; } = 30;
    [Range(1, 30)] public int InitializationRetrySeconds { get; set; } = 2;
}

public static class HealthExtensions
{
    public static IServiceCollection AddTeamMemoryHealth(this IServiceCollection services, IConfiguration configuration,
        bool requiresInitialization = false, string[]? requiredWorkers = null,
        Func<IServiceProvider, CancellationToken, Task<bool>>? databaseProbe = null, bool checkRabbitMq = true)
    {
        services.AddOptions<ServiceHealthOptions>().Bind(configuration.GetSection("Health"))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton(sp =>
        {
            var state = new ServiceReadiness(requiresInitialization, requiredWorkers ?? []);
            state.ObserveLifetime(sp.GetRequiredService<IHostApplicationLifetime>());
            return state;
        });
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ServiceReadiness>());
        services.AddScoped(typeof(InitializationFilter<>));
        // Let Kestrel serve liveness while the bus reconnects. MassTransit readiness still reports the bus state.
        services.Configure<MassTransitHostOptions>(options =>
        {
            options.WaitUntilStarted = false;
            options.StopTimeout = TimeSpan.FromSeconds(15);
        });
        var health = services.AddHealthChecks().AddCheck<StartupHealthCheck>("startup", tags: ["ready"]);
        if (checkRabbitMq) health.AddCheck<RabbitDependencyProbe>("rabbitmq", tags: ["ready"]);
        if (databaseProbe is not null)
            health.Add(new HealthCheckRegistration("database", sp => new DatabaseProbe(sp, databaseProbe),
                HealthStatus.Unhealthy, ["ready"]));
        return services;
    }

    public static IServiceCollection AddTeamMemoryInitialization(this IServiceCollection services,
        Func<IServiceProvider, CancellationToken, Task> initialize)
    {
        services.AddSingleton<IHostedService>(sp => new DependencyInitializer(sp, initialize,
            sp.GetRequiredService<ServiceReadiness>(), sp.GetRequiredService<IOptions<ServiceHealthOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DependencyInitializer>>()));
        return services;
    }

    public static WebApplication UseTeamMemoryHealth(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (!app.Services.GetRequiredService<ServiceReadiness>().IsInitialized
                && !context.Request.Path.StartsWithSegments("/health") && !context.Request.Path.StartsWithSegments("/metrics"))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync("Service initializing.", context.RequestAborted);
                return;
            }
            await next(context);
        });
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            ResultStatusCodes = { [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable }
        }).AllowAnonymous();
        return app;
    }

    private sealed class StartupHealthCheck(ServiceReadiness state) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(state.IsReady ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Service not ready."));
    }

    private sealed class DatabaseProbe(IServiceProvider services, Func<IServiceProvider, CancellationToken, Task<bool>> probe) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(services.GetRequiredService<IOptions<ServiceHealthOptions>>().Value.ProbeTimeoutSeconds));
            try
            {
                return await RunProbe(timeout.Token).WaitAsync(timeout.Token);
            }
            catch (Exception)
            {
                // Never attach connection strings or provider exceptions to public health results/logs.
                return HealthCheckResult.Unhealthy("Database unavailable.");
            }
        }

        private async Task<HealthCheckResult> RunProbe(CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            return await probe(scope.ServiceProvider, ct)
                ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Database unavailable.");
        }
    }
}
