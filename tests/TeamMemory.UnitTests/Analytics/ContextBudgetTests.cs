using AnalyticsService.Analysis;

namespace TeamMemory.UnitTests.Analytics;

public sealed class ContextBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LeavesFittingInputUntouched()
    {
        var input = Input();
        var result = ContextBudget.Fit(input, (int)ContextBudget.Size(input, 100), 100);
        Assert.Equal(AnalysisJson.Write(input), AnalysisJson.Write(result));
    }

    [Fact]
    public void RemovesUnreferencedParticipantsFirst()
    {
        var input = Input() with { Participants = [new(7, ["developer"]), new(8, ["ghost"])] };
        var expected = input with
        {
            Participants = [input.Participants[0]],
            Truncations = ["unreferenced_participants_removed"]
        };
        var result = ContextBudget.Fit(input, (int)ContextBudget.Size(expected, 100), 100);

        Assert.Single(result.Participants);
        Assert.Equal("unreferenced_participants_removed", Assert.Single(result.Truncations));
    }

    [Fact]
    public void RemovesRecentContextButKeepsReplyContext()
    {
        var input = Input() with
        {
            ContextMessages =
            [
                new(1, Guid.NewGuid(), 7, "dev", "recent", Now, false) { Reasons = ["recent"] }
            ]
        };
        var expected = input with { ContextMessages = [], Truncations = ["recent_messages_removed"] };
        var result = ContextBudget.Fit(input, (int)ContextBudget.Size(expected, 100), 100);

        Assert.Empty(result.ContextMessages);
        Assert.Equal("recent_messages_removed", Assert.Single(result.Truncations));

        var replyOnly = input with
        {
            ContextMessages =
            [
                new(1, Guid.NewGuid(), 7, "dev", "reply", Now, false) { Reasons = ["reply"] }
            ]
        };
        Assert.Throws<AnalysisValidationException>(() => ContextBudget.Fit(replyOnly, 1, 100));
    }

    [Fact]
    public void RemovesExternalDetailsAndTaskHistory()
    {
        var input = Input() with
        {
            ExternalObjects = [new("https://github.com/acme/app/pull/1", true, "pull_request", "large details", [])],
            TaskHistory = [new(Guid.NewGuid(), "record_progress", "old", Now.AddDays(-1), [])]
        };
        var expected = input with
        {
            ExternalObjects = [input.ExternalObjects[0] with { Details = null }],
            TaskHistory = [],
            Truncations = ["external_details_removed", "task_history_removed"]
        };

        var result = ContextBudget.Fit(input, (int)ContextBudget.Size(expected, 100), 100);

        Assert.Null(Assert.Single(result.ExternalObjects).Details);
        Assert.Empty(result.TaskHistory);
        Assert.Contains("external_details_removed", result.Truncations);
        Assert.Contains("task_history_removed", result.Truncations);
    }

    [Fact]
    public void ThrowsWhenRequiredContextExceedsBudget()
    {
        var input = Input() with
        {
            ContextMessages =
            [
                new(1, Guid.NewGuid(), 7, "dev", "reply", Now, false) { Reasons = ["reply"] }
            ]
        };

        var exception = Assert.Throws<AnalysisValidationException>(() => ContextBudget.Fit(input, 1, 100));
        Assert.Equal("request_budget_exceeded_by_required_context", exception.Message);
    }

    private static AnalysisInput Input() => new(Guid.NewGuid(), "team-a",
        [new AnalysisMessage(Guid.NewGuid(), 1, 7, "developer", "Work update", Now)], []);
}
