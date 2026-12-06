using System.Globalization;
using System.Text;
using RabbitMQ.Client;

internal static class RabbitDeliveryChecks
{
    public static async Task Run()
    {
        // Dedicated test broker only: production RabbitMq settings and .env are never read.
        var factory = new ConnectionFactory
        {
            HostName = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_HOST") ?? "localhost",
            Port = int.Parse(Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_PORT") ?? "5673", CultureInfo.InvariantCulture),
            UserName = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_USER") ?? "teammemory",
            Password = Environment.GetEnvironmentVariable("ANALYTICS_CHECKS_RABBIT_PASSWORD") ?? "teammemory",
            AutomaticRecoveryEnabled = false
        };
        var queue = "analytics-delivery-checks-" + Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString();
        var body = Encoding.UTF8.GetBytes("isolated-check");
        try
        {
            await using (var connection = await factory.CreateConnectionAsync())
            await using (var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)))
            {
                await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
                await channel.BasicPublishAsync("", queue, mandatory: true,
                    basicProperties: new BasicProperties { MessageId = id, Persistent = true }, body: body);
                var delivered = await Get(channel, queue);
                Assert(delivered.BasicProperties.MessageId == id && delivered.Body.Span.SequenceEqual(body), "Publication changed identity/body.");
                // Closing an unacked delivery reproduces loss of the receiver session before acknowledgement.
                await connection.CloseAsync();
            }
            await using (var connection = await factory.CreateConnectionAsync())
            await using (var channel = await connection.CreateChannelAsync())
            {
                var redelivered = await Get(channel, queue);
                Assert(redelivered.Redelivered && redelivered.BasicProperties.MessageId == id, "Unacked event was not redelivered.");
                await channel.BasicAckAsync(redelivered.DeliveryTag, multiple: false);
                Assert(await channel.BasicGetAsync(queue, autoAck: false) is null, "Acknowledged delivery remained queued.");
            }
        }
        finally
        {
            await using var connection = await factory.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false);
        }
        Console.WriteLine("PASS: real RabbitMQ publisher confirmation, persistent identity, unacked redelivery and acknowledgement");
    }

    private static async Task<BasicGetResult> Get(IChannel channel, string queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = await channel.BasicGetAsync(queue, autoAck: false, timeout.Token);
            if (message is not null) return message;
            await Task.Delay(50, timeout.Token);
        }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
