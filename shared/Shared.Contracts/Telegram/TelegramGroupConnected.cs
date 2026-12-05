namespace Shared.Contracts.Telegram;

// Событие первичной привязки группы: пользователь выбрал чат в Mini App,
// и Telegram прислал боту chat_shared.
public sealed record TelegramGroupConnected : IntegrationEventBase
{
    public required long ChatId { get; init; }
    public required string Title { get; init; }
    public string? Username { get; init; }
    public int? MemberCount { get; init; }
    public required long ManagerTelegramId { get; init; }
    public required string Status { get; init; }
    public int? RequestId { get; init; }
    public string SourceInstance { get; init; } = "default";
}
