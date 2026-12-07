using System.ComponentModel.DataAnnotations;
using AnalyticsService.Analysis;
using AnalyticsService.Contracts;
using AnalyticsService.Validation;
using Shared.Contracts.Telegram;

namespace TeamMemory.UnitTests.Analytics;

public sealed class ValidationTests
{
    [Fact]
    public void ValidatesTelegramMessageDtoBoundaries()
    {
        var message = new TelegramMessageCreated
        {
            Source = "telegram",
            CorrelationId = "validation-check",
            ChatId = -100,
            MessageId = 1,
            SenderId = 7,
            SenderUsername = "developer",
            Text = "Work update"
        };
        var dto = TelegramMessageDto.FromEvent(message, "team-a");
        dto.Validate();
        (dto with { MessageId = long.MaxValue, SenderId = long.MaxValue, Text = new string('x', 32000) }).Validate();

        TelegramMessageDto[] invalidMessages =
        [
            dto with { EventId = Guid.Empty },
            dto with { Source = "github" },
            dto with { SourceInstance = " " },
            dto with { SourceInstance = null! },
            dto with { CorrelationId = "" },
            dto with { CorrelationId = null! },
            dto with { SenderId = null },
            dto with { SenderId = 0 },
            dto with { MessageId = 0 },
            dto with { Text = "   " },
            dto with { Text = new string('x', 32001) },
            dto with { Text = null! },
            dto with { OccurredAt = default },
            dto with { TeamId = null },
            dto with { TeamId = " " }
        ];

        foreach (var invalid in invalidMessages)
        {
            Assert.Throws<ArgumentException>(() => invalid.Validate());
        }
    }

    [Fact]
    public void ValidatesAnalyticsOptionsAndTeamLookup()
    {
        AssertValid(new AnalyticsOptions(), true);
        var options = new AnalyticsOptions();
        Assert.Equal("-5551321053", options.GetTeamId(-5551321053));
        options.ChatTeams["-5551321053"] = "custom-team";
        Assert.Equal("custom-team", options.GetTeamId(-5551321053));
        options.ChatTeams["-5551321053"] = " ";
        Assert.Equal("-5551321053", options.GetTeamId(-5551321053));

        AssertValid(new AnalyticsOptions { MaxWaitSeconds = 59 }, false);
        AssertValid(new AnalyticsOptions { MaxWaitSeconds = 60 }, true);
        AssertValid(new AnalyticsOptions { MaxMessages = 101 }, false);
        AssertValid(new AnalyticsOptions { PollSeconds = 0 }, false);
        AssertValid(new AnalyticsOptions { MinimumConfidence = double.NaN }, false);
        AssertValid(new AnalyticsOptions { MinimumConfidence = 1.01 }, false);
        AssertValid(new AnalyticsOptions { RiskMultiplier = double.PositiveInfinity }, false);
        AssertValid(new AnalyticsOptions { RiskMultiplier = double.NaN }, false);
        AssertValid(new AnalyticsOptions { RiskMultiplier = double.Epsilon }, true);
    }

    [Fact]
    public void ValidatesLlmOptions()
    {
        AssertValid(new LlmApiOptions(), true);
        AssertValid(new LlmApiOptions { Endpoint = "https://example.com/v1/chat/completions" }, true);
        AssertValid(new LlmApiOptions { Endpoint = "not-a-url" }, false);
        AssertValid(new LlmApiOptions { Endpoint = "file:///model" }, false);
        AssertValid(new LlmApiOptions { Endpoint = "http://" }, false);
        AssertValid(new LlmApiOptions { Model = " " }, false);
        AssertValid(new LlmApiOptions { MaxTokens = 0 }, false);
        AssertValid(new LlmApiOptions { TimeoutSeconds = 0 }, false);
        AssertValid(new LlmApiOptions { TimeoutSeconds = 3601 }, false);
        AssertValid(new LlmApiOptions { UseJsonMode = false }, true);
    }

    [Fact]
    public void NotDefaultRejectsOnlyDefaultValues()
    {
        var attribute = new NotDefaultAttribute();
        Assert.False(attribute.IsValid(null));
        Assert.False(attribute.IsValid(Guid.Empty));
        Assert.True(attribute.IsValid(Guid.NewGuid()));
        Assert.False(attribute.IsValid(default(DateTimeOffset)));
        Assert.True(attribute.IsValid(DateTimeOffset.UtcNow));
    }

    private static void AssertValid(object value, bool expected)
    {
        var actual = Validator.TryValidateObject(value, new ValidationContext(value), [], validateAllProperties: true);
        Assert.Equal(expected, actual);
    }
}
