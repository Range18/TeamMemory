using System.Diagnostics;
using OpenTelemetry;

namespace Shared.Observability;

/// <summary>Authentication query strings and exception payloads must not reach OTLP.</summary>
public sealed class TracePrivacyProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (data.Status == ActivityStatusCode.Error && data.StatusDescription is not null)
            data.SetStatus(ActivityStatusCode.Error, "operation_failed");
        foreach (var tag in data.TagObjects.ToArray())
        {
            if (tag.Key is "url.query" or "exception.message" or "exception.stacktrace")
                data.SetTag(tag.Key, null);
            else if (tag.Key is "url.full" or "http.url" or "http.target" && tag.Value is string url)
                data.SetTag(tag.Key, url.Split('?', '#')[0]);
        }
    }
}
