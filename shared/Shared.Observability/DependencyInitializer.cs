using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Shared.Observability;

internal sealed class DependencyInitializer(IServiceProvider services, Func<IServiceProvider, CancellationToken, Task> initialize,
    ServiceReadiness state, IOptions<ServiceHealthOptions> options, ILogger<DependencyInitializer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.InitializationTimeoutSeconds));
            try
            {
                await initialize(services, timeout.Token);
                state.CompleteInitialization();
                logger.LogInformation("Service initialization completed");
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning("Service initialization not complete: {ErrorType}; retrying", exception.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(options.Value.InitializationRetrySeconds), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
