using System.Text.Json;
using AnalyticsService.Infrastructure.Persistence;
using Shared.Contracts.Telegram;

namespace AnalyticsService.Analysis;

public static class ReplyContextBuilder
{
    // Independent of the limit on new messages. One level, at most 100 unique targets.
    public const int MaxContextMessages = 100;
    public const int MaxContextTextLength = 32000;

    public static TelegramMessageCreated ReadEvent(InboxEvent message) =>
        JsonSerializer.Deserialize<TelegramMessageCreated>(message.Payload)
        ?? throw new JsonException("Missing inbox event payload.");

    public static (AnalysisMessage[] Messages, AnalysisReplyContext[] Context) Build(
        InboxEvent[] incoming, InboxEvent[] originals)
    {
        var events = incoming.ToDictionary(e => e.EventId, ReadEvent);
        var messages = incoming.Select(e => new AnalysisMessage(e.EventId, e.MessageId, e.EmployeeId,
            e.Author, e.Text, e.OccurredAt, events[e.EventId].ReplyToMessageId)).ToArray();
        var context = new List<AnalysisReplyContext>();
        foreach (var group in incoming.Where(e => events[e.EventId].ReplyToMessageId is > 0)
            .GroupBy(e => events[e.EventId].ReplyToMessageId!.Value).Take(MaxContextMessages))
        {
            if (incoming.Any(e => e.MessageId == group.Key)) continue;
            var scope = group.First();
            var original = originals.SingleOrDefault(e => e.MessageId == group.Key
                && e.SourceInstance == scope.SourceInstance && e.ChatId == scope.ChatId && e.TeamId == scope.TeamId);
            if (original is not null)
            {
                context.Add(new(group.Key, original.EventId, original.EmployeeId, original.Author,
                    Limit(original.Text), original.OccurredAt, string.IsNullOrWhiteSpace(original.Text))
                {
                    TextTruncated = original.Text.Length > MaxContextTextLength
                });
                continue;
            }
            var snapshot = group.Select(e => events[e.EventId].ReplyToMessage).Where(s => s is not null
                && s.MessageId == group.Key && s.ChatId == scope.ChatId)
                .OrderByDescending(s => !string.IsNullOrWhiteSpace(s!.Text)).FirstOrDefault();
            context.Add(new(group.Key, null, snapshot?.SenderId, snapshot?.SenderUsername,
                Limit(snapshot?.Text), snapshot?.OccurredAt, string.IsNullOrWhiteSpace(snapshot?.Text))
            {
                TextTruncated = snapshot?.Text?.Length > MaxContextTextLength
            });
        }
        return (messages, context.ToArray());
    }

    private static string? Limit(string? text) => text is { Length: > MaxContextTextLength }
        ? text[..MaxContextTextLength] : text;
}
