using GroupDashboard.Api.Auth;
using Microsoft.Extensions.Hosting;
using TeamMemory.UnitTests.TestSupport;

namespace TeamMemory.UnitTests.Dashboard;

public sealed class GroupAccessPolicyTests
{
    [Fact]
    public void DevelopmentManagerCanViewAllGroups()
    {
        var policy = new GroupAccessPolicy(new FakeHostEnvironment(Environments.Development));
        Assert.True(policy.CanViewAllGroups(GroupAccessPolicy.DevelopmentManagerId));
        Assert.False(policy.CanViewAllGroups(GroupAccessPolicy.DevelopmentManagerId + 1));
    }

    [Fact]
    public void ProductionManagerCannotViewAllGroups()
    {
        var policy = new GroupAccessPolicy(new FakeHostEnvironment(Environments.Production));
        Assert.False(policy.CanViewAllGroups(GroupAccessPolicy.DevelopmentManagerId));
    }

    [Fact]
    public void NotificationRecipientsAreDistinctAndIncludeDevelopmentManager()
    {
        var development = new GroupAccessPolicy(new FakeHostEnvironment(Environments.Development));
        var developmentRecipients = development.NotificationRecipients([7, 7, 8]).ToArray();
        Assert.Equal([7L, 8L, GroupAccessPolicy.DevelopmentManagerId], developmentRecipients);

        var production = new GroupAccessPolicy(new FakeHostEnvironment(Environments.Production));
        Assert.Equal([7L, 8L], production.NotificationRecipients([7, 8, 7]).ToArray());
    }
}
