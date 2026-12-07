using GroupDashboard.Api.Entities;
using GroupDashboard.Api.Services;

namespace TeamMemory.UnitTests.Dashboard;

public sealed class DigestFormatterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 12, 7);

    [Fact]
    public void FormatsSectionsInEventOrderAndAppendsUpdatesFallback()
    {
        var events = new[]
        {
            Event("update", "update", "Progress", "Details", Now.AddMinutes(5)),
            Event("new", "new_task", "New task", null, Now.AddMinutes(1)),
            Event("risk", "risk", "At risk", null, Now.AddMinutes(3)),
            Event("blocker", "blocker", "Blocked", "Waiting", Now.AddMinutes(2))
        };
        var options = new DigestOptions
        {
            Template = "{{group_title}}|{{date}}|{{new_tasks}}|{{blockers}}|{{risks}}"
        };

        var digest = DigestFormatter.Format(-100, "Team", Date, options, events, Now);

        Assert.Equal("-100", digest.ChatId);
        Assert.Equal("2026-12-07", digest.Date);
        Assert.Equal(4, digest.EventCount);
        Assert.Equal(["New task"], digest.NewTasks.Select(item => item.Title));
        Assert.Equal(["Blocked"], digest.Blockers.Select(item => item.Title));
        Assert.Equal(["At risk"], digest.Risks.Select(item => item.Title));
        Assert.Equal(["Progress"], digest.Updates.Select(item => item.Title));
        Assert.Contains("Team|07.12.2026", digest.Text);
        Assert.Contains("Обновления задач:", digest.Text);
        Assert.Contains("• Progress — сотрудник 7: Details", digest.Text);
        Assert.Contains("• New task — сотрудник 7.", digest.Text);
    }

    [Fact]
    public void ShowsEmployeeNameInsteadOfIdWhenPresent()
    {
        var item = Event("new", "new_task", "Task", null, Now);
        item.EmployeeName = "gorigorioo";
        var options = new DigestOptions { Template = "{{new_tasks}}" };

        var digest = DigestFormatter.Format(-100, "Team", Date, options, [item], Now);

        Assert.Contains("• Task — gorigorioo.", digest.Text);
        Assert.DoesNotContain("сотрудник 7", digest.Text);
    }

    [Fact]
    public void UsesEmptySectionPlaceholder()
    {
        var options = new DigestOptions
        {
            Template = "{{new_tasks}}|{{blockers}}|{{risks}}"
        };

        var digest = DigestFormatter.Format(-100, "Team", Date, options, [], Now);

        Assert.Equal("— Нет новых сообщений.|— Нет новых сообщений.|— Нет новых сообщений.", digest.Text);
        Assert.Empty(digest.NewTasks);
        Assert.Empty(digest.Blockers);
        Assert.Empty(digest.Risks);
    }

    [Fact]
    public void KeepsPlaceholdersInsideDataLiteralAndUsesUpdatesPlaceholderWhenPresent()
    {
        var options = new DigestOptions
        {
            Template = "{{group_title}}|{{updates}}"
        };
        var events = new[]
        {
            Event("update", "update", "{{date}}", "{{group_title}}", Now)
        };

        var digest = DigestFormatter.Format(-100, "{{date}}", Date, options, events, Now);

        Assert.Equal("{{date}}|• {{date}} — сотрудник 7: {{group_title}}", digest.Text);
        Assert.DoesNotContain("Обновления задач", digest.Text);
    }

    [Fact]
    public void ValidatesTemplateBoundaries()
    {
        Assert.True(DigestFormatter.IsValidTemplate(new DigestOptions().Template));
        Assert.False(DigestFormatter.IsValidTemplate(" "));
        Assert.False(DigestFormatter.IsValidTemplate("{{group_title}}{{date}}"));
        Assert.False(DigestFormatter.IsValidTemplate(new string('x', 10001)));

        var required = "{{group_title}}{{date}}{{new_tasks}}{{blockers}}{{risks}}";
        var exactlyMaximum = new string('x', 10000 - required.Length) + required;
        Assert.True(DigestFormatter.IsValidTemplate(exactlyMaximum));
        Assert.False(DigestFormatter.IsValidTemplate(exactlyMaximum + "x"));
    }

    [Fact]
    public void CalculatesUtcPeriodForCalendarDay()
    {
        var (from, to) = DigestFormatter.UtcPeriod(Date, TimeZoneInfo.Utc);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero), from);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), to);
    }

    private static AnalyticsEventEntity Event(string id, string kind, string title, string? description,
        DateTimeOffset occurredAt) => new()
        {
            EventId = Guid.Parse($"00000000-0000-0000-0000-{id switch
            {
                "new" => "000000000001",
                "blocker" => "000000000002",
                "risk" => "000000000003",
                _ => "000000000004"
            }}"),
            ChatId = -100,
            TaskId = Guid.NewGuid(),
            EmployeeId = 7,
            Kind = kind,
            Title = title,
            Description = description ?? title,
            OccurredAtUtc = occurredAt,
            ReceivedAtUtc = occurredAt
        };
}
