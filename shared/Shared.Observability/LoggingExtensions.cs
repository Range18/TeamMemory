using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;

namespace Shared.Observability;

public static class LoggingExtensions
{
    public static IHostApplicationBuilder AddTeamMemoryLogging(this IHostApplicationBuilder builder, string serviceName)
    {
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog((_, config) =>
        {
            var levels = builder.Configuration.GetSection("Logging:LogLevel");
            config.MinimumLevel.Is(ParseLevel(levels["Default"], LogEventLevel.Information));
            foreach (var level in levels.GetChildren().Where(l => l.Key != "Default"))
                config.MinimumLevel.Override(level.Key, ParseLevel(level.Value, LogEventLevel.Warning));
            config.Enrich.WithProperty("service", serviceName)
                .Enrich.WithProperty("environment", builder.Environment.EnvironmentName)
                .Enrich.With<ContextEnricher>()
                .WriteTo.Console(new SafeJsonFormatter());
        });
        return builder;
    }

    private static LogEventLevel ParseLevel(string? value, LogEventLevel fallback) => value switch
    {
        "Trace" => LogEventLevel.Verbose,
        "Critical" => LogEventLevel.Fatal,
        "None" => (LogEventLevel)6,
        _ => Enum.TryParse<LogEventLevel>(value, true, out var level) ? level : fallback
    };

    private sealed class ContextEnricher : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            if (CorrelationContext.Current is { } correlation)
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("correlationId", correlation));
            if (Activity.Current is { } activity)
            {
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("traceId", activity.TraceId.ToHexString()));
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("spanId", activity.SpanId.ToHexString()));
            }
        }
    }
}

/// <summary>Fail closed: only reviewed diagnostic fields can leave the process.</summary>
public sealed class SafeJsonFormatter : ITextFormatter
{
    private static readonly HashSet<string> SafeFields = new(StringComparer.Ordinal)
    {
        "service", "environment", "SourceContext", "correlationId", "traceId", "spanId",
        "EventId", "BatchId", "Revision", "Attempt", "ChangeCount", "ContextCount", "UnavailableCount",
        "StatusCode", "ErrorType", "NotificationCount", "RecipientCount", "Outcome"
    };

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var properties = logEvent.Properties.ToDictionary(p => p.Key, p =>
            SafeFields.Contains(p.Key) && p.Value is ScalarValue scalar ? scalar.Value : (object?)"[redacted]");
        var record = new Dictionary<string, object?>
        {
            ["@timestamp"] = logEvent.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["level"] = logEvent.Level.ToString(),
            // Templates must be static. Do not render arbitrary payloads, URLs, scopes or exceptions.
            ["messageTemplate"] = logEvent.MessageTemplate.Text,
            ["exceptionType"] = logEvent.Exception?.GetType().Name,
            ["properties"] = properties
        };
        output.WriteLine(JsonSerializer.Serialize(record));
    }
}
