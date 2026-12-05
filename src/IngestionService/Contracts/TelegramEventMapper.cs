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
        if (message?.From is null || string.IsNullOrWhiteSpace(message.Text ?? message.Caption)) return null;
        var identity = Encoding.UTF8.GetBytes($"telegram:{sourceInstance}:{update.Id}");
        var eventId = new Guid(SHA256.HashData(identity).AsSpan(0, 16));
        var author = message.From.Username ?? message.From.FirstName;
        string[] aliases = [message.From.FirstName, (message.From.FirstName + " " + message.From.LastName).Trim()];
        var date = new DateTimeOffset(DateTime.SpecifyKind(message.Date, DateTimeKind.Utc));
        if (update.EditedMessage is not null)
            return new TelegramMessageEdited
            {
                EventId = eventId, Source = "telegram", SourceInstance = sourceInstance, CorrelationId = eventId.ToString(),
                ChatId = message.Chat.Id, MessageId = message.MessageId, SenderId = message.From.Id,
                EditedByUsername = author, SenderAliases = aliases, NewText = message.Text ?? message.Caption!, ThreadId = message.MessageThreadId,
                ReplyToMessageId = message.ReplyToMessage?.MessageId, ReplyToMessage = TelegramReplyMapper.FromMessage(message.ReplyToMessage),
                OriginalOccurredAt = date, SourceUpdateId = update.Id,
                OccurredAt = new DateTimeOffset(DateTime.SpecifyKind(message.EditDate ?? message.Date, DateTimeKind.Utc))
            };
        return new TelegramMessageCreated
        {
            EventId = eventId, Source = "telegram", SourceInstance = sourceInstance, CorrelationId = eventId.ToString(),
            ChatId = message.Chat.Id, MessageId = message.MessageId, SenderId = message.From.Id,
            SenderUsername = author, SenderAliases = aliases, Text = message.Text ?? message.Caption!, ThreadId = message.MessageThreadId,
            ReplyToMessageId = message.ReplyToMessage?.MessageId, ReplyToMessage = TelegramReplyMapper.FromMessage(message.ReplyToMessage),
            OccurredAt = date
        };
    }
}
