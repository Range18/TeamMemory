using AnalyticsService.Infrastructure.Persistence;
using MassTransit;
using Shared.Contracts.Telegram;

namespace AnalyticsService.Consumers;

public sealed class TelegramMessageEditedConsumer(AnalyticsStore store) : IConsumer<TelegramMessageEdited>
{
    public Task Consume(ConsumeContext<TelegramMessageEdited> context) => store.AcceptEdit(context.Message, context.CancellationToken);
}
