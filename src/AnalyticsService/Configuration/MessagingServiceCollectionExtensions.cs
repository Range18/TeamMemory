using AnalyticsService.Consumers;
using MassTransit;
using Shared.Contracts.Git;
using Shared.Contracts.Telegram;
using Shared.Observability;

namespace AnalyticsService.Configuration;

public static class MessagingServiceCollectionExtensions
{
    public static IServiceCollection AddAnalyticsMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        var rabbitMq = configuration.GetSection("RabbitMq");

        services.AddMassTransit(registration =>
        {
            registration.AddConsumer<TelegramMessageCreatedConsumer>();
            registration.AddConsumer<GitContextConsumer<GitPushCommitted>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<GitPushCommittedConsumer>());
            registration.AddConsumer<TelegramMessageEditedConsumer>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<TelegramMessageEdited>>());
            registration.AddConsumer<GitContextConsumer<GitPullRequestOpened>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<GitPullRequestOpened>>());
            registration.AddConsumer<GitContextConsumer<GitPullRequestClosed>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<GitPullRequestClosed>>());
            registration.AddConsumer<GitContextConsumer<GitPullRequestMerged>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<GitPullRequestMerged>>());
            registration.AddConsumer<GitContextConsumer<GitPullRequestReviewed>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<GitPullRequestReviewed>>());
            registration.AddConsumer<GitContextConsumer<GitPullRequestReviewCommentAdded>>()
                .Endpoint(e => e.Name = DefaultEndpointNameFormatter.Instance.Consumer<IntegrationEventConsumer<GitPullRequestReviewCommentAdded>>());

            registration.UsingRabbitMq((context, bus) =>
            {
                bus.UseConsumeFilter(typeof(InitializationFilter<>), context);
                bus.UseConsumeFilter(typeof(CorrelationConsumeFilter<>), context);
                bus.UsePublishFilter(typeof(CorrelationPublishFilter<>), context);
                bus.Host(
                    rabbitMq["Host"] ?? "localhost",
                    rabbitMq.GetValue<ushort>("Port", 5672),
                    rabbitMq["VirtualHost"] ?? "/",
                    host =>
                    {
                        host.PublisherConfirmation = true;
                        host.Username(rabbitMq["Username"] ?? "teammemory");
                        host.Password(rabbitMq["Password"] ?? "teammemory");
                    });

                bus.UseMessageRetry(retry =>
                {
                    retry.Ignore<ArgumentException>();
                    retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
                });

                bus.ConfigureEndpoints(context);
            });
        });

        return services;
    }
}
