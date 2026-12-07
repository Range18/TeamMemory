using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Entities;
using GroupDashboard.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TeamMemory.UnitTests.TestSupport;

namespace TeamMemory.UnitTests.Dashboard;

public sealed class GroupDigestServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 12, 5);

    [Fact]
    public async Task ReturnsDigestOnlyForGroupManager()
    {
        await using var db = await CreateDatabase();
        var service = CreateService(db, Environments.Production);

        var digest = await service.Get(-100, 7, Date, CancellationToken.None);

        Assert.NotNull(digest);
        Assert.Equal(2, digest.EventCount);
        Assert.Equal(2, digest.NewTasks.Length);
        Assert.Equal(["Task 1", "Task 2"], digest.NewTasks.Select(item => item.Title));
        Assert.Null(await service.Get(-100, 8, Date, CancellationToken.None));
        Assert.Null(await service.Get(-200, 7, Date, CancellationToken.None));
    }

    [Fact]
    public async Task DevelopmentManagerCanViewAnyGroupAndMissingDateUsesServerDay()
    {
        await using var db = await CreateDatabase();
        var service = CreateService(db, Environments.Development);

        var digest = await service.Get(-100, GroupAccessPolicy.DevelopmentManagerId, null, CancellationToken.None);

        Assert.NotNull(digest);
        Assert.Equal("2026-12-05", digest.Date);
        Assert.Equal(2, digest.EventCount);
    }

    private static async Task<AppDbContext> CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"dashboard-unit-{Guid.NewGuid():N}")
            .Options;
        var db = new AppDbContext(options);
        db.Users.AddRange(
            new UserEntity { TelegramId = 7, CreatedAtUtc = Now, LastSeenAtUtc = Now },
            new UserEntity { TelegramId = 8, CreatedAtUtc = Now, LastSeenAtUtc = Now });
        var group = new GroupEntity
        {
            ChatId = -100,
            Title = "Team",
            Status = "connected",
            UpdatedAtUtc = Now
        };
        group.Managers.Add(new GroupManagerEntity
        {
            ChatId = -100,
            ManagerTelegramId = 7,
            ConnectedAtUtc = Now,
            Group = group
        });
        db.Groups.Add(group);
        db.AnalyticsEvents.AddRange(
            Event("00000000-0000-0000-0000-000000000001", "Task 1", At(10)),
            Event("00000000-0000-0000-0000-000000000002", "Task 2", At(23)),
            Event("00000000-0000-0000-0000-000000000003", "Next day",
                new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        await db.SaveChangesAsync();
        return db;
    }

    private static GroupDigestService CreateService(AppDbContext db, string environment) => new(
        db,
        Options.Create(new DigestOptions { TimeZone = "UTC" }),
        new FakeTimeProvider(Now),
        new GroupAccessPolicy(new FakeHostEnvironment(environment)));

    private static DateTimeOffset At(int hour) => new(2026, 12, 5, hour, 0, 0, TimeSpan.Zero);

    private static AnalyticsEventEntity Event(string id, string title, DateTimeOffset occurredAt) => new()
    {
        EventId = Guid.Parse(id),
        ChatId = -100,
        TaskId = Guid.NewGuid(),
        EmployeeId = 7,
        Kind = "new_task",
        Title = title,
        Description = title,
        OccurredAtUtc = occurredAt,
        ReceivedAtUtc = occurredAt
    };
}
