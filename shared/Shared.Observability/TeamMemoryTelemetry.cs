using System.Diagnostics;

namespace Shared.Observability;

public static class TeamMemoryTelemetry
{
    public const string ActivitySourceName = "TeamMemory";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");

    /// <summary>
    /// Текущий W3C traceparent, если запрос уже находится внутри трассы.
    /// </summary>
    public static string? CurrentTraceParent =>
        Activity.Current is { Id: { Length: > 0 } id } && id.StartsWith("00-", StringComparison.Ordinal)
            ? id
            : null;

    public static Activity? StartActivity(string name, ActivityKind kind, string? traceParent)
    {
        if (TryParseParent(traceParent, out var parent))
            return ActivitySource.StartActivity(name, kind, parent);

        return ActivitySource.StartActivity(name, kind);
    }

    public static bool TryParseParent(string? traceParent, out ActivityContext context)
    {
        context = default;
        return !string.IsNullOrWhiteSpace(traceParent)
            && ActivityContext.TryParse(traceParent, null, isRemote: true, out context);
    }
}
