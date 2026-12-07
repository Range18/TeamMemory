using AnalyticsService.Analysis;
using Microsoft.EntityFrameworkCore;

namespace AnalyticsService.Infrastructure.Persistence;

public sealed partial class AnalyticsStore
{
    private async Task<AnalysisInput> CreateInput(AnalyticsDbContext db, AnalysisBatch batch, CancellationToken ct)
    {
        var settings = options.Value;
        var incoming = await db.InboxEvents.AsNoTracking().Where(e => e.BatchId == batch.Id && !e.Superseded)
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.MessageId).ThenBy(e => e.EventId).ToArrayAsync(ct);
        if (incoming.Any(e => e.ReviewReason != null))
            throw new AnalysisValidationException(incoming.First(e => e.ReviewReason != null).ReviewReason!);
        var scoped = db.InboxEvents.AsNoTracking().Where(e => e.TeamId == batch.TeamId
            && e.SourceInstance == batch.SourceInstance && e.ChatId == batch.ChatId && !e.Superseded);
        var originals = new List<InboxEvent>();
        var seen = incoming.Select(e => e.MessageId).ToHashSet();
        var frontier = incoming;
        var targetLimitReached = false;
        for (var depth = 0; depth < settings.ReplyDepth; depth++)
        {
            var candidates = frontier.Select(e => ReplyContextBuilder.ReadEvent(e).ReplyToMessageId)
                .OfType<long>().Where(id => id > 0 && !seen.Contains(id)).Distinct().ToArray();
            var targets = candidates.Take(100).ToArray();
            if (candidates.Length > targets.Length) targetLimitReached = true;
            if (targets.Length == 0) break;
            seen.UnionWith(targets);
            frontier = await scoped.Where(e => targets.Contains(e.MessageId)).ToArrayAsync(ct);
            originals.AddRange(frontier);
        }
        var built = ReplyContextBuilder.Build(incoming, originals.ToArray());
        var contexts = built.Context.ToDictionary(c => c.MessageId);
        var newIds = incoming.Select(e => e.MessageId).ToHashSet();
        foreach (var original in originals.Where(e => !newIds.Contains(e.MessageId)))
        {
            var target = ReplyContextBuilder.ReadEvent(original).ReplyToMessageId;
            if (!contexts.ContainsKey(original.MessageId)) contexts[original.MessageId] = Context(original, "reply");
            contexts[original.MessageId] = contexts[original.MessageId] with { ReplyToMessageId = target };
        }
        // The last target may not exist in inbox. Include an unavailable/snapshot record for the chain edge.
        foreach (var original in originals)
        {
            var one = ReplyContextBuilder.Build([original], originals.Concat(incoming).ToArray());
            foreach (var item in one.Context)
                if (seen.Contains(item.MessageId) && !newIds.Contains(item.MessageId)) contexts.TryAdd(item.MessageId, item);
        }
        if (incoming.Length > 0 && settings.RecentMessages > 0)
        {
            var first = incoming[0];
            var recent = await scoped.Where(e => e.ThreadId == batch.ThreadId
                    && (e.OccurredAt < first.OccurredAt || (e.OccurredAt == first.OccurredAt && e.MessageId < first.MessageId)))
                .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.MessageId).Take(settings.RecentMessages).ToArrayAsync(ct);
            foreach (var item in recent.Where(e => !newIds.Contains(e.MessageId)))
            {
                if (contexts.TryGetValue(item.MessageId, out var existing))
                    contexts[item.MessageId] = existing with { Reasons = existing.Reasons.Append("recent").Distinct().ToArray() };
                else contexts[item.MessageId] = Context(item, "recent");
            }
        }
        // Include all revisions of targets so an edit still finds tasks created from the original version.
        var contextIds = contexts.Keys.Concat(newIds).ToArray();
        var related = await db.InboxEvents.AsNoTracking().Where(e => e.TeamId == batch.TeamId
            && e.SourceInstance == batch.SourceInstance && e.ChatId == batch.ChatId && contextIds.Contains(e.MessageId)).ToArrayAsync(ct);
        var relatedBatches = related.Where(e => e.BatchId != null).Select(e => e.BatchId!.Value).Distinct().ToArray();
        var history = await (from change in db.TaskChanges.AsNoTracking()
                             join task in db.Tasks.AsNoTracking() on change.TaskId equals task.Id
                             where task.TeamId == batch.TeamId && change.BatchId != null && relatedBatches.Contains(change.BatchId.Value)
                             select change).ToArrayAsync(ct);
        var linked = new HashSet<Guid>();
        foreach (var id in contextIds)
        {
            var ids = related.Where(e => e.MessageId == id).Select(e => e.EventId).ToHashSet();
            var tasks = history.Where(h => AnalysisJson.Read<AnalysisChange>(h.Payload).EvidenceEventIds.Any(ids.Contains))
                .Select(h => h.TaskId).Distinct().ToArray();
            linked.UnionWith(tasks);
            if (contexts.TryGetValue(id, out var context))
                contexts[id] = context with
                {
                    TaskIds = tasks,
                    Reasons = tasks.Length > 0 ? context.Reasons.Append("history").Distinct().ToArray() : context.Reasons
                };
        }
        var references = incoming.SelectMany(e => ExternalReferences.Extract(e.Text))
            .Concat(contexts.Values.SelectMany(c => ExternalReferences.Extract(c.Text ?? ""))).Distinct().Take(50).ToArray();
        var employees = incoming.Select(e => e.EmployeeId).ToArray();
        var teamTasks = await db.Tasks.AsNoTracking().Where(t => t.TeamId == batch.TeamId && !t.Archived).ToArrayAsync(ct);
        var states = teamTasks.Select(t => AnalysisJson.Read<TrackedTask>(t.State)).ToArray();
        var tasksForInput = states.Where(t => employees.Contains(t.EmployeeId) || linked.Contains(t.Id)
            || t.ExternalReferences.Intersect(references, StringComparer.OrdinalIgnoreCase).Any()).OrderBy(t => t.Id).ToArray();
        if (tasksForInput.Length > 20) throw new AnalysisValidationException("more_than_20_candidate_tasks");
        var taskIds = tasksForInput.Select(t => t.Id).ToArray();
        var taskChanges = await db.TaskChanges.AsNoTracking().Where(h => taskIds.Contains(h.TaskId) && (h.BatchId != null || h.ActorTelegramId != null))
            .OrderByDescending(h => h.EffectiveAt).ThenByDescending(h => h.Id).ToArrayAsync(ct);
        var taskHistory = taskChanges.GroupBy(h => h.TaskId).SelectMany(g => g.Take(settings.TaskHistoryLimit))
            .Select(h => (Row: h, Change: AnalysisJson.Read<AnalysisChange>(h.Payload)))
            .Select(h => new AnalysisTaskHistory(h.Row.TaskId, h.Row.Action,
                h.Change.Description ?? h.Change.Status ?? h.Change.Title, h.Row.EffectiveAt, h.Change.EvidenceEventIds)).ToArray();
        var relevantPeople = employees.Concat(tasksForInput.Select(t => t.EmployeeId))
            .Concat(contexts.Values.Where(c => c.EmployeeId != null).Select(c => c.EmployeeId!.Value)).Distinct().ToArray();
        var people = await db.InboxEvents.AsNoTracking().Where(e => e.TeamId == batch.TeamId && !e.Superseded)
            .OrderByDescending(e => e.ReceivedAt).ThenBy(e => e.EventId).Take(1000)
            .Select(e => new { e.EmployeeId, e.Author, e.Payload }).ToArrayAsync(ct);
        var participants = people.GroupBy(p => p.EmployeeId).OrderByDescending(g => relevantPeople.Contains(g.Key))
            .ThenBy(g => g.Key).Take(50).Select(g => new AnalysisParticipant(g.Key,
                g.SelectMany(p => new[] { p.Author }.Concat(ReplyContextBuilder.ReadEvent(new InboxEvent { Payload = p.Payload }).SenderAliases ?? []))
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(5).ToArray())).ToArray();
        var facts = await db.ExternalFacts.AsNoTracking().Where(f => f.TeamId == batch.TeamId && references.Contains(f.Reference))
            .OrderByDescending(f => f.OccurredAt).ThenBy(f => f.EventId).ToArrayAsync(ct);
        var external = references.Select(reference =>
        {
            var fact = facts.FirstOrDefault(f => f.Reference == reference);
            return new AnalysisExternalObject(reference, fact != null, fact?.Kind, fact?.Details,
                states.Where(t => t.ExternalReferences.Contains(reference, StringComparer.OrdinalIgnoreCase)).Select(t => t.Id).ToArray());
        }).ToArray();
        var truncations = new List<string>();
        if (frontier.Any(e => ReplyContextBuilder.ReadEvent(e).ReplyToMessageId is { } id && !seen.Contains(id)))
            truncations.Add("reply_depth_limit_reached");
        if (targetLimitReached) truncations.Add("reply_target_limit_reached");
        var replyTargetCount = incoming.Select(e => ReplyContextBuilder.ReadEvent(e).ReplyToMessageId)
            .Where(id => id is > 0 && !newIds.Contains(id.Value)).Distinct().Count();
        if (replyTargetCount > ReplyContextBuilder.MaxContextMessages)
            truncations.Add("reply_context_limit_reached");
        var input = new AnalysisInput(batch.Id, batch.TeamId, built.Messages, tasksForInput)
        {
            SourceInstance = batch.SourceInstance,
            ChatId = batch.ChatId,
            ThreadId = batch.ThreadId,
            Revision = batch.Revision,
            ContextMessages = contexts.Values.OrderByDescending(c => c.Reasons.Contains("reply"))
                .ThenByDescending(c => c.OccurredAt).ThenBy(c => c.MessageId).ToArray(),
            TaskHistory = taskHistory,
            Participants = participants,
            ExternalObjects = external,
            Truncations = truncations.ToArray()
        };
        return ContextBudget.Fit(input, settings.RequestByteBudget, llmOptions?.Value.MaxTokens ?? 1500);
    }

    private static AnalysisReplyContext Context(InboxEvent item, string reason) => new(item.MessageId, item.EventId,
        item.EmployeeId, item.Author, item.Text, item.OccurredAt, string.IsNullOrWhiteSpace(item.Text))
    { Reasons = [reason], ReplyToMessageId = ReplyContextBuilder.ReadEvent(item).ReplyToMessageId };
}
