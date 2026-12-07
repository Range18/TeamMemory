using IngestionService.Contracts;
using Shared.Contracts.Telegram;
using Telegram.Bot.Types;

namespace TeamMemory.UnitTests.Ingestion;

public sealed class TelegramMappingTests
{
    private static readonly DateTime Date = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void MapsCreatedMessageWithStableIdentityAndReplySnapshot()
    {
        var update = UpdateWithMessage(new Message
        {
            Id = 1,
            Chat = new Chat { Id = -100 },
            From = new User { Id = 7, FirstName = "manager", LastName = "user", Username = "manager_user" },
            Text = "Work update",
            Date = Date,
            MessageThreadId = 42,
            ReplyToMessage = new Message
            {
                Id = 9,
                Chat = new Chat { Id = -100 },
                From = new User { Id = 8, FirstName = "Owner", Username = "owner" },
                Text = "Original",
                Date = Date.AddMinutes(-1)
            }
        });

        var created = Assert.IsType<TelegramMessageCreated>(TelegramEventMapper.FromUpdate(update, "bot-a"));
        Assert.Equal(-100L, created.ChatId);
        Assert.Equal(1L, created.MessageId);
        Assert.Equal(42L, created.ThreadId);
        Assert.Equal("manager_user", created.SenderUsername);
        Assert.Contains("manager", created.SenderAliases);
        Assert.Equal("Work update", created.Text);
        Assert.Equal(9L, created.ReplyToMessageId);
        var reply = Assert.IsType<TelegramReplySnapshot>(created.ReplyToMessage);
        Assert.Equal("Original", reply.Text);
        Assert.Equal(8L, reply.SenderId);
        Assert.Equal(created.EventId, TelegramEventMapper.FromUpdate(update, "bot-a")!.EventId);
        Assert.NotEqual(created.EventId, TelegramEventMapper.FromUpdate(update, "bot-b")!.EventId);
    }

    [Fact]
    public void SupportsCaptionEditsAndRejectsUnsupportedUpdates()
    {
        var message = new Message
        {
            Id = 1,
            Chat = new Chat { Id = -100 },
            From = new User { Id = 7, FirstName = "manager" },
            Caption = "Caption text",
            Date = Date
        };
        var caption = Assert.IsType<TelegramMessageCreated>(
            TelegramEventMapper.FromUpdate(UpdateWithMessage(message), "bot-a"));
        Assert.Equal("Caption text", caption.Text);

        message.EditDate = Date.AddMinutes(1);
        var editedUpdate = new Update { Id = 2, EditedMessage = message };
        var edited = Assert.IsType<TelegramMessageEdited>(
            TelegramEventMapper.FromUpdate(editedUpdate, "bot-a"));
        Assert.Equal("Caption text", edited.NewText);
        Assert.Equal(Date, edited.OriginalOccurredAt!.Value.UtcDateTime);
        Assert.Equal(Date.AddMinutes(1), edited.OccurredAt.UtcDateTime);

        Assert.Null(TelegramEventMapper.FromUpdate(new Update { Id = 3 }, "bot-a"));
        Assert.Null(TelegramEventMapper.FromUpdate(UpdateWithMessage(new Message
        {
            Id = 1,
            Chat = new Chat { Id = -100 },
            Date = Date
        }), "bot-a"));
        Assert.Null(TelegramEventMapper.FromUpdate(UpdateWithMessage(new Message
        {
            Id = 1,
            Chat = new Chat { Id = -100 },
            From = new User { Id = 7, FirstName = "manager" },
            Text = " ",
            Date = Date
        }), "bot-a"));
    }

    [Fact]
    public void MapsChatSharedWithTitleFallbacksAndTruncation()
    {
        var update = UpdateWithMessage(new Message
        {
            Id = 1,
            Chat = new Chat { Id = 7 },
            From = new User { Id = 7, FirstName = "Admin" },
            Date = Date,
            ChatShared = new ChatShared
            {
                RequestId = 5,
                ChatId = -1001234567890,
                Title = "Team",
                Username = "team"
            }
        });

        var first = Assert.IsType<TelegramGroupConnected>(TelegramEventMapper.FromUpdate(update, "default"));
        var second = Assert.IsType<TelegramGroupConnected>(TelegramEventMapper.FromUpdate(update, "default"));
        Assert.Equal(-1001234567890, first.ChatId);
        Assert.Equal("Team", first.Title);
        Assert.Equal("team", first.Username);
        Assert.Equal(7L, first.ManagerTelegramId);
        Assert.Equal("connected", first.Status);
        Assert.Equal(first.EventId, second.EventId);

        update.Message!.ChatShared!.Title = " ";
        var usernameFallback = Assert.IsType<TelegramGroupConnected>(
            TelegramEventMapper.FromUpdate(update, "default"));
        Assert.Equal("team", usernameFallback.Title);

        update.Message.ChatShared.Username = null;
        var idFallback = Assert.IsType<TelegramGroupConnected>(
            TelegramEventMapper.FromUpdate(update, "default"));
        Assert.Equal("Группа -1001234567890", idFallback.Title);

        update.Message.ChatShared.Title = new string('x', 300);
        var truncated = Assert.IsType<TelegramGroupConnected>(
            TelegramEventMapper.FromUpdate(update, "default"));
        Assert.Equal(256, truncated.Title.Length);
    }

    [Fact]
    public void MapsReplySnapshotsAndRejectsNull()
    {
        Assert.Null(TelegramReplyMapper.FromMessage(null));

        var snapshot = Assert.IsType<TelegramReplySnapshot>(TelegramReplyMapper.FromMessage(new Message
        {
            Id = 3,
            Chat = new Chat { Id = -100 },
            From = new User { Id = 8, FirstName = "Owner", Username = "owner" },
            Caption = "Caption",
            Date = Date,
            MessageThreadId = 42
        }));

        Assert.Equal(-100L, snapshot.ChatId);
        Assert.Equal(3L, snapshot.MessageId);
        Assert.Equal(42L, snapshot.ThreadId);
        Assert.Equal(8L, snapshot.SenderId);
        Assert.Equal("owner", snapshot.SenderUsername);
        Assert.Equal("Caption", snapshot.Text);
        Assert.Equal(Date, snapshot.OccurredAt!.Value.UtcDateTime);
    }

    private static Update UpdateWithMessage(Message message) => new() { Id = 1, Message = message };
}
