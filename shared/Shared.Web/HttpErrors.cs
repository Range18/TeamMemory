using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shared.Observability;

namespace Shared.Web;

public sealed class ApiException(int statusCode) : Exception("HTTP operation rejected.")
{
    public int StatusCode { get; } = statusCode;
}

public static class HttpErrors
{
    public static IServiceCollection AddTeamMemoryHttpErrors(this IServiceCollection services)
    {
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context => AddContext(context.HttpContext, context.ProblemDetails));
        services.AddExceptionHandler<SafeHttpExceptionHandler>();
        services.Configure<ExceptionHandlerOptions>(options => options.SuppressDiagnosticsCallback = _ => true);
        services.Configure<ApiBehaviorOptions>(options => options.InvalidModelStateResponseFactory = context =>
        {
            var problem = new ProblemDetails { Status = 400, Title = "Invalid request fields" };
            AddContext(context.HttpContext, problem);
            return new BadRequestObjectResult(problem) { ContentTypes = { "application/problem+json" } };
        });
        return services;
    }

    public static IApplicationBuilder UseTeamMemoryHttpErrors(this IApplicationBuilder app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages(async context =>
        {
            var http = context.HttpContext;
            await http.RequestServices.GetRequiredService<IProblemDetailsService>().TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = http,
                ProblemDetails = new ProblemDetails { Status = http.Response.StatusCode, Title = ReasonPhrases.GetReasonPhrase(http.Response.StatusCode) }
            });
        });
        return app;
    }

    private static void AddContext(HttpContext http, ProblemDetails problem)
    {
        problem.Extensions["traceId"] = Activity.Current?.TraceId.ToHexString() ?? http.TraceIdentifier;
        problem.Extensions["correlationId"] = CorrelationContext.Current ?? http.TraceIdentifier;
    }
}

public sealed class SafeHttpExceptionHandler(ILogger<SafeHttpExceptionHandler> logger, IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var http = httpContext;
        if (exception is OperationCanceledException && http.RequestAborted.IsCancellationRequested)
        {
            if (!http.Response.HasStarted) http.Response.StatusCode = 499;
            return true;
        }
        if (http.Response.HasStarted) return false;
        var status = exception switch
        {
            ApiException known => known.StatusCode,
            ValidationException or ArgumentException => 400,
            BadHttpRequestException bad => bad.StatusCode,
            HttpRequestException or TimeoutException or OperationCanceledException or System.Data.Common.DbException or IOException => 503,
            _ => 500
        };
        if (status >= 500) logger.LogError("HTTP operation failed with {StatusCode}: {ErrorType}", status, exception.GetType().Name);
        http.Response.StatusCode = status;
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new ProblemDetails { Status = status, Title = ReasonPhrases.GetReasonPhrase(status) }
        });
        return true;
    }
}
