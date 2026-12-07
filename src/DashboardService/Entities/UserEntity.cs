namespace GroupDashboard.Api.Entities;

public sealed class UserEntity
{
    public long TelegramId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }
}
