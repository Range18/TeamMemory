using GroupDashboard.Api.Contracts;
using MassTransit;

namespace GroupDashboard.Api.Messaging;

public sealed class GroupUpdatesConsumer(
    GroupRegistrar registrar,
    ILogger<GroupUpdatesConsumer> logger) : IConsumer<GroupUpdatedMessage>
{
    public async Task Consume(ConsumeContext<GroupUpdatedMessage> context)
    {
        var message = context.Message;
        Validate(message);

        var changed = await registrar.RegisterAsync(
            message.ChatId,
            message.Title,
            message.Username,
            message.MemberCount,
            message.Status,
            message.UpdatedAtUtc,
            message.ManagerTelegramId,
            context.CancellationToken);

        if (changed)
        {
            logger.LogInformation(
                "Updated Telegram group {ChatId} from RabbitMQ event.",
                message.ChatId);
        }
    }

    private static void Validate(GroupUpdatedMessage message)
    {
        if (message.ChatId == 0)
            throw new InvalidDataException("ChatId must not be zero.");
        if (string.IsNullOrWhiteSpace(message.Title) || message.Title.Length > 256)
            throw new InvalidDataException("Title is required and must be at most 256 characters.");
        if (message.MemberCount is < 0)
            throw new InvalidDataException("MemberCount must not be negative.");
        if (string.IsNullOrWhiteSpace(message.Status) || message.Status.Length > 32)
            throw new InvalidDataException("Status is required and must be at most 32 characters.");
        if (message.UpdatedAtUtc == default)
            throw new InvalidDataException("UpdatedAtUtc is required.");
        if (message.ManagerTelegramId is <= 0)
            throw new InvalidDataException("ManagerTelegramId must be positive when specified.");
    }
}
