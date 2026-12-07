namespace Shared.Web.Authentication;

public interface IVerifiedTelegramUserStore
{
    Task Touch(long telegramId, CancellationToken ct);
}
