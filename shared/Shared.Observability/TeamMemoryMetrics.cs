using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Prometheus;

namespace Shared.Observability;

/// <summary>One isolated registry per host; labels never include request IDs or raw URLs.</summary>
public sealed class TeamMemoryMetrics
{
    public CollectorRegistry Registry { get; } = Metrics.NewCustomRegistry();
    public IMetricFactory Factory { get; }
    private readonly Counter requests;
    private readonly Histogram duration;

    public TeamMemoryMetrics(string serviceName)
    {
        Registry.SetStaticLabels(new Dictionary<string, string> { ["service"] = serviceName });
        Factory = Metrics.WithCustomRegistry(Registry);
        Factory.CreateGauge("teammemory_service_info", "Running service metrics endpoint.").Set(1);
        string[] labels = ["method", "route", "status_code"];
        requests = Factory.CreateCounter("http_requests_total", "Completed HTTP requests, excluding health and scrape endpoints.", labels);
        duration = Factory.CreateHistogram("http_request_duration_seconds", "HTTP request duration in seconds.",
            new HistogramConfiguration { LabelNames = labels, Buckets = [.005, .01, .025, .05, .1, .25, .5, 1, 2.5, 5, 10] });
    }

    public async Task ObserveHttp(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/metrics") || context.Request.Path.StartsWithSegments("/health"))
        {
            await next(context);
            return;
        }
        var started = Stopwatch.GetTimestamp();
        var failed = false;
        try { await next(context); }
        catch { failed = true; throw; }
        finally
        {
            var method = context.Request.Method.ToUpperInvariant();
            if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" or "CONNECT" or "TRACE"))
                method = "OTHER";
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var status = failed ? 500 : context.Response.StatusCode;
            requests.WithLabels(method, route, status.ToString(System.Globalization.CultureInfo.InvariantCulture)).Inc();
            duration.WithLabels(method, route, status.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Observe(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }
}

public static class MetricsExtensions
{
    public static IServiceCollection AddTeamMemoryMetrics(this IServiceCollection services, string serviceName) =>
        services.AddSingleton(new TeamMemoryMetrics(serviceName));

    public static WebApplication UseTeamMemoryMetrics(this WebApplication app)
    {
        // Route templates are available before recording, including authorization failures.
        app.UseRouting();
        var metrics = app.Services.GetRequiredService<TeamMemoryMetrics>();
        app.Use(next => context => metrics.ObserveHttp(context, next));
        app.MapGet("/metrics", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            await metrics.Registry.CollectAndExportAsTextAsync(context.Response.Body, context.RequestAborted);
        }).AllowAnonymous();
        return app;
    }
}
