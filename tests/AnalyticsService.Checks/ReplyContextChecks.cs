using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using IngestionService.Contracts;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

internal static class ReplyContextChecks
{
    public static void Run()
    {
        var date = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var snapshot = TelegramReplyMapper.FromMessage(new Message
        {
            Id = 1,
            Chat = new Chat { Id = -100 },
            From = new User { Id = 8, FirstName = "Owner" },
            Caption = "Fix authentication",
            Date = date,
            MessageThreadId = 42
        })!;
        Assert(snapshot.Text == "Fix authentication" && snapshot.SenderId == 8 && snapshot.SenderUsername == "Owner"
            && snapshot.MessageId == 1 && snapshot.ChatId == -100 && snapshot.ThreadId == 42
            && snapshot.OccurredAt == new DateTimeOffset(date), "Telegram reply snapshot lost metadata.");
        Assert(TelegramReplyMapper.FromMessage(null) is null, "Non-reply gained a snapshot.");
        var anonymous = TelegramReplyMapper.FromMessage(new Message { Id = 1, Chat = new Chat { Id = -100 }, Date = date });
        Assert(anonymous is { SenderId: null, Text: null }, "Anonymous/non-text reply not supported.");

        var original = Event(1);
        var reply = Event(2, 1, snapshot);
        var secondReply = Event(3, 1, snapshot);
        var sameBatch = ReplyContextBuilder.Build([original, reply], []);
        Assert(sameBatch.Messages.Length == 2 && sameBatch.Messages[1].ReplyToMessageId == 1
            && sameBatch.Context.Length == 0, "Same-batch reply was duplicated or lost.");
        var stored = ReplyContextBuilder.Build([reply, secondReply], [original]);
        Assert(stored.Context.Length == 1 && stored.Context[0].Text == original.Text
            && stored.Context[0].EventId == original.EventId, "Stored original must win and be deduplicated.");
        var emptyOriginal = Event(1);
        emptyOriginal.Text = " ";
        emptyOriginal.Author = "";
        var storedWithMissingFields = ReplyContextBuilder.Build([reply], [emptyOriginal]);
        var storedFallback = storedWithMissingFields.Context.Single();
        Assert(storedFallback.Text == "Fix authentication" && storedFallback.Author == "Owner"
            && storedFallback.EventId == emptyOriginal.EventId && !storedFallback.ContentUnavailable,
            "Snapshot must fill fields missing in the stored original.");
        var fallback = ReplyContextBuilder.Build([reply], []);
        Assert(fallback.Context.Single() is { Text: "Fix authentication", EventId: null, ContentUnavailable: false },
            "Snapshot fallback missing.");
        var missing = ReplyContextBuilder.Build([Event(2, 1)], []);
        Assert(missing.Context.Single().ContentUnavailable && missing.Messages.Single().ReplyToMessageId == 1,
            "Missing original must retain link and explicit unavailability.");
        foreach (var foreign in new[]
        {
            Event(1, chatId: -200), Event(1, source: "other"), Event(1, team: "other")
        })
            Assert(ReplyContextBuilder.Build([Event(2, 1)], [foreign]).Context.Single().ContentUnavailable,
                "Context crossed chat/source/team boundary.");
        Assert(ReplyContextBuilder.Build([Event(2, 1, snapshot with { ChatId = -200 })], [])
            .Context.Single().ContentUnavailable, "Foreign snapshot leaked.");
        Assert(ReplyContextBuilder.Build([Event(2, 1, snapshot with { MessageId = 9 })], [])
            .Context.Single().ContentUnavailable, "Mismatching snapshot was accepted.");
        var huge = ReplyContextBuilder.Build([Event(2, 1, snapshot with { Text = new string('x', 40000) })], []);
        Assert(huge.Context.Single().Text!.Length == ReplyContextBuilder.MaxContextTextLength, "Context is unbounded.");
        Assert(huge.Context.Single().TextTruncated, "Truncation must be explicit.");
        var many = Enumerable.Range(1, 101).Select(i => Event(i + 1000, i)).ToArray();
        Assert(ReplyContextBuilder.Build(many, []).Context.Length == ReplyContextBuilder.MaxContextMessages,
            "Context count is unbounded.");

        // Old snapshots have no context fields or reply link; they remain readable.
        var oldInput = AnalysisJson.Read<AnalysisInput>("""
            {"batch_id":"00000000-0000-0000-0000-000000000001","team_id":"team-a",
            "messages":[{"event_id":"00000000-0000-0000-0000-000000000002","message_id":1,
            "employee_id":7,"author":"dev","text":"Update","occurred_at":"2026-12-05T10:00:00Z"}],"tasks":[]}
            """);
        Assert(oldInput.ContextMessages.Length == 0 && oldInput.Messages[0].ReplyToMessageId is null,
            "Old analysis snapshot no longer readable.");
        var input = new AnalysisInput(Guid.NewGuid(), "team-a", stored.Messages, []) { ContextMessages = stored.Context };
        try
        {
            TaskChangeApplier.Apply(input, new AnalysisResult
            {
                SchemaVersion = 1,
                Ambiguities = [],
                Changes = [new()
                {
                    Action = "create_task", ChangeRef = "old", NewTaskRef = "new", EmployeeId = 7,
                    Title = "Duplicated", Confidence = 1, EvidenceEventIds = [original.EventId]
                }]
            }, .85);
            throw new InvalidOperationException("Context was accepted as new evidence.");
        }
        catch (AnalysisValidationException) { }
        Console.WriteLine("PASS: Telegram reply mapping, context fallback/deduplication/isolation/limits, old snapshots and evidence protection");
    }

    private static InboxEvent Event(long id, long? replyId = null, TelegramReplySnapshot? snapshot = null,
        long chatId = -100, string source = "default", string team = "team-a")
    {
        var message = new TelegramMessageCreated
        {
            Source = "telegram",
            SourceInstance = source,
            CorrelationId = "reply-check",
            ChatId = chatId,
            MessageId = id,
            SenderId = 7,
            SenderUsername = "dev",
            Text = "Stored original",
            ReplyToMessageId = replyId,
            ReplyToMessage = snapshot
        };
        return new InboxEvent
        {
            EventId = message.EventId,
            SourceInstance = source,
            ChatId = chatId,
            MessageId = id,
            TeamId = team,
            EmployeeId = 7,
            Author = "dev",
            Text = message.Text,
            OccurredAt = message.OccurredAt,
            Payload = JsonSerializer.Serialize(message)
        };
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
