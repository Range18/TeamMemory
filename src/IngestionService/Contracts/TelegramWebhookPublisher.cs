using MassTransit;
using Telegram.Bot.Types;

namespace IngestionService.Contracts;

public static class TelegramWebhookPublisher
{
    public static async Task<Guid?> Publish(Update update, string sourceInstance, IPublishEndpoint endpoint, CancellationToken ct)
    {
        var message = TelegramEventMapper.FromUpdate(update, sourceInstance);
        if (message is null) return null;
        await endpoint.Publish(message, message.GetType(), context => context.MessageId = message.EventId, ct);
        return message.EventId;
    }
}
