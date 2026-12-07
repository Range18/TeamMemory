using System.Globalization;
using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Contracts;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GroupDashboard.Api.Messaging;

// Единая точка регистрации группы и привязки менеджера.
// Используется и внешним groups.updated.v1, и событием chat_shared из Ingestion.
public sealed class GroupRegistrar(
    AppDbContext db,
    IHubContext<GroupsHub> hub,
    GroupAccessPolicy access,
    ILogger<GroupRegistrar> logger)
{
    public async Task<bool> RegisterAsync(
        long chatId,
        string title,
        string? username,
        int? memberCount,
        string status,
        DateTimeOffset updatedAtUtc,
        long? managerTelegramId,
        CancellationToken cancellationToken)
    {
        var updated = updatedAtUtc.ToUniversalTime();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Метаданные обновляем только более свежим событием, чтобы поздний
        // chat_shared не затирал данные из groups.updated.v1.
        var groupChanged = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "groups" (chat_id, title, username, member_count, status, updated_at_utc)
            VALUES ({chatId}, {title.Trim()}, {username}, {memberCount}, {status}, {updated})
            ON CONFLICT (chat_id) DO UPDATE SET
                title = EXCLUDED.title,
                username = EXCLUDED.username,
                member_count = EXCLUDED.member_count,
                status = EXCLUDED.status,
                updated_at_utc = EXCLUDED.updated_at_utc
            WHERE EXCLUDED.updated_at_utc >= "groups".updated_at_utc
            """, cancellationToken) > 0;

        var managerLinked = false;
        if (managerTelegramId is long managerId)
        {
            await VerifiedUserStore.Ensure(db, managerId, DateTimeOffset.UtcNow, cancellationToken);
            managerLinked = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "group_managers" (chat_id, manager_telegram_id, connected_at_utc)
                VALUES ({chatId}, {managerId}, {DateTimeOffset.UtcNow})
                ON CONFLICT (chat_id, manager_telegram_id) DO NOTHING
                """, cancellationToken) > 0;
        }

        if (!groupChanged && !managerLinked)
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var group = await db.Groups
            .AsNoTracking()
            .SingleAsync(item => item.ChatId == chatId, cancellationToken);
        var managerIds = await db.GroupManagers
            .AsNoTracking()
            .Where(item => item.ChatId == chatId)
            .Select(item => item.ManagerTelegramId)
            .ToArrayAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        var dto = new GroupDto(
            group.ChatId.ToString(CultureInfo.InvariantCulture),
            group.Title,
            group.Username,
            group.MemberCount,
            group.Status,
            group.UpdatedAtUtc);

        foreach (var recipient in access.NotificationRecipients(managerIds))
        {
            await hub.Clients.Group(GroupsHub.ManagerGroup(recipient))
                .SendAsync("GroupUpdated", dto, cancellationToken);
        }

        logger.LogInformation(
            "Registered group {ChatId}; managers: {Managers}",
            chatId,
            string.Join(",", managerIds));

        return true;
    }
}
