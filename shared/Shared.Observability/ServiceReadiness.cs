using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Shared.Observability;

public sealed class ServiceReadiness : IHostedService
{
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, bool> workers = new(StringComparer.Ordinal);
    private volatile bool started;
    private volatile bool stopping;

    public ServiceReadiness(bool requiresInitialization, IEnumerable<string> requiredWorkers)
    {
        foreach (var name in requiredWorkers) workers[name] = false;
        if (!requiresInitialization) initialized.TrySetResult();
    }

    public bool IsInitialized => initialized.Task.IsCompletedSuccessfully;
    public bool IsReady => started && !stopping && IsInitialized && workers.Values.All(value => value);
    public Task WaitForInitialization(CancellationToken ct) => initialized.Task.WaitAsync(ct);
    public void CompleteInitialization() => initialized.TrySetResult();
    public void WorkerStarted(string name) => workers[name] = true;
    public void WorkerStopped(string name) => workers[name] = false;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        return Task.CompletedTask;
    }

    public void ObserveLifetime(IHostApplicationLifetime lifetime)
    {
        lifetime.ApplicationStarted.Register(() => started = true);
        lifetime.ApplicationStopping.Register(() => stopping = true);
    }
}
