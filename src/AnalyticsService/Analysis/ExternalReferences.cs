using System.Text.RegularExpressions;

namespace AnalyticsService.Analysis;

public static partial class ExternalReferences
{
    [GeneratedRegex(@"https://(?:github\.com|gitlab\.com)/[\w.-]+/[\w.-]+/(?:pull|issues|commit|-/(?:merge_requests|commit))/[\w.-]+", RegexOptions.IgnoreCase)]
    private static partial Regex Links();
    [GeneratedRegex(@"(?<!\w)#\d+\b")]
    private static partial Regex Numbers();
    public static string[] Extract(string text) => Links().Matches(text).Select(m => m.Value.TrimEnd('.'))
        .Concat(Numbers().Matches(text).Select(m => m.Value)).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray();
}
