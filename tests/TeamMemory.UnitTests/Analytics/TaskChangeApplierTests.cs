using AnalyticsService.Analysis;
using Shared.Contracts.Analytics;

namespace TeamMemory.UnitTests.Analytics;

public sealed class TaskChangeApplierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AppliesWholeTaskLifecycleAndEmitsStableEvents()
    {
        var input = Input();
        var creation = Change(input, "create_task") with
        {
            NewTaskRef = "new-task",
            EmployeeId = 7,
            Title = "Implement analytics"
        };
        var blocker = Change(input, "add_blocker") with
        {
            NewTaskRef = "new-task",
            Description = "Missing API"
        };

        var result = Apply(input,
            creation,
            Change(input, "set_estimate") with { NewTaskRef = "new-task", EstimateDays = 2 },
            blocker,
            blocker with { ChangeRef = "duplicate-blocker", Description = "missing api" },
            Change(input, "resolve_blocker") with { NewTaskRef = "new-task", Description = "Missing API" },
            Change(input, "set_next_step") with { NewTaskRef = "new-task", Description = "Deploy" },
            Change(input, "record_progress") with { NewTaskRef = "new-task", Description = "Implementation ready" },
            Change(input, "set_status") with { NewTaskRef = "new-task", Status = "done" });

        var task = Assert.Single(result.Tasks);
        Assert.Equal("done", task.Status);
        Assert.Empty(task.Blockers);
        Assert.Equal(2d, task.EstimateDays!.Value);
        Assert.Equal("Deploy", task.NextStep);
        Assert.Equal(1, task.Version);
        Assert.Equal(8, result.Changes.Length);
        Assert.Single(result.Events.OfType<NewTaskReported>());
        Assert.Single(result.Events.OfType<BlockerDetected>());
        Assert.All(result.Events, analyticsEvent =>
        {
            Assert.Equal(task.Id, analyticsEvent.TaskId);
            Assert.Equal(input.TeamId, analyticsEvent.TeamId);
            Assert.Equal(input.BatchId.ToString(), analyticsEvent.CorrelationId);
            Assert.Equal("developer", analyticsEvent.EmployeeName);
        });
    }

    [Fact]
    public void UsesParticipantNameWhenAssigneeHasNoIncomingMessage()
    {
        var input = Input() with { Participants = [new AnalysisParticipant(8, ["bob", "Bob Smith"])] };
        var task = ExistingTask(input);
        task.EmployeeId = 8;
        input = input with { Tasks = [task] };

        var result = Apply(input, Change(input, "record_progress") with { TaskId = task.Id, Description = "Progress" });

        var update = Assert.Single(result.Events.OfType<TaskUpdated>());
        Assert.Equal("bob", update.EmployeeName);
    }

    [Fact]
    public void RejectedBatchDoesNotMutateInputAndKeepsVersionsConsistent()
    {
        var input = Input();
        var original = ExistingTask(input);
        input = input with { Tasks = [original] };
        var snapshot = AnalysisJson.Write(original);

        Reject(() => Apply(input,
            Change(input, "add_blocker") with { TaskId = original.Id, Description = "Missing API" },
            Change(input, "set_status") with { TaskId = original.Id, Status = "done" }));

        Assert.Equal(snapshot, AnalysisJson.Write(original));

        var progress = Change(input, "record_progress") with { TaskId = original.Id, Description = "Updated" };
        Reject(() => Apply(input, progress, progress));
        Reject(() => Apply(input, progress with { Confidence = .84 }));
        Reject(() => Apply(input, progress with { Confidence = 1.01 }));
        Reject(() => Apply(input, progress with { Confidence = double.NaN }));
        Reject(() => Apply(input, progress with { EvidenceEventIds = [Guid.NewGuid()] }));
        Reject(() => Apply(input, progress with { NewTaskRef = "another-reference" }));
        Reject(() => Apply(input, progress with { Action = "unknown" }));
        Reject(() => Apply(input, Change(input, "set_estimate") with
        {
            TaskId = original.Id,
            EstimateDays = double.NaN
        }));
    }

    [Fact]
    public void UsesLatestEvidenceAndIncrementsVersionOnlyOnce()
    {
        var input = Input();
        var original = ExistingTask(input);
        original.AtRisk = true;
        var earlierMessage = input.Messages[0];
        var laterMessage = earlierMessage with
        {
            EventId = Guid.NewGuid(),
            OccurredAt = earlierMessage.OccurredAt.AddHours(1)
        };
        input = input with { Tasks = [original], Messages = [earlierMessage, laterMessage] };

        var result = Apply(input,
            Change(input, "record_progress") with
            {
                TaskId = original.Id,
                Description = "Later update",
                EvidenceEventIds = [laterMessage.EventId]
            },
            Change(input, "set_status") with { TaskId = original.Id, Status = "done" });

        var updated = Assert.Single(result.Tasks);
        Assert.Equal(original.Version + 1, updated.Version);
        Assert.Equal(laterMessage.OccurredAt, updated.LastActivityAt);
        Assert.False(updated.AtRisk);
        Assert.True(original.AtRisk);
        Assert.Equal(laterMessage.OccurredAt, result.Changes[0].EffectiveAt);
        Assert.Equal(earlierMessage.OccurredAt, result.Changes[1].EffectiveAt);

        var stale = input with
        {
            Messages = [earlierMessage with { OccurredAt = original.LastActivityAt.AddSeconds(-1) }]
        };
        Reject(() => Apply(stale, Change(stale, "record_progress") with
        {
            TaskId = original.Id,
            Description = "Stale update"
        }));
    }

    [Fact]
    public void RejectsInvalidResultAndChangeBoundaries()
    {
        var input = Input();
        Reject(() => TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 2,
            Changes = [],
            Ambiguities = []
        }, .85));
        Reject(() => TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 1,
            Changes = null!,
            Ambiguities = []
        }, .85));
        Reject(() => TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 1,
            Changes = [],
            Ambiguities = null!
        }, .85));
        Reject(() => TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 1,
            Changes = [],
            Ambiguities = ["which task?"]
        }, .85));
        Reject(() => TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 1,
            Changes = [null!],
            Ambiguities = []
        }, .85));

        Reject(() => Apply(input, Change(input, "record_progress") with { ChangeRef = " " }));
        Reject(() => Apply(input, Change(input, "record_progress") with { EvidenceEventIds = [] }));

        var create = Change(input, "create_task") with
        {
            NewTaskRef = "created",
            EmployeeId = 7,
            Title = "Created"
        };
        Reject(() => Apply(input, create with { TaskId = Guid.NewGuid() }));
        Reject(() => Apply(input, create with { NewTaskRef = null }));
        Reject(() => Apply(input, create with { NewTaskRef = "duplicate", ChangeRef = "one" },
            create with { NewTaskRef = "duplicate", ChangeRef = "two" }));
        Reject(() => Apply(input, create with { EmployeeId = null }));
        Reject(() => Apply(input, create with { Title = " " }));
        Reject(() => Apply(input, create with { Title = new string('x', 2001) }));

        var task = ExistingTask(input);
        input = input with { Tasks = [task] };
        Reject(() => Apply(input, Change(input, "record_progress") with { TaskId = Guid.NewGuid() }));
        Reject(() => Apply(input, Change(input, "record_progress") with
        {
            TaskId = task.Id,
            NewTaskRef = "another"
        }));
        Reject(() => Apply(input, Change(input, "record_progress")));
        Reject(() => Apply(input, Change(input, "record_progress") with
        {
            TaskId = task.Id,
            Description = new string('x', 2001)
        }));
        var foreignTask = ExistingTask(input);
        foreignTask.Id = task.Id;
        foreignTask.TeamId = "other";
        Reject(() => Apply(input with { Tasks = [foreignTask] },
            Change(input, "record_progress") with { TaskId = task.Id, Description = "Update" }));
        Reject(() => Apply(input, Change(input, "add_blocker") with
        {
            TaskId = task.Id,
            Description = "Blocked"
        }, Change(input, "set_status") with { TaskId = task.Id, Status = "done" }));
        Reject(() => Apply(input, Change(input, "resolve_blocker") with
        {
            TaskId = task.Id,
            Description = "unknown"
        }));
        Reject(() => Apply(input, Change(input, "set_estimate") with { TaskId = task.Id, EstimateDays = null }));
        Reject(() => Apply(input, Change(input, "set_estimate") with { TaskId = task.Id, EstimateDays = 0 }));
        Reject(() => Apply(input, Change(input, "set_estimate") with { TaskId = task.Id, EstimateDays = 3650.1 }));
        Reject(() => Apply(input, Change(input, "set_status") with { TaskId = task.Id, Status = "blocked" }));
        Reject(() => Apply(input, Change(input, "set_status") with { TaskId = task.Id, Status = "completed" }));
        Reject(() => Apply(input, Change(input, "link_external") with
        {
            TaskId = task.Id,
            ExternalReference = "http://github.com/acme/app/pull/1"
        }));
        Reject(() => Apply(input, Change(input, "link_external") with
        {
            TaskId = task.Id,
            ExternalReference = "https://github.com/acme/app/pull/1"
        }));
    }

    [Fact]
    public void SupportsAssignmentsAndExternalLinksOnlyWithEvidence()
    {
        var input = Input("Petya please look at https://github.com/acme/app/pull/42");
        input = input with
        {
            Participants = [new(8, ["Petya"])],
            ExternalObjects = [new("https://github.com/acme/app/pull/42", true, "pull_request", null, [])]
        };
        var task = ExistingTask(input);
        input = input with { Tasks = [task] };

        var assigned = Apply(input, Change(input, "assign_employee") with
        {
            TaskId = task.Id,
            EmployeeId = 8,
            AssignmentMention = "@Petya"
        });
        Assert.Equal(8L, Assert.Single(assigned.Tasks).EmployeeId);

        var linked = Apply(input, Change(input, "link_external") with
        {
            TaskId = task.Id,
            ExternalReference = "https://github.com/acme/app/pull/42"
        });
        Assert.Contains("https://github.com/acme/app/pull/42", Assert.Single(linked.Tasks).ExternalReferences);

        Reject(() => Apply(input, Change(input, "assign_employee") with
        {
            TaskId = task.Id,
            EmployeeId = 8,
            AssignmentMention = "Unknown"
        }));
        Reject(() => Apply(input with { Participants = [new(8, ["Petya"]), new(9, ["Petya"])] },
            Change(input, "assign_employee") with
            {
                TaskId = task.Id,
                EmployeeId = 8,
                AssignmentMention = "Petya"
            }));
    }

    [Fact]
    public void CalculatesRiskAndTruncatesLongUpdateDescriptions()
    {
        var task = new TrackedTask
        {
            Id = Guid.NewGuid(),
            TeamId = "team-a",
            EmployeeId = 7,
            Title = "Task",
            StartedAt = Now.AddDays(-5),
            LastActivityAt = Now.AddDays(-1),
            EstimateDays = 2
        };
        Assert.True(TaskChangeApplier.IsAtRisk(task, Now, 1.5));
        task.Status = "done";
        Assert.False(TaskChangeApplier.IsAtRisk(task, Now, 1.5));
        task.Status = "in_progress";
        task.EstimateDays = null;
        Assert.False(TaskChangeApplier.IsAtRisk(task, Now, 1.5));
        task.EstimateDays = 2;

        var input = Input();
        input = input with { Tasks = [task] };
        var changes = Enumerable.Range(0, 6).Select(index => Change(input, "record_progress") with
        {
            TaskId = task.Id,
            Description = new string((char)('a' + index), 2000)
        }).ToArray();

        var update = Assert.Single(Apply(input, changes).Events.OfType<TaskUpdated>());
        Assert.Equal(10000, update.Description.Length);
        Assert.EndsWith(" [truncated]", update.Description);
    }

    private static AnalysisInput Input(string text = "Work update") => new(Guid.NewGuid(), "team-a",
        [new AnalysisMessage(Guid.NewGuid(), 1, 7, "developer", text, Now)], []);

    private static TrackedTask ExistingTask(AnalysisInput input) => new()
    {
        Id = Guid.NewGuid(),
        TeamId = input.TeamId,
        EmployeeId = 7,
        Title = "Existing task",
        Version = 3,
        StartedAt = input.Messages[0].OccurredAt.AddDays(-1),
        LastActivityAt = input.Messages[0].OccurredAt.AddMinutes(-1)
    };

    private static AnalysisChange Change(AnalysisInput input, string action) => new()
    {
        ChangeRef = Guid.NewGuid().ToString(),
        Action = action,
        Confidence = .99,
        EvidenceEventIds = [input.Messages[0].EventId]
    };

    private static AppliedAnalysis Apply(AnalysisInput input, params AnalysisChange[] changes) =>
        TaskChangeApplier.Apply(input, new AnalysisResult
        {
            SchemaVersion = 1,
            Changes = changes,
            Ambiguities = []
        }, .85);

    private static void Reject(Func<object?> action) =>
        Assert.Throws<AnalysisValidationException>(() => { _ = action(); });
}
