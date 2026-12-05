namespace AnalyticsService.Processing;

// Optional failure-injection seam for crash/recovery integration checks. Not registered in production.
public interface IProcessingCheckpoint
{
    void Hit(string stage);
}
