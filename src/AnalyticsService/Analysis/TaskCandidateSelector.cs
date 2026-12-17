using System.Text.RegularExpressions;

namespace AnalyticsService.Analysis;

public sealed record TaskSelection(TrackedTask[] Tasks, bool Truncated);

public static class TaskCandidateSelector
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "задача", "задачу", "сделать", "исправить", "добавить", "работа", "работы", "нужно", "надо",
        "task", "implement", "fix", "add", "the", "and", "для", "это"
    };

    public static TaskSelection Select(IEnumerable<TrackedTask> tasks, string teamId,
        AnalysisMessage[] messages, AnalysisReplyContext[] context, ISet<Guid> linked, string[] references)
    {
        var authors = messages.Select(m => m.EmployeeId).ToHashSet();
        var texts = messages.Select(m => m.Text).Concat(context.Select(c => c.Text ?? "")).ToArray();
        var words = texts.SelectMany(Words).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ranked = tasks.Where(t => t.TeamId == teamId && !t.Archived).Select(t => new
        {
            Task = t,
            Explicit = linked.Contains(t.Id) || t.ExternalReferences.Intersect(references, StringComparer.OrdinalIgnoreCase).Any(),
            TextScore = TextScore(t.Title, texts, words),
            Author = authors.Contains(t.EmployeeId)
        }).Where(t => t.Explicit || t.TextScore > 0 || t.Author)
            .OrderByDescending(t => t.Explicit).ThenByDescending(t => t.TextScore)
            .ThenByDescending(t => t.Task.Status != "done").ThenByDescending(t => t.Author)
            .ThenByDescending(t => t.Task.LastActivityAt).ThenBy(t => t.Task.Id).ToArray();
        if (ranked.Count(t => t.Explicit) > 20)
            throw new AnalysisValidationException("more_than_20_explicit_candidate_tasks");
        return new(ranked.Take(20).Select(t => t.Task).ToArray(), ranked.Length > 20);
    }

    private static int TextScore(string title, string[] texts, HashSet<string> words)
    {
        var titleWords = Words(title).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (titleWords.Length == 0) return 0;
        var overlap = titleWords.Count(words.Contains);
        // Distinctive whole titles work for short names; otherwise require multiple matching terms.
        var exact = title.Trim().Length >= 6 && texts.Any(text => Regex.IsMatch(text,
            @"(?<![\p{L}\p{N}_])" + Regex.Escape(title.Trim()) + @"(?![\p{L}\p{N}_])", RegexOptions.IgnoreCase));
        return exact ? 100 + overlap : overlap >= 2 && overlap * 2 >= titleWords.Length ? overlap : 0;
    }

    private static IEnumerable<string> Words(string text) => Regex.Matches(text, @"[\p{L}\p{N}_-]{3,}")
        .Select(m => m.Value).Where(w => !StopWords.Contains(w));
}
