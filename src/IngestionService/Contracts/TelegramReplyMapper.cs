using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

namespace IngestionService.Contracts;

public static class TelegramReplyMapper
{
    public static TelegramReplySnapshot? FromMessage(Message? reply) => reply is null ? null : new()
    {
        ChatId = reply.Chat.Id,
        MessageId = reply.MessageId,
        ThreadId = reply.MessageThreadId,
        SenderId = reply.From?.Id,
        SenderUsername = reply.From?.Username ?? reply.From?.FirstName,
        Text = reply.Text ?? reply.Caption,
        OccurredAt = new DateTimeOffset(DateTime.SpecifyKind(reply.Date, DateTimeKind.Utc))
    };
}
