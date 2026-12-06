using Prometheus;
using Shared.Observability;

namespace AnalyticsService.Processing;

public sealed class AnalyticsMetrics
{
    public static readonly string[] BatchStatuses = ["ready", "failed", "needs_review", "applied", "skipped"];
    private readonly Counter completed;
    private readonly Counter attempts;
    private readonly Histogram duration;
    private readonly Counter outboxDelivery;
    private readonly Gauge pending;
    private readonly Gauge batches;
    private readonly Gauge inbox;
    private readonly Gauge outbox;
    private readonly Gauge collectSuccess;
    private readonly Gauge lastSuccess;

    public AnalyticsMetrics(TeamMemoryMetrics metrics)
    {
        var factory = metrics.Factory;
        attempts = factory.CreateCounter("analytics_batch_attempts_total", "LLM attempts started by this process.");
        completed = factory.CreateCounter("analytics_batch_process_total", "Batch processing invocations by final outcome.", ["result"]);
        duration = factory.CreateHistogram("analytics_batch_duration_seconds", "Batch processing duration including LLM and DB.",
            new HistogramConfiguration { LabelNames = ["result"], Buckets = [.1, .5, 1, 5, 15, 30, 60, 120, 300, 600] });
        outboxDelivery = factory.CreateCounter("analytics_outbox_delivery_total", "Outbox delivery attempts by outcome.", ["result"]);
        pending = factory.CreateGauge("tasks_pending_total", "Pending analysis jobs: DB batches in ready state, including delayed retries. Gauge, not counter.");
        batches = factory.CreateGauge("analytics_batches", "Database batches by bounded state.", ["status"]);
        inbox = factory.CreateGauge("analytics_inbox_pending", "Unassigned, non-superseded inbox messages.");
        outbox = factory.CreateGauge("analytics_outbox_pending", "Unpublished database outbox messages.");
        collectSuccess = factory.CreateGauge("analytics_backlog_collect_success", "1 if the most recent database snapshot succeeded, otherwise 0.");
        lastSuccess = factory.CreateGauge("analytics_backlog_last_success_timestamp_seconds", "Unix time of last successful backlog snapshot; 0 before first success.");
        // Unknown backlog must not look like a successfully observed empty database.
        pending.Set(double.NaN);
        inbox.Set(double.NaN);
        outbox.Set(double.NaN);
        foreach (var status in BatchStatuses) batches.WithLabels(status).Set(double.NaN);
        foreach (var result in new[] { "applied", "failed", "needs_review", "reanalyse", "retry", "cancelled", "error" })
            completed.WithLabels(result).Inc(0);
        foreach (var result in new[] { "published", "error", "cancelled" }) outboxDelivery.WithLabels(result).Inc(0);
    }

    public void BeginAttempt() => attempts.Inc();
    public void CompleteBatch(string result, double seconds)
    {
        completed.WithLabels(result).Inc();
        duration.WithLabels(result).Observe(seconds);
    }
    public void OutboxDelivery(string result) => outboxDelivery.WithLabels(result).Inc();

    public void Snapshot(IReadOnlyDictionary<string, long> counts, long inboxCount, long outboxCount)
    {
        foreach (var status in BatchStatuses) batches.WithLabels(status).Set(counts.GetValueOrDefault(status));
        pending.Set(counts.GetValueOrDefault("ready"));
        inbox.Set(inboxCount);
        outbox.Set(outboxCount);
        lastSuccess.Set(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        collectSuccess.Set(1);
    }

    public void SnapshotFailed() => collectSuccess.Set(0); // Keep the last known values and timestamp.
}
