using System.Net;

namespace AnalyticsService.Analysis;

public sealed class LlmDeliveryException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"LLM HTTP status {(int)status}.", null, status)
{
    public bool Permanent => StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
        or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
