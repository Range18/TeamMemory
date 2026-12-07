using MassTransit;

namespace Shared.Observability;

public sealed class InitializationFilter<T>(ServiceReadiness state) : IFilter<ConsumeContext<T>> where T : class
{
    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        // Keep delivery unacknowledged until schema initialization succeeds; do not burn transport retries.
        await state.WaitForInitialization(context.CancellationToken);
        await next.Send(context);
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("awaitInitialization");
}
