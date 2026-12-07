using System.Text.Json;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using Shared.Contracts.Telegram;

namespace TeamMemory.UnitTests.Analytics;

public sealed class ReplyContextBuilderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KeepsRepliesInsideBatchOutOfContext()
    {
        var original = Event(1);
        var reply = Event(2, 1, Snapshot(1));

        var result = ReplyContextBuilder.Build([original, reply], []);

        Assert.Equal(2, result.Messages.Length);
        Assert.Equal(1, result.Messages[1].ReplyToMessageId);
        Assert.Empty(result.Context);
    }

    [Fact]
    public void PrefersStoredOriginalAndDeduplicatesContext()
    {
        var original = Event(1);
        var reply = Event(2, 1, Snapshot(1));
        var secondReply = Event(3, 1, Snapshot(1));

        var result = ReplyContextBuilder.Build([reply, secondReply], [original]);

        var context = Assert.Single(result.Context);
        Assert.Equal(original.EventId, context.EventId);
        Assert.Equal(original.Text, context.Text);
        Assert.False(context.ContentUnavailable);
    }

    [Fact]
    public void FallsBackToSnapshotAndMarksMissingContent()
    {
        var fallback = ReplyContextBuilder.Build([Event(2, 1, Snapshot(1, "Fix authentication"))], []);
        Assert.Equal("Fix authentication", Assert.Single(fallback.Context).Text);
        Assert.Null(Assert.Single(fallback.Context).EventId);

        var missing = ReplyContextBuilder.Build([Event(2, 77)], []);
        Assert.True(Assert.Single(missing.Context).ContentUnavailable);
        Assert.Equal(77, missing.Messages.Single().ReplyToMessageId);

        var blank = ReplyContextBuilder.Build([Event(2, 1, Snapshot(1, "   "))], []);
        Assert.True(Assert.Single(blank.Context).ContentUnavailable);
        Assert.Equal("   ", Assert.Single(blank.Context).Text);

        var noText = ReplyContextBuilder.Build([Event(2, 1, Snapshot(1, null))], []);
        Assert.True(Assert.Single(noText.Context).ContentUnavailable);
        Assert.Null(Assert.Single(noText.Context).Text);
    }

    [Fact]
    public void DoesNotCrossChatSourceOrTeamBoundaries()
    {
        foreach (var foreign in new[]
                 {
                     Event(1, chatId: -200),
                     Event(1, source: "other"),
                     Event(1, team: "other")
                 })
        {
            var result = ReplyContextBuilder.Build([Event(2, 1)], [foreign]);
            Assert.True(Assert.Single(result.Context).ContentUnavailable);
        }

        var foreignSnapshot = ReplyContextBuilder.Build([Event(2, 1, Snapshot(1, chatId: -200))], []);
        Assert.True(Assert.Single(foreignSnapshot.Context).ContentUnavailable);

        var mismatchingSnapshot = ReplyContextBuilder.Build([Event(2, 1, Snapshot(9))], []);
        Assert.True(Assert.Single(mismatchingSnapshot.Context).ContentUnavailable);
    }

    [Fact]
    public void LimitsContextTextAndCount()
    {
        var huge = ReplyContextBuilder.Build(
            [Event(2, 1, Snapshot(1, new string('x', 40000)))], []);
        var context = Assert.Single(huge.Context);
        Assert.Equal(ReplyContextBuilder.MaxContextTextLength, context.Text!.Length);
        Assert.True(context.TextTruncated);

        var many = Enumerable.Range(1, 101)
            .Select(index => Event(index + 1000, index))
            .ToArray();
        Assert.Equal(ReplyContextBuilder.MaxContextMessages,
            ReplyContextBuilder.Build(many, []).Context.Length);
    }

    [Fact]
    public void ReturnsEmptyResultForEmptyInputAndRejectsBrokenPayload()
    {
        var empty = ReplyContextBuilder.Build([], []);
        Assert.Empty(empty.Messages);
        Assert.Empty(empty.Context);

        Assert.Throws<JsonException>(() => ReplyContextBuilder.ReadEvent(new InboxEvent { Payload = "" }));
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
            SenderUsername = "developer",
            Text = "Stored original",
            ReplyToMessageId = replyId,
            ReplyToMessage = snapshot,
            OccurredAt = Now
        };
        return new InboxEvent
        {
            EventId = message.EventId,
            SourceInstance = source,
            ChatId = chatId,
            MessageId = id,
            TeamId = team,
            EmployeeId = 7,
            Author = "developer",
            Text = message.Text,
            OccurredAt = message.OccurredAt,
            Payload = JsonSerializer.Serialize(message)
        };
    }

    private static TelegramReplySnapshot Snapshot(long messageId, string? text = "Fix authentication",
        long chatId = -100) => new()
        {
            ChatId = chatId,
            MessageId = messageId,
            SenderId = 8,
            SenderUsername = "Owner",
            Text = text,
            OccurredAt = Now
        };
}
