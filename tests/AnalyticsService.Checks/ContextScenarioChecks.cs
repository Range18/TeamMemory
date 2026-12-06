using AnalyticsService.Analysis;
using IngestionService.Contracts;
using Shared.Contracts.Analytics;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

internal static class ContextScenarioChecks
{
    public static void Run()
    {
        var update = new Update
        {
            Id = 123,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = -100 },
                From = new User { Id = 7, FirstName = "manager", Username = "manager_user" },
                Text = "Петя, исправь авторизацию",
                Date = DateTime.UtcNow
            }
        };
        var first = TelegramEventMapper.FromUpdate(update, "bot-a")!;
        Assert(first is TelegramMessageCreated createdMessage && createdMessage.SenderAliases.Contains("manager"),
            "Display name was lost when username exists.");
        Assert(first.EventId == TelegramEventMapper.FromUpdate(update, "bot-a")!.EventId, "Webhook retry changed EventId.");
        Assert(first.EventId != TelegramEventMapper.FromUpdate(update, "bot-b")!.EventId, "Bot identities collided.");
        update.EditedMessage = update.Message;
        update.Message = null;
        Assert(TelegramEventMapper.FromUpdate(update, "bot-a") is TelegramMessageEdited, "Edit became a creation.");

        var message = new AnalysisMessage(Guid.NewGuid(), 1, 7, "manager", "Петя, исправь авторизацию", DateTimeOffset.UtcNow);
        var input = new AnalysisInput(Guid.NewGuid(), "team-a", [message], [])
        { Participants = [new(7, ["manager"]), new(8, ["Петя"])] };
        var create = new AnalysisChange
        {
            ChangeRef = "create",
            Action = "create_task",
            NewTaskRef = "auth",
            EmployeeId = 8,
            Title = "Авторизация",
            AssignmentMention = "Петя",
            Confidence = 1,
            EvidenceEventIds = [message.EventId]
        };
        var created = Apply(input, create);
        Assert(created.Tasks.Single().EmployeeId == 8, "Explicit delegation failed.");
        Reject(() => Apply(input, create with { AssignmentMention = null }));
        Reject(() => Apply(input with { Participants = [new(8, ["Петя"]), new(9, ["Петя"])] }, create));
        Reject(() => Apply(input, create with { EmployeeId = 99 }));

        var task = created.Tasks.Single();
        var reply = message with { EventId = Guid.NewGuid(), MessageId = 2, EmployeeId = 9, Text = "Готово", OccurredAt = message.OccurredAt.AddMinutes(1) };
        var continuation = input with
        {
            Messages = [reply],
            Tasks = [task],
            ContextMessages = [new(1, message.EventId, 7, "manager", message.Text, message.OccurredAt, false)]
        };
        var done = new AnalysisChange
        {
            ChangeRef = "done",
            Action = "set_status",
            TaskId = task.Id,
            Status = "done",
            Confidence = 1,
            EvidenceEventIds = [reply.EventId]
        };
        var applied = Apply(continuation, done);
        Assert(applied.Tasks.Single() is { Status: "done", EmployeeId: 8 }, "Another author changed assignee.");
        Assert(applied.Events.OfType<TaskUpdated>().Single().Version == task.Version + 1, "Missing task update.");
        Reject(() => Apply(continuation, done with { EvidenceEventIds = [message.EventId] }));
        Reject(() => Apply(continuation with { Tasks = [new() { Id = task.Id, TeamId = "other" }] }, done));
        Reject(() => Apply(continuation with { Messages = [reply with { OccurredAt = task.LastActivityAt.AddSeconds(-1) }] }, done));
        Reject(() => TaskChangeApplier.Apply(continuation, new() { SchemaVersion = 1, Changes = [], Ambiguities = ["which task?"] }, .85));

        var context = new AnalysisReplyContext(0, null, null, null, new string('x', 5000), null, false) { Reasons = ["recent"] };
        var big = continuation with { ContextMessages = [context] };
        var budget = (int)ContextBudget.Size(big with { ContextMessages = [] }, 1500) + 500;
        var fitted = ContextBudget.Fit(big, budget, 1500);
        Assert(fitted.ContextMessages.Length == 0 && fitted.Truncations.Contains("recent_messages_removed"), "Budget trimming was silent.");
        Reject(() => ContextBudget.Fit(big with { ContextMessages = [context with { Reasons = ["reply"] }] }, budget, 1500));
        Reject(() => ContextBudget.Fit(continuation, 1, 1500));
        Assert(ExternalReferences.Extract("See https://github.com/acme/app/pull/42 and #42").Length == 2, "External references missing.");
        Assert(new LlmDeliveryException(System.Net.HttpStatusCode.Unauthorized, null).Permanent, "401 must not retry indefinitely.");
        Assert(!new LlmDeliveryException(System.Net.HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(5)).Permanent, "429 must retry.");
        Console.WriteLine("PASS: stable webhook identity, edits, delegation, task continuation, stale evidence, updates and context budgets");
    }

    private static AppliedAnalysis Apply(AnalysisInput input, params AnalysisChange[] changes) => TaskChangeApplier.Apply(input,
        new() { SchemaVersion = 1, Changes = changes, Ambiguities = [] }, .85);
    private static void Reject(Action action)
    {
        try { action(); } catch (AnalysisValidationException) { return; }
        throw new InvalidOperationException("Invalid scenario was accepted.");
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
