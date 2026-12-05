using IngestionService.Contracts;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

internal static class GroupMappingChecks
{
    public static void Run()
    {
        var update = new Update
        {
            Id = 42,
            Message = new Message
            {
                Id = 1,
                Date = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc),
                Chat = new Chat { Id = 7, Type = ChatType.Private },
                From = new User { Id = 7, FirstName = "Admin" },
                ChatShared = new ChatShared
                {
                    RequestId = 5,
                    ChatId = -1001234567890,
                    Title = "Team",
                    Username = "team"
                }
            }
        };

        var first = TelegramEventMapper.FromUpdate(update, "default") as TelegramGroupConnected;
        var second = TelegramEventMapper.FromUpdate(update, "default") as TelegramGroupConnected;

        Assert(first is not null, "chat_shared was not mapped to TelegramGroupConnected.");
        Assert(first!.ChatId == -1001234567890, "chat_shared ChatId was lost.");
        Assert(first.Title == "Team" && first.Username == "team", "chat_shared title/username was lost.");
        Assert(first.ManagerTelegramId == 7, "chat_shared manager was lost.");
        Assert(first.Status == "connected", "chat_shared status is not connected.");
        Assert(second?.EventId == first.EventId, "Repeated mapping produced a different EventId.");
        Console.WriteLine("PASS: chat_shared maps to a stable TelegramGroupConnected event");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
