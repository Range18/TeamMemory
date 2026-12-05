using MassTransit;
using Shared.Contracts;

namespace AnalyticsService.Consumers;

public sealed class IntegrationEventConsumer<T>(ILogger<IntegrationEventConsumer<T>> logger)
    : IConsumer<T> where T : IntegrationEventBase
{
    public Task Consume(ConsumeContext<T> context)
    {
        // Legacy type retained to derive stable durable endpoint names during upgrades.
        // Active registrations use TelegramMessageEditedConsumer/GitContextConsumer.
        logger.LogInformation("Received {EventType} from {Source}", typeof(T).Name, context.Message.Source);
        return Task.CompletedTask;
    }
}
