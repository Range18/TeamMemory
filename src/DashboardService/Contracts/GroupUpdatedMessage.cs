namespace GroupDashboard.Api.Contracts;

// Контракт входящего сообщения от внешнего Telegram-сервиса.
// ManagerTelegramId заполняется при первичной привязке группы к менеджеру.
// Первичная привязка из Mini App приходит отдельным событием TelegramGroupConnected.
public sealed record GroupUpdatedMessage(
    long ChatId,
    string Title,
    string? Username,
    int? MemberCount,
    string Status,
    DateTimeOffset UpdatedAtUtc,
    long? ManagerTelegramId = null);
