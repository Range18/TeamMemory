namespace AnalyticsService.Analysis;

/// <summary>Separates uncertain signals without partially committing a task's dependent changes.</summary>
public static class AnalysisPlanner
{
    public static AppliedAnalysis Plan(AnalysisInput input, AnalysisResult result, double minimumConfidence,
        double riskMultiplier = 1.5)
    {
        // Old snapshots retain their original all-or-nothing semantics.
        if (result.SchemaVersion != 2)
            return TaskChangeApplier.Apply(input, result, minimumConfidence, riskMultiplier);
        if (result.Changes is null || result.Candidates is null || result.Ambiguities is null)
            throw new AnalysisValidationException("Changes, candidates and ambiguities are required.");

        var known = new Dictionary<string, AnalysisChange>();
        foreach (var change in result.Changes)
        {
            if (change is null || string.IsNullOrWhiteSpace(change.ChangeRef)
                || !known.TryAdd(change.ChangeRef, change) || change.DependsOn is null
                || !double.IsFinite(change.Confidence) || change.Confidence is < 0 or > 1)
                throw new AnalysisValidationException("Invalid or duplicate change reference/confidence.");
            ValidateEvidence(input, change.EvidenceEventIds);
        }
        foreach (var change in result.Changes)
            if (change.DependsOn.Any(id => string.IsNullOrWhiteSpace(id) || !known.ContainsKey(id) || id == change.ChangeRef))
                throw new AnalysisValidationException("Unknown or self-referencing dependency.");
        foreach (var candidate in result.Candidates)
        {
            if (candidate is null || candidate.Kind is not ("task" or "blocker" or "risk" or "update")
                || !ValidText(candidate.Description) || !ValidText(candidate.Reason)
                || candidate.TaskId is { } id && !input.Tasks.Any(t => t.Id == id && t.TeamId == input.TeamId))
                throw new AnalysisValidationException("Invalid candidate.");
            ValidateEvidence(input, candidate.EvidenceEventIds);
        }

        // All operations on one task, and all explicit cross-task dependencies, form one unit.
        var parents = result.Changes.ToDictionary(c => c.ChangeRef, c => c.ChangeRef);
        string Root(string id) { while (parents[id] != id) id = parents[id]; return id; }
        void Join(string a, string b) { parents[Root(a)] = Root(b); }
        string Target(AnalysisChange c) => c.TaskId is { } id ? "task:" + id : "new:" + c.NewTaskRef;
        foreach (var group in result.Changes.GroupBy(Target))
            foreach (var change in group.Skip(1)) Join(group.First().ChangeRef, change.ChangeRef);
        foreach (var change in result.Changes)
            foreach (var dependency in change.DependsOn) Join(change.ChangeRef, dependency);

        var tasks = new List<TrackedTask>();
        var changes = new List<AppliedChange>();
        var events = new List<Shared.Contracts.Analytics.TaskAnalyticsEvent>();
        var deferred = new List<AnalysisChange>();
        var reasons = new List<string>(result.Ambiguities);
        foreach (var group in result.Changes.GroupBy(c => Root(c.ChangeRef)))
        {
            var unit = group.ToArray();
            try
            {
                // Unscoped legacy ambiguities cannot safely be associated with an independent unit.
                if (result.Ambiguities.Length > 0 || result.Candidates.Any(c => c.TaskId is { } id
                        && unit.Any(change => change.TaskId == id)))
                    throw new AnalysisValidationException("Unresolved ambiguity affects this task.");
                var ordered = new List<AnalysisChange>();
                var remaining = unit.ToList();
                var dependencies = unit.ToDictionary(c => c.ChangeRef, c => c.DependsOn.ToHashSet());
                foreach (var target in unit.GroupBy(Target))
                {
                    // Preserve task lifecycle order even when waiting on another task's change.
                    var sequence = target.OrderBy(c => c.Action == "create_task" ? 0 : 1).ToArray();
                    for (var index = 1; index < sequence.Length; index++)
                        dependencies[sequence[index].ChangeRef].Add(sequence[index - 1].ChangeRef);
                }
                while (remaining.Count > 0)
                {
                    var next = remaining.FirstOrDefault(c => dependencies[c.ChangeRef].All(d => ordered.Any(o => o.ChangeRef == d)));
                    if (next is null) throw new AnalysisValidationException("Cyclic change dependencies.");
                    ordered.Add(next);
                    remaining.Remove(next);
                }
                var applied = TaskChangeApplier.Apply(input, new AnalysisResult
                {
                    SchemaVersion = 2,
                    Changes = ordered.ToArray(),
                    Ambiguities = []
                }, minimumConfidence, riskMultiplier);
                tasks.AddRange(applied.Tasks);
                changes.AddRange(applied.Changes);
                events.AddRange(applied.Events);
            }
            catch (AnalysisValidationException exception)
            {
                deferred.AddRange(unit);
                reasons.Add($"{group.Key}: {exception.Message}");
            }
        }
        return new AppliedAnalysis(tasks.ToArray(), changes.ToArray(), events.ToArray())
        {
            Review = deferred.Count > 0 || result.Candidates.Length > 0 || reasons.Count > 0
                ? new(deferred.ToArray(), result.Candidates, reasons.ToArray()) : null
        };
    }

    private static bool ValidText(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 2000;

    private static void ValidateEvidence(AnalysisInput input, Guid[]? ids)
    {
        if (ids is null || ids.Length == 0 || ids.Any(id => !input.Messages.Any(m => m.EventId == id)))
            throw new AnalysisValidationException("New evidence is required for every change and candidate.");
    }
}
