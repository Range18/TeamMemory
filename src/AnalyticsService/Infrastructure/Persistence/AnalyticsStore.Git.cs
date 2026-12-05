using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shared.Contracts.Git;

namespace AnalyticsService.Infrastructure.Persistence;

public sealed partial class AnalyticsStore
{
    public async Task<bool> AcceptGit(GitEventBase message, CancellationToken ct)
    {
        if (!options.Value.RepositoryTeams.TryGetValue(message.RepositoryName, out var team) || string.IsNullOrWhiteSpace(team))
            return false;
        var root = message.RepositoryName.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? message.RepositoryName.TrimEnd('/') : "https://github.com/" + message.RepositoryName.Trim('/');
        var prPath = root.StartsWith("https://gitlab.com/", StringComparison.OrdinalIgnoreCase) ? "/-/merge_requests/" : "/pull/";
        var commitPath = root.StartsWith("https://gitlab.com/", StringComparison.OrdinalIgnoreCase) ? "/-/commit/" : "/commit/";
        var references = message switch
        {
            GitPushCommitted push => push.Commits.Select(c => root + commitPath + c.Sha).Take(100).ToArray(),
            GitPullRequestOpened pr => [root + prPath + pr.PrNumber],
            GitPullRequestClosed pr => [root + prPath + pr.PrNumber],
            GitPullRequestMerged pr => [root + prPath + pr.PrNumber],
            GitPullRequestReviewed pr => [root + prPath + pr.PrNumber],
            GitPullRequestReviewCommentAdded pr => [root + prPath + pr.PrNumber],
            _ => Array.Empty<string>()
        };
        var details = JsonSerializer.Serialize(message, message.GetType());
        if (details.Length > 8000) details = details[..8000] + " [truncated]";
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var reference in references.Distinct())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO external_facts(event_id,team_id,reference,kind,details,occurred_at)
                VALUES({message.EventId},{team},{reference},{message.GetType().Name},{details},{message.OccurredAt.ToUniversalTime()})
                ON CONFLICT(event_id,reference) DO NOTHING
                """, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
