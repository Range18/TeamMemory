namespace Shared.Contracts.Telegram;

public record TelegramMessageEdited : IntegrationEventBase
{
    public required long ChatId { get; init; }
    public required long MessageId { get; init; }
    public required string NewText { get; init; }
    public required string EditedByUsername { get; init; }
    public string SourceInstance { get; init; } = "default";
    public long? SenderId { get; init; }
    public long? ThreadId { get; init; }
    public long? ReplyToMessageId { get; init; }
    public TelegramReplySnapshot? ReplyToMessage { get; init; }
    public DateTimeOffset? OriginalOccurredAt { get; init; }
    public long? SourceUpdateId { get; init; }
    public string[] SenderAliases { get; init; } = [];
}
