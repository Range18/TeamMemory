using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Shared.Observability;

public static class CorrelationContext
{
    public const string HeaderName = "X-Correlation-ID";
    public const string MessageHeader = "tm-correlation-id";
    private static readonly AsyncLocal<string?> CurrentValue = new();
    public static string? Current => CurrentValue.Value;

    public static bool IsValid(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static IDisposable Push(string? value)
    {
        var previous = Current;
        CurrentValue.Value = IsValid(value) ? value : Guid.NewGuid().ToString("N");
        return new Restore(() => CurrentValue.Value = previous);
    }

    public static IApplicationBuilder UseTeamMemoryCorrelation(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        using var correlation = Push(http.Request.Headers[HeaderName].ToString());
        var id = Current!;
        http.Response.OnStarting(() =>
        {
            http.Response.Headers[HeaderName] = id;
            return Task.CompletedTask;
        });
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TeamMemory.Http");
        try
        {
            await next(http);
            logger.LogInformation("HTTP request completed with {StatusCode}", http.Response.StatusCode);
        }
        catch (Exception exception)
        {
            logger.LogError("HTTP request failed: {ErrorType}", exception.GetType().Name);
            throw;
        }
    });

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

public sealed class CorrelationConsumeFilter<T>(ILogger<CorrelationConsumeFilter<T>> logger) : IFilter<ConsumeContext<T>> where T : class
{
    public async Task Send(ConsumeContext<T> context, IPipe<ConsumeContext<T>> next)
    {
        using var correlation = CorrelationContext.Push(context.Headers.Get<string>(CorrelationContext.MessageHeader)
            ?? context.CorrelationId?.ToString("N") ?? context.MessageId?.ToString("N"));
        logger.LogInformation("Consuming message {EventId}", context.MessageId);
        await next.Send(context);
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("correlation");
}

public sealed class CorrelationPublishFilter<T> : IFilter<PublishContext<T>> where T : class
{
    public Task Send(PublishContext<T> context, IPipe<PublishContext<T>> next)
    {
        if (CorrelationContext.Current is { } id) context.Headers.Set(CorrelationContext.MessageHeader, id);
        return next.Send(context);
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("correlation");
}
