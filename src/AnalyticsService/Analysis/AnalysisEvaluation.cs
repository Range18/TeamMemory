namespace AnalyticsService.Analysis;

public sealed record ExpectedSignal(string Action, Guid[] EvidenceEventIds)
{
    public Guid? TaskId { get; init; }
    public long? EmployeeId { get; init; }
    public bool NewTask { get; init; }
}

public sealed record AnalysisEvaluationCase(string Name, AnalysisInput Input, ExpectedSignal[] Expected);
public sealed record SignalScore(int TruePositive, int FalsePositive, int FalseNegative)
{
    public double Precision => TruePositive + FalsePositive == 0 ? 1 : (double)TruePositive / (TruePositive + FalsePositive);
    public double Recall => TruePositive + FalseNegative == 0 ? 1 : (double)TruePositive / (TruePositive + FalseNegative);
}

public sealed record AnalysisCaseScore(string Name, SignalScore Detected, SignalScore Applied,
    int DeferredChanges, int Candidates, string? Error)
{
    public Dictionary<string, SignalScore> ByAction { get; init; } = [];
}

public static class AnalysisEvaluation
{
    public static async Task<AnalysisCaseScore[]> Run(AnalysisEvaluationCase[] cases, IMessageBatchAnalyzer analyzer,
        double minimumConfidence, double riskMultiplier, CancellationToken ct)
    {
        if (cases.Length == 0 || cases.Any(c => string.IsNullOrWhiteSpace(c.Name))
            || cases.Select(c => c.Name).Distinct().Count() != cases.Length)
            throw new ArgumentException("Nonempty cases with unique names required.");
        var scores = new List<AnalysisCaseScore>();
        foreach (var item in cases)
        {
            try
            {
                var result = await analyzer.Analyze(item.Input, ct);
                var applied = AnalysisPlanner.Plan(item.Input, result, minimumConfidence, riskMultiplier);
                var detected = Signals(result.Changes, result.Candidates).ToArray();
                var committed = Signals(applied.Changes.Select(c => c.Change).ToArray(), []).ToArray();
                scores.Add(new(item.Name, Score(item.Expected, detected),
                    Score(item.Expected.Where(s => !s.Action.StartsWith("candidate:", StringComparison.Ordinal)).ToArray(), committed),
                    applied.Review?.Changes.Length ?? 0, applied.Review?.Candidates.Length ?? 0, null)
                {
                    ByAction = item.Expected.Concat(detected).Select(s => s.Action).Distinct().ToDictionary(action => action,
                        action => Score(item.Expected.Where(s => s.Action == action).ToArray(), detected.Where(s => s.Action == action).ToArray()))
                });
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // Include neither message text nor HTTP exception text, which could contain credentials.
                scores.Add(new(item.Name, new(0, 0, item.Expected.Length), new(0, 0, item.Expected.Length),
                    0, 0, exception.GetType().Name));
            }
        }
        return scores.ToArray();
    }

    public static SignalScore Score(ExpectedSignal[] expected, ExpectedSignal[] actual)
    {
        var remaining = actual.ToList();
        var matches = 0;
        // Most constrained expectations first so a generic label cannot consume a scoped match.
        foreach (var signal in expected.OrderByDescending(s => (s.TaskId != null ? 1 : 0) + (s.EmployeeId != null ? 1 : 0)))
        {
            var index = remaining.FindIndex(a => a.Action == signal.Action && a.TaskId == signal.TaskId
                && a.NewTask == signal.NewTask && (signal.EmployeeId is null || a.EmployeeId == signal.EmployeeId)
                && a.EvidenceEventIds.ToHashSet().SetEquals(signal.EvidenceEventIds));
            if (index < 0) continue;
            matches++;
            remaining.RemoveAt(index);
        }
        return new(matches, remaining.Count, expected.Length - matches);
    }

    private static IEnumerable<ExpectedSignal> Signals(AnalysisChange[] changes, AnalysisCandidate[] candidates) =>
        changes.Select(c => new ExpectedSignal(c.Action, c.EvidenceEventIds)
        { TaskId = c.TaskId, EmployeeId = c.EmployeeId, NewTask = c.NewTaskRef != null })
        .Concat(candidates.Select(c => new ExpectedSignal("candidate:" + c.Kind, c.EvidenceEventIds) { TaskId = c.TaskId }));
}
