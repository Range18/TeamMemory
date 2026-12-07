using Microsoft.EntityFrameworkCore;

namespace GroupDashboard.Api.Data;

public static class DashboardSchema
{
    public static async Task Initialize(AppDbContext db, CancellationToken ct)
    {
        await db.Database.EnsureCreatedAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7421983103)", ct);
        foreach (var resource in new[] { "users-schema.sql", "digest-schema.sql" })
        {
            using var stream = typeof(AppDbContext).Assembly.GetManifestResourceStream("DashboardService.Data." + resource)!;
            using var reader = new StreamReader(stream);
            await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
        }
        await transaction.CommitAsync(ct);
    }
}
