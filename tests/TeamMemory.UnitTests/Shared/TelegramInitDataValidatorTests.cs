using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Shared.Web.Authentication;
using TeamMemory.UnitTests.TestSupport;

namespace TeamMemory.UnitTests.Authentication;

public sealed class TelegramInitDataValidatorTests
{
    private const string BotToken = "123:test-token";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AcceptsValidInitDataAndChecksAuthDateBoundaries()
    {
        var validator = CreateValidator();

        Assert.True(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds()), out var userId));
        Assert.Equal(7L, userId);
        Assert.True(validator.TryGetUserId(BuildInitData(Now.AddMinutes(-5).ToUnixTimeSeconds()), out _));
        Assert.True(validator.TryGetUserId(BuildInitData(Now.AddSeconds(60).ToUnixTimeSeconds()), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.AddMinutes(-5).AddSeconds(-1).ToUnixTimeSeconds()), out userId));
        Assert.Equal(0L, userId);
        Assert.False(validator.TryGetUserId(BuildInitData(Now.AddSeconds(61).ToUnixTimeSeconds()), out _));
    }

    [Fact]
    public void RejectsMissingOrMalformedInput()
    {
        var validator = CreateValidator();

        Assert.False(validator.TryGetUserId(null, out _));
        Assert.False(validator.TryGetUserId("", out _));
        Assert.False(validator.TryGetUserId(new string('a', 16385), out _));
        Assert.False(validator.TryGetUserId("hash=" + new string('0', 64), out _));

        var valid = BuildInitData(Now.ToUnixTimeSeconds());
        Assert.False(validator.TryGetUserId(valid[..^1], out _));
        Assert.False(validator.TryGetUserId(valid[..^1] + "z", out _));
        Assert.False(validator.TryGetUserId(valid[..^1] + (valid[^1] == 'a' ? 'b' : 'a'), out _));

        var duplicate = "auth_date=" + Now.ToUnixTimeSeconds() + "&auth_date=" + Now.ToUnixTimeSeconds()
            + "&user=%7B%22id%22%3A7%7D&hash=" + new string('0', 64);
        Assert.False(validator.TryGetUserId(duplicate, out _));

        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), authDate: null), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), includeUser: false), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), user: "not-json"), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), userId: 0), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), userId: -1), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), user: """{"id":"x"}"""), out _));
        Assert.False(validator.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds(), authDate: "yesterday"), out _));
    }

    [Fact]
    public void RejectsMissingBotTokenAndSupportsCustomMaxAge()
    {
        var noToken = new TelegramInitDataValidator(new ConfigurationBuilder().Build(), new FakeTimeProvider(Now));
        Assert.False(noToken.TryGetUserId(BuildInitData(Now.ToUnixTimeSeconds()), out _));

        var longLived = new TelegramInitDataValidator(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Telegram:BotToken"] = BotToken,
                    ["MiniApp:InitDataMaxAgeMinutes"] = "10"
                })
                .Build(),
            new FakeTimeProvider(Now));
        Assert.True(longLived.TryGetUserId(BuildInitData(Now.AddMinutes(-9).ToUnixTimeSeconds()), out _));
        Assert.False(longLived.TryGetUserId(BuildInitData(Now.AddMinutes(-11).ToUnixTimeSeconds()), out _));
    }

    private static TelegramInitDataValidator CreateValidator() => new(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telegram:BotToken"] = BotToken,
                ["MiniApp:InitDataMaxAgeMinutes"] = "5"
            })
            .Build(),
        new FakeTimeProvider(Now));

    private static string BuildInitData(long unixTime, string? authDate = "auto", string? user = null,
        long userId = 7, bool includeUser = true)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (authDate is not null)
            fields["auth_date"] = authDate == "auto" ? unixTime.ToString(CultureInfo.InvariantCulture) : authDate;
        var userValue = includeUser ? user ?? $$"""{"id":{{userId}}}""" : null;
        if (userValue is not null) fields["user"] = userValue;
        fields["query_id"] = "AAH-test";

        var dataCheckString = string.Join("\n", fields.Select(pair => $"{pair.Key}={pair.Value}"));
        var secretKey = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("WebAppData"),
            Encoding.UTF8.GetBytes(BotToken));
        var hash = Convert.ToHexString(HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString)))
            .ToLowerInvariant();
        return string.Join("&", fields.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"))
            + "&hash=" + hash;
    }
}
