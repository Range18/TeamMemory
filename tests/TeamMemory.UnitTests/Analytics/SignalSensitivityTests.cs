using AnalyticsService.Analysis;
using Shared.Contracts.Analytics;

namespace TeamMemory.UnitTests.Analytics;

public sealed class SignalSensitivityTests
{
    private static AnalysisInput Input() => new(Guid.NewGuid(), "team",
        [new(Guid.NewGuid(), 1, 7, "dev", "Рабочий отчёт", DateTimeOffset.UtcNow)],
        [Task("Экспорт отчётов CSV"), Task("Интеграция платёжного API")]);

    private static TrackedTask Task(string title) => new()
    {
        Id = Guid.NewGuid(),
        TeamId = "team",
        EmployeeId = 8,
        Title = title,
        StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
        LastActivityAt = DateTimeOffset.UtcNow.AddHours(-1),
        Version = 3
    };

    private static AnalysisChange Change(AnalysisInput input, Guid? taskId, string action, string? description = "Факт") => new()
    {
        ChangeRef = Guid.NewGuid().ToString(),
        Action = action,
        Description = description,
        TaskId = taskId,
        Confidence = .99,
        EvidenceEventIds = [input.Messages[0].EventId]
    };

    private static AppliedAnalysis Plan(AnalysisInput input, params AnalysisChange[] changes) => AnalysisPlanner.Plan(input,
        new() { SchemaVersion = 2, Changes = changes, Ambiguities = [] }, .85);

    [Fact]
    public void DefersEntireTaskUnitButAppliesIndependentTask()
    {
        var input = Input();
        var original = AnalysisJson.Write(input);
        var result = Plan(input,
            Change(input, input.Tasks[0].Id, "add_blocker"),
            Change(input, input.Tasks[0].Id, "set_next_step") with { Confidence = .6 },
            Change(input, input.Tasks[1].Id, "record_progress"));
        Assert.Equal(input.Tasks[1].Id, Assert.Single(result.Tasks).Id);
        Assert.Equal(2, result.Review!.Changes.Length);
        Assert.Single(result.Changes);
        Assert.Equal(original, AnalysisJson.Write(input));
    }

    [Fact]
    public void RejectsDependentCreationTogetherAndPropagatesCrossTaskDependencies()
    {
        var input = Input();
        var create = Change(input, null, "create_task") with
        { NewTaskRef = "new", EmployeeId = 7, Title = "Отчёт", Confidence = .7 };
        var blocker = Change(input, null, "add_blocker") with { NewTaskRef = "new" };
        var dependent = Change(input, input.Tasks[0].Id, "record_progress") with { DependsOn = [create.ChangeRef] };
        var result = Plan(input, create, blocker, dependent);
        Assert.Empty(result.Tasks);
        Assert.Empty(result.Events);
        Assert.Equal(3, result.Review!.Changes.Length);
    }

    [Fact]
    public void AppliesForwardDependenciesAndDefersCycles()
    {
        var input = Input();
        var first = Change(input, input.Tasks[0].Id, "record_progress");
        var second = Change(input, input.Tasks[1].Id, "record_progress") with { DependsOn = [first.ChangeRef] };
        var result = Plan(input, second, first);
        Assert.Equal(2, result.Tasks.Length);
        Assert.Null(result.Review);
        var cyclic = Plan(input, first with { DependsOn = [second.ChangeRef] }, second);
        Assert.Empty(cyclic.Tasks);
        Assert.Equal(2, cyclic.Review!.Changes.Length);
    }

    [Fact]
    public void PreservesLifecycleOrderWhileWaitingOnAnotherTask()
    {
        var input = Input();
        var other = Change(input, input.Tasks[1].Id, "record_progress");
        var add = Change(input, input.Tasks[0].Id, "add_blocker", "API") with { DependsOn = [other.ChangeRef] };
        var resolve = Change(input, input.Tasks[0].Id, "resolve_blocker", "API");
        var done = Change(input, input.Tasks[0].Id, "set_status") with { Status = "done" };
        var result = Plan(input, add, resolve, done, other);
        Assert.Null(result.Review);
        Assert.Equal("done", result.Tasks.Single(t => t.Id == input.Tasks[0].Id).Status);
        var creation = Change(input, null, "create_task") with { NewTaskRef = "new", EmployeeId = 7, Title = "Отчёт" };
        var child = Change(input, null, "add_risk") with { NewTaskRef = "new" };
        Assert.Null(Plan(input, child, creation).Review);
    }

    [Fact]
    public void ScopedCandidateDefersOnlyItsTaskAndUnknownAssigneeRemainsVisible()
    {
        var input = Input();
        var candidate = new AnalysisCandidate
        {
            Kind = "blocker",
            Description = "Нужен токен",
            Reason = "Неясно, остановлена ли работа",
            EvidenceEventIds = [input.Messages[0].EventId],
            TaskId = input.Tasks[0].Id
        };
        var result = AnalysisPlanner.Plan(input, new()
        {
            SchemaVersion = 2,
            Ambiguities = [],
            Candidates = [candidate, candidate with { Kind = "task", TaskId = null, Reason = "Неизвестен исполнитель" }],
            Changes = [Change(input, input.Tasks[0].Id, "record_progress"), Change(input, input.Tasks[1].Id, "add_risk")]
        }, .85);
        Assert.Equal(input.Tasks[1].Id, Assert.Single(result.Tasks).Id);
        Assert.Equal(2, result.Review!.Candidates.Length);
        Assert.Single(result.Review.Changes);
    }

    [Fact]
    public void RejectsForgedEvidenceReferencesAndRetainsLegacyAtomicSemantics()
    {
        var input = Input();
        var change = Change(input, input.Tasks[0].Id, "record_progress");
        Assert.Throws<AnalysisValidationException>(() => Plan(input, change with { EvidenceEventIds = [Guid.NewGuid()] }));
        Assert.Throws<AnalysisValidationException>(() => Plan(input, change, change));
        Assert.Throws<AnalysisValidationException>(() => Plan(input, change with { DependsOn = ["missing"] }));
        Assert.Throws<AnalysisValidationException>(() => AnalysisPlanner.Plan(input, new()
        { SchemaVersion = 1, Changes = [change with { Confidence = .7 }], Ambiguities = [] }, .85));
        Assert.Throws<AnalysisValidationException>(() => AnalysisPlanner.Plan(input, new()
        {
            SchemaVersion = 2,
            Changes = [],
            Ambiguities = [],
            Candidates = [new()
            { Kind = "risk", Description = "Факт", Reason = "Неясная задача", EvidenceEventIds = [Guid.NewGuid()] }]
        }, .85));
    }

    [Fact]
    public void SemanticRisksSurviveRecalculationAndEmitOnlyOnTransition()
    {
        var input = Input();
        var result = Plan(input, Change(input, input.Tasks[0].Id, "add_risk", "API может сорвать релиз"));
        var task = Assert.Single(result.Tasks);
        Assert.True(task.AtRisk);
        Assert.Null(task.EstimateDays);
        Assert.Single(result.Events.OfType<TaskAtRisk>());
        Assert.True(TaskChangeApplier.IsAtRisk(task, DateTimeOffset.UtcNow.AddDays(1), 1.5));
        input = input with { Tasks = [task], Messages = [input.Messages[0] with { OccurredAt = task.LastActivityAt.AddSeconds(1) }] };
        var duplicate = Plan(input, Change(input, task.Id, "add_risk", "API может сорвать релиз"));
        Assert.Single(Assert.Single(duplicate.Tasks).Risks);
        Assert.Empty(duplicate.Events.OfType<TaskAtRisk>());
        var resolved = Plan(input, Change(input, task.Id, "resolve_risk", "API может сорвать релиз"));
        Assert.False(Assert.Single(resolved.Tasks).AtRisk);
        task.EstimateDays = .01;
        var overdue = Plan(input, Change(input, task.Id, "resolve_risk", "API может сорвать релиз"));
        Assert.True(Assert.Single(overdue.Tasks).AtRisk);
        task.Status = "done";
        Assert.False(TaskChangeApplier.IsAtRisk(task, DateTimeOffset.UtcNow, 1.5));
        task.Status = "in_progress";
        task.Archived = true;
        Assert.False(TaskChangeApplier.IsAtRisk(task, DateTimeOffset.UtcNow, 1.5));
    }

    [Fact]
    public void RiskResolutionUsesSavedTextAndCannotPartiallyApplyInvalidLifecycle()
    {
        var input = Input();
        var id = input.Tasks[0].Id;
        var invalid = Plan(input, Change(input, id, "add_risk", "API"), Change(input, id, "resolve_risk", "Другой риск"));
        Assert.Empty(invalid.Tasks);
        Assert.Equal(2, invalid.Review!.Changes.Length);
        Assert.Empty(input.Tasks[0].Risks);
        var resolved = Plan(input, Change(input, id, "add_risk", "API"), Change(input, id, "resolve_risk", "API"));
        Assert.False(Assert.Single(resolved.Tasks).AtRisk);
        Assert.Empty(resolved.Events.OfType<TaskAtRisk>());
    }

    [Fact]
    public void ReadsLegacyTaskStateAndBoundsRiskEventDescriptions()
    {
        var old = AnalysisJson.Read<TrackedTask>("{\"title\":\"Legacy task\",\"status\":\"in_progress\"}");
        Assert.Empty(old.Risks);
        var input = Input();
        var task = input.Tasks[0];
        task.Risks.AddRange(Enumerable.Range(0, 6).Select(i => new string((char)('a' + i), 2000)));
        var result = Plan(input, Change(input, task.Id, "record_progress"));
        Assert.Equal(10000, Assert.Single(result.Events.OfType<TaskAtRisk>()).Description.Length);
        task.Status = "done";
        Assert.Empty(Plan(input, Change(input, task.Id, "add_risk")).Tasks);
        task.Status = "in_progress";
        task.Archived = true;
        Assert.Empty(Plan(input, Change(input, task.Id, "add_risk")).Tasks);
    }

    [Fact]
    public void SelectsOtherAuthorsTaskByTextWithoutCrossingTeamOrArchiveBoundaries()
    {
        var input = Input();
        var unrelated = Task("Совсем другая работа");
        var foreign = Task("Экспорт отчётов CSV"); foreign.TeamId = "foreign";
        var archived = Task("Экспорт отчётов CSV"); archived.Archived = true;
        input = input with { Messages = [input.Messages[0] with { Text = "Экспорт отчётов CSV не работает" }] };
        var selected = TaskCandidateSelector.Select(input.Tasks.Concat([unrelated, foreign, archived]), input.TeamId,
            input.Messages, [], new HashSet<Guid>(), []);
        Assert.Equal(input.Tasks[0].Id, Assert.Single(selected.Tasks).Id);
    }

    [Fact]
    public void RanksLargeAuthorHistoryAndNeverDropsExplicitLinks()
    {
        var input = Input();
        var tasks = Enumerable.Range(0, 25).Select(_ => Task("Старая задача")).ToArray();
        foreach (var task in tasks) { task.EmployeeId = 7; task.Status = "done"; }
        input.Tasks[0].ExternalReferences.Add("https://example.org/pull/42");
        var selection = TaskCandidateSelector.Select(tasks.Concat(input.Tasks), input.TeamId, input.Messages,
            [], new HashSet<Guid>(), ["https://example.org/pull/42"]);
        Assert.Equal(20, selection.Tasks.Length);
        Assert.True(selection.Truncated);
        Assert.Contains(input.Tasks[0], selection.Tasks);
        Assert.Throws<AnalysisValidationException>(() => TaskCandidateSelector.Select(tasks, input.TeamId,
            input.Messages, [], tasks.Select(t => t.Id).ToHashSet(), []));
    }
}
