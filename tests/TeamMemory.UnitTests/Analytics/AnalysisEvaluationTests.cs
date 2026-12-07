using AnalyticsService.Analysis;

namespace TeamMemory.UnitTests.Analytics;

public sealed class AnalysisEvaluationTests
{
    [Fact]
    public void ScoresDuplicatesWrongTaskAndWrongAssigneeAsFalsePositivesAndMisses()
    {
        var evidence = new[] { Guid.NewGuid() };
        var id = Guid.NewGuid();
        var expected = new ExpectedSignal("add_risk", evidence) { TaskId = id };
        var score = AnalysisEvaluation.Score([expected], [expected, expected]);
        Assert.Equal(new SignalScore(1, 1, 0), score);
        Assert.Equal(.5, score.Precision);
        Assert.Equal(new SignalScore(0, 1, 1), AnalysisEvaluation.Score([expected], [expected with { TaskId = Guid.NewGuid() }]));
        var assignment = expected with { Action = "create_task", TaskId = null, NewTask = true, EmployeeId = 7 };
        Assert.Equal(new SignalScore(0, 1, 1), AnalysisEvaluation.Score([assignment], [assignment with { EmployeeId = 8 }]));
        Assert.Equal(new SignalScore(0, 1, 1), AnalysisEvaluation.Score([expected], [expected with { EvidenceEventIds = [Guid.NewGuid()] }]));
    }

    [Fact]
    public async Task EvaluationDistinguishesDetectedAndAppliedSignals()
    {
        var evidence = Guid.NewGuid();
        var input = new AnalysisInput(Guid.NewGuid(), "team", [new(evidence, 1, 7, "dev", "Отчёт", DateTimeOffset.UtcNow)], []);
        var result = new AnalysisResult
        {
            SchemaVersion = 2,
            Ambiguities = [],
            Changes = [new()
            {
                ChangeRef = "create", Action = "create_task", NewTaskRef = "report", EmployeeId = 7,
                Title = "Отчёт", Confidence = .6, EvidenceEventIds = [evidence]
            }]
        };
        var scores = await AnalysisEvaluation.Run([new("uncertain", input,
            [new("create_task", [evidence]) { NewTask = true, EmployeeId = 7 }])], new Stub(result), .85, 1.5, CancellationToken.None);
        var score = Assert.Single(scores);
        Assert.Equal(1, score.Detected.TruePositive);
        Assert.Equal(1, score.Applied.FalseNegative);
        Assert.Equal(1, score.DeferredChanges);
        Assert.Null(score.Error);
    }

    [Fact]
    public async Task FixtureCasesAreReadableAndAllLabelsHaveValidEvidenceAndTaskBindings()
    {
        var cases = AnalysisJson.Read<AnalysisEvaluationCase[]>(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Evaluation", "cases.json")));
        Assert.True(cases.Length >= 18);
        Assert.Equal(cases.Length, cases.Select(c => c.Name).Distinct().Count());
        foreach (var item in cases)
            foreach (var signal in item.Expected)
            {
                Assert.All(signal.EvidenceEventIds, id => Assert.Contains(item.Input.Messages, m => m.EventId == id));
                if (signal.TaskId is { } taskId) Assert.Contains(item.Input.Tasks, t => t.Id == taskId);
            }
    }

    [Fact]
    public async Task RecordsApiTimeoutButPropagatesCallerCancellation()
    {
        var input = new AnalysisInput(Guid.NewGuid(), "team", [], []);
        var item = new AnalysisEvaluationCase("timeout", input, []);
        var score = Assert.Single(await AnalysisEvaluation.Run([item], new TimeoutAnalyzer(), .85, 1.5, CancellationToken.None));
        Assert.Equal(nameof(OperationCanceledException), score.Error);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => AnalysisEvaluation.Run([item], new TimeoutAnalyzer(),
            .85, 1.5, cancellation.Token));
    }

    private sealed class TimeoutAnalyzer : IMessageBatchAnalyzer
    {
        public Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken cancellationToken) => throw new OperationCanceledException();
    }

    private sealed class Stub(AnalysisResult result) : IMessageBatchAnalyzer
    {
        public Task<AnalysisResult> Analyze(AnalysisInput input, CancellationToken cancellationToken) => Task.FromResult(result);
    }
}
