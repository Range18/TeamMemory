using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Hubs;
using GroupDashboard.Api.Messaging;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal static class GroupRegistrationChecks
{
    public static async Task Run(string template)
    {
        var connection = new NpgsqlConnectionStringBuilder(template)
        {
            Database = "dashboard_groups_checks_" + Guid.NewGuid().ToString("N")
        };
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection.ConnectionString).Options;
        await using var db = new AppDbContext(options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS group_managers (
                    chat_id bigint NOT NULL REFERENCES groups(chat_id) ON DELETE CASCADE,
                    manager_telegram_id bigint NOT NULL,
                    connected_at_utc timestamp with time zone NOT NULL,
                    CONSTRAINT pk_group_managers PRIMARY KEY (chat_id, manager_telegram_id)
                );
                """);

            var registrar = new GroupRegistrar(
                db,
                new NoopHubContext(),
                new GroupAccessPolicy(new ProductionEnvironment()),
                NullLogger<GroupRegistrar>.Instance);
            var now = DateTimeOffset.UtcNow;

            await registrar.RegisterAsync(-100, "Team", "team", 10, "connected", now, 7, CancellationToken.None);
            await registrar.RegisterAsync(-100, "Team", "team", 10, "connected", now, 8, CancellationToken.None);
            await registrar.RegisterAsync(-100, "Team", "team", 10, "connected", now, 7, CancellationToken.None);

            Assert(await db.Groups.CountAsync() == 1, "Repeated linking created duplicate groups.");
            Assert(await db.GroupManagers.CountAsync() == 2, "Two managers were not linked to one group.");

            await registrar.RegisterAsync(-100, "Old name", null, null, "connected", now.AddMinutes(-5), 9, CancellationToken.None);
            var group = await db.Groups.AsNoTracking().SingleAsync();
            Assert(group.Title == "Team", "Stale event overwrote newer group metadata.");
            Assert(await db.GroupManagers.CountAsync() == 3, "Stale event did not link its manager.");

            await registrar.RegisterAsync(-100, "Renamed", "team", 12, "connected", now.AddMinutes(5), null, CancellationToken.None);
            group = await db.Groups.AsNoTracking().SingleAsync();
            Assert(group.Title == "Renamed" && group.MemberCount == 12, "Newer event did not update group metadata.");
            Console.WriteLine("PASS: one group, multiple managers, idempotent repeated events");
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "checks";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopHubContext : IHubContext<GroupsHub>
    {
        public IHubClients Clients { get; } = new NoopClients();
        public IGroupManager Groups { get; } = new NoopGroupManager();
    }

    private sealed class NoopClients : IHubClients
    {
        public IClientProxy All => NoopProxy.Instance;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => NoopProxy.Instance;
        public IClientProxy Client(string connectionId) => NoopProxy.Instance;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => NoopProxy.Instance;
        public IClientProxy Group(string groupName) => NoopProxy.Instance;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => NoopProxy.Instance;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => NoopProxy.Instance;
        public IClientProxy User(string userId) => NoopProxy.Instance;
        public IClientProxy Users(IReadOnlyList<string> userIds) => NoopProxy.Instance;
    }

    private sealed class NoopProxy : IClientProxy
    {
        public static readonly NoopProxy Instance = new();
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
