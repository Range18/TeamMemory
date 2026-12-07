using AnalyticsService.Analysis;

namespace TeamMemory.UnitTests.Analytics;

public sealed class ExternalReferencesTests
{
    [Fact]
    public void ExtractsSupportedLinksAndIssueNumbers()
    {
        var references = ExternalReferences.Extract(
            "See https://github.com/acme/app/pull/42, https://gitlab.com/acme/app/-/merge_requests/7. " +
            "Also https://github.com/acme/app/issues/9 and #42, but not #word.");

        Assert.Contains("https://github.com/acme/app/pull/42", references);
        Assert.Contains("https://gitlab.com/acme/app/-/merge_requests/7", references);
        Assert.Contains("https://github.com/acme/app/issues/9", references);
        Assert.Contains("#42", references);
        Assert.DoesNotContain("#word", references);
    }

    [Fact]
    public void RemovesTrailingDotsAndDuplicates()
    {
        var references = ExternalReferences.Extract(
            "https://github.com/acme/app/pull/42. https://github.com/acme/app/pull/42 https://github.com/acme/app/pull/42");

        Assert.Equal(["https://github.com/acme/app/pull/42"], references);
    }

    [Fact]
    public void IgnoresUnsupportedHostsAndEmptyText()
    {
        Assert.Empty(ExternalReferences.Extract("https://example.com/acme/app/pull/42"));
        Assert.Empty(ExternalReferences.Extract(""));
    }
}
