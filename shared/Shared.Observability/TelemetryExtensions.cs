using System.Reflection;
using MassTransit.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Shared.Observability;

public static class TelemetryExtensions
{
    public static IHostApplicationBuilder AddTeamMemoryTracing(
        this IHostApplicationBuilder builder,
        string serviceName,
        Action<TracerProviderBuilder>? configureTracing = null)
    {
        var samplingRatio = Math.Clamp(builder.Configuration.GetValue("Telemetry:SamplingRatio", 1.0), 0, 1);
        var serviceVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString();

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName, serviceVersion: serviceVersion)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment.name"] = builder.Environment.EnvironmentName.ToLowerInvariant()
                }))
            .WithTracing(tracing =>
            {
                tracing
                    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(samplingRatio)))
                    .AddSource(TeamMemoryTelemetry.ActivitySourceName)
                    .AddSource(DiagnosticHeaders.DefaultListenerName)
                    .AddHttpClientInstrumentation(options =>
                    {
                        // В URL Telegram API есть bot token, поэтому такие запросы в трейсы не пишем.
                        options.FilterHttpRequestMessage = request =>
                        {
                            var host = request.RequestUri?.Host;
                            return host is null
                                || (!host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase)
                                    && !host.EndsWith(".telegram.org", StringComparison.OrdinalIgnoreCase));
                        };
                    })
                    .AddProcessor(new TracePrivacyProcessor())
                    .AddOtlpExporter();

                configureTracing?.Invoke(tracing);
            });

        return builder;
    }
}
