namespace Shared.Contracts.Telegram;

public record TelegramMessageCreated : IntegrationEventBase
{
    public required long ChatId { get; init; }
    public required long MessageId { get; init; }
    public required string SenderUsername { get; init; }
    public string[] SenderAliases { get; init; } = [];
    public required string Text { get; init; }
    public long? ReplyToMessageId { get; init; }
    public TelegramReplySnapshot? ReplyToMessage { get; init; }
    public long? SenderId { get; init; }
    public long? ThreadId { get; init; }
    public string SourceInstance { get; init; } = "default";
}

// A snapshot is context, not a separately published integration event.
public sealed record TelegramReplySnapshot
{
    public required long ChatId { get; init; }
    public required long MessageId { get; init; }
    public long? ThreadId { get; init; }
    public long? SenderId { get; init; }
    public string? SenderUsername { get; init; }
    public string? Text { get; init; }
    public DateTimeOffset? OccurredAt { get; init; }
}
