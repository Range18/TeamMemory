using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Shared.Observability;

internal sealed class RabbitDependencyProbe(IConfiguration configuration, IOptions<ServiceHealthOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var duration = TimeSpan.FromSeconds(options.Value.ProbeTimeoutSeconds);
        timeout.CancelAfter(duration);
        var settings = configuration.GetSection("RabbitMq");
        var factory = new ConnectionFactory
        {
            HostName = settings["Host"] ?? "localhost",
            Port = settings.GetValue("Port", 5672),
            VirtualHost = settings["VirtualHost"] ?? "/",
            UserName = settings["Username"] ?? "teammemory",
            Password = settings["Password"] ?? "teammemory",
            RequestedConnectionTimeout = duration,
            AutomaticRecoveryEnabled = false
        };
        try
        {
            // Publisher-only MassTransit hosts can remain "started" after losing their broker connection.
            // Authenticate against the actual configured vhost; a TCP-only check would miss auth failures.
            return await Connect(factory, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("RabbitMQ unavailable.");
        }
    }

    private static async Task<HealthCheckResult> Connect(ConnectionFactory factory, CancellationToken ct)
    {
        await using var connection = await factory.CreateConnectionAsync(cancellationToken: ct);
        return connection.IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("RabbitMQ unavailable.");
    }
}
