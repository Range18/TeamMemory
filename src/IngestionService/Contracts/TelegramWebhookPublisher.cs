using System.Diagnostics;
using MassTransit;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

namespace IngestionService.Contracts;

public static class TelegramWebhookPublisher
{
    public static async Task<Guid?> Publish(Update update, string sourceInstance, IPublishEndpoint endpoint, CancellationToken ct)
    {
        var message = TelegramEventMapper.FromUpdate(update, sourceInstance);
        if (message is null) return null;
        var activity = Activity.Current;
        activity?.SetTag("telegram.source_instance", sourceInstance);
        switch (message)
        {
            case TelegramMessageCreated created:
                activity?.SetTag("telegram.chat_id", created.ChatId);
                activity?.SetTag("telegram.message_id", created.MessageId);
                break;
            case TelegramMessageEdited edited:
                activity?.SetTag("telegram.chat_id", edited.ChatId);
                activity?.SetTag("telegram.message_id", edited.MessageId);
                break;
            case TelegramGroupConnected connected:
                activity?.SetTag("telegram.chat_id", connected.ChatId);
                activity?.SetTag("telegram.manager_id", connected.ManagerTelegramId);
                break;
        }
        await endpoint.Publish(message, message.GetType(), context => context.MessageId = message.EventId, ct);
        activity?.SetTag("telegram.event_id", message.EventId);
        return message.EventId;
    }
}
