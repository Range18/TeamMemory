using System.Security.Cryptography;
using System.Text;
using Shared.Contracts;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

namespace IngestionService.Contracts;

public static class TelegramEventMapper
{
    public static IntegrationEventBase? FromUpdate(Update update, string sourceInstance)
    {
        var message = update.EditedMessage ?? update.Message;
        if (message is null) return null;

        // chat_shared — сервисное сообщение без текста: пользователь выбрал группу
        // через кнопку request_chat в Mini App.
        if (message.ChatShared is { } shared && message.From is { } manager)
            return MapGroupConnected(shared, manager, message, update, sourceInstance);

        if (message.From is null || string.IsNullOrWhiteSpace(message.Text ?? message.Caption)) return null;
        var eventId = CreateEventId(update, sourceInstance);
        var author = message.From.Username ?? message.From.FirstName;
        string[] aliases = [message.From.FirstName, (message.From.FirstName + " " + message.From.LastName).Trim()];
        var date = new DateTimeOffset(DateTime.SpecifyKind(message.Date, DateTimeKind.Utc));
        if (update.EditedMessage is not null)
            return new TelegramMessageEdited
            {
                EventId = eventId,
                Source = "telegram",
                SourceInstance = sourceInstance,
                CorrelationId = eventId.ToString(),
                ChatId = message.Chat.Id,
                MessageId = message.MessageId,
                SenderId = message.From.Id,
                EditedByUsername = author,
                SenderAliases = aliases,
                NewText = message.Text ?? message.Caption!,
                ThreadId = message.MessageThreadId,
                ReplyToMessageId = message.ReplyToMessage?.MessageId,
                ReplyToMessage = TelegramReplyMapper.FromMessage(message.ReplyToMessage),
                OriginalOccurredAt = date,
                SourceUpdateId = update.Id,
                OccurredAt = new DateTimeOffset(DateTime.SpecifyKind(message.EditDate ?? message.Date, DateTimeKind.Utc))
            };
        return new TelegramMessageCreated
        {
            EventId = eventId,
            Source = "telegram",
            SourceInstance = sourceInstance,
            CorrelationId = eventId.ToString(),
            ChatId = message.Chat.Id,
            MessageId = message.MessageId,
            SenderId = message.From.Id,
            SenderUsername = author,
            SenderAliases = aliases,
            Text = message.Text ?? message.Caption!,
            ThreadId = message.MessageThreadId,
            ReplyToMessageId = message.ReplyToMessage?.MessageId,
            ReplyToMessage = TelegramReplyMapper.FromMessage(message.ReplyToMessage),
            OccurredAt = date
        };
    }

    private static TelegramGroupConnected MapGroupConnected(
        ChatShared shared,
        User manager,
        Message message,
        Update update,
        string sourceInstance)
    {
        var eventId = CreateEventId(update, sourceInstance);
        var title = shared.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = shared.Username ?? $"Группа {shared.ChatId}";
        if (title.Length > 256)
            title = title[..256];

        return new TelegramGroupConnected
        {
            EventId = eventId,
            Source = "telegram",
            SourceInstance = sourceInstance,
            CorrelationId = eventId.ToString(),
            ChatId = shared.ChatId,
            Title = title,
            Username = shared.Username,
            ManagerTelegramId = manager.Id,
            Status = "connected",
            RequestId = shared.RequestId,
            OccurredAt = new DateTimeOffset(DateTime.SpecifyKind(message.Date, DateTimeKind.Utc))
        };
    }

    private static Guid CreateEventId(Update update, string sourceInstance)
    {
        var identity = Encoding.UTF8.GetBytes($"telegram:{sourceInstance}:{update.Id}");
        return new Guid(SHA256.HashData(identity).AsSpan(0, 16));
    }
}
