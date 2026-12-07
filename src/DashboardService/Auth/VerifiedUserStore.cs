using GroupDashboard.Api.Data;
using Microsoft.EntityFrameworkCore;
using Shared.Web.Authentication;

namespace GroupDashboard.Api.Auth;

public sealed class VerifiedUserStore(AppDbContext db, TimeProvider timeProvider) : IVerifiedTelegramUserStore
{
    public Task Touch(long telegramId, CancellationToken ct) => Ensure(db, telegramId, timeProvider.GetUtcNow(), ct);

    public static Task<int> Ensure(AppDbContext db, long telegramId, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO users(telegram_id,created_at_utc,last_seen_at_utc) VALUES({telegramId},{now},{now})
            ON CONFLICT(telegram_id) DO UPDATE
            SET last_seen_at_utc=GREATEST(users.last_seen_at_utc,EXCLUDED.last_seen_at_utc)
            """, ct);
}
