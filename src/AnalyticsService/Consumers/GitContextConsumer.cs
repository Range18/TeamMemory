using AnalyticsService.Infrastructure.Persistence;
using MassTransit;
using Shared.Contracts.Git;

namespace AnalyticsService.Consumers;

public sealed class GitContextConsumer<T>(AnalyticsStore store, ILogger<GitContextConsumer<T>> logger) : IConsumer<T>
    where T : GitEventBase
{
    public async Task Consume(ConsumeContext<T> context)
    {
        if (!await store.AcceptGit(context.Message, context.CancellationToken))
            logger.LogWarning("Git event {EventId} has no configured repository team", context.Message.EventId);
    }
}
