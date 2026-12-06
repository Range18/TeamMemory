using System.Reflection;
using IngestionService.Contracts;
using MassTransit;
using Telegram.Bot.Types;

namespace AnalyticsService.Checks;

internal static class TelegramDeliveryChecks
{
    public static async Task Run()
    {
        var update = new Update
        {
            Id = 123,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = -100 },
                From = new User { Id = 7, FirstName = "dev" },
                Text = "Update",
                Date = DateTime.UtcNow
            }
        };
        var endpoint = DispatchProxy.Create<IPublishEndpoint, PublishEndpointProbe>();
        var probe = (PublishEndpointProbe)endpoint;
        var pending = TelegramWebhookPublisher.Publish(update, "bot-a", endpoint, CancellationToken.None);
        if (pending.IsCompleted || probe.Calls != 1) throw new InvalidOperationException("Webhook acknowledged before publication completed.");
        probe.Completion.SetResult();
        var id = await pending;
        if (id != TelegramEventMapper.FromUpdate(update, "bot-a")!.EventId) throw new InvalidOperationException("Publication identity changed.");
        var failingEndpoint = DispatchProxy.Create<IPublishEndpoint, PublishEndpointProbe>();
        var failed = TelegramWebhookPublisher.Publish(update, "bot-a", failingEndpoint, CancellationToken.None);
        ((PublishEndpointProbe)failingEndpoint).Completion.SetException(new IOException("test transport failure"));
        try { await failed; throw new InvalidOperationException("Transport failure was acknowledged as success."); } catch (IOException) { }
        Console.WriteLine("PASS: webhook publication confirmation gate and failed-delivery propagation");
    }
}

public class PublishEndpointProbe : DispatchProxy
{
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls { get; private set; }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.ReturnType != typeof(Task)) throw new NotSupportedException("Unexpected publish endpoint operation.");
        Calls++;
        return Completion.Task;
    }
}
