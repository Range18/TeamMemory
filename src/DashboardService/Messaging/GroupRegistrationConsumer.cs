using MassTransit;
using Shared.Contracts.Telegram;

namespace GroupDashboard.Api.Messaging;

public sealed class GroupRegistrationConsumer(
    GroupRegistrar registrar,
    ILogger<GroupRegistrationConsumer> logger) : IConsumer<TelegramGroupConnected>
{
    public async Task Consume(ConsumeContext<TelegramGroupConnected> context)
    {
        var message = context.Message;
        Validate(message);

        var changed = await registrar.RegisterAsync(
            message.ChatId,
            message.Title,
            message.Username,
            message.MemberCount,
            message.Status,
            message.OccurredAt,
            message.ManagerTelegramId,
            context.CancellationToken);

        if (changed)
        {
            logger.LogInformation(
                "Telegram group {ChatId} connected by manager {ManagerTelegramId}",
                message.ChatId,
                message.ManagerTelegramId);
        }
    }

    private static void Validate(TelegramGroupConnected message)
    {
        if (message.ChatId == 0)
            throw new InvalidDataException("ChatId must not be zero.");
        if (string.IsNullOrWhiteSpace(message.Title) || message.Title.Length > 256)
            throw new InvalidDataException("Title is required and must be at most 256 characters.");
        if (message.Username?.Length > 64)
            throw new InvalidDataException("Username must be at most 64 characters.");
        if (message.MemberCount is < 0)
            throw new InvalidDataException("MemberCount must not be negative.");
        if (message.ManagerTelegramId <= 0)
            throw new InvalidDataException("ManagerTelegramId must be positive.");
        if (string.IsNullOrWhiteSpace(message.Status) || message.Status.Length > 32)
            throw new InvalidDataException("Status is required and must be at most 32 characters.");
        if (message.OccurredAt == default)
            throw new InvalidDataException("OccurredAt is required.");
    }
}
