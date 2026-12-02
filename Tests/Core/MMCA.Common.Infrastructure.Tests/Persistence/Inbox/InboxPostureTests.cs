using AwesomeAssertions;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Infrastructure.Persistence.Inbox;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox;

/// <summary>
/// EVT-105 / M7: the one rule every inbox-horizon reader (cleanup sweep, republish guard, broker
/// receive pipeline) resolves through. A host with no inbox has no inbox window and no horizon,
/// whatever Inbox:RetentionDays says.
/// </summary>
public sealed class InboxPostureTests
{
    [Fact]
    public void BrokerHost_TakesTheConfiguredWindowAndHorizon()
    {
        var posture = new InboxPosture(new MessageBusSettings { Provider = MessageBusProviders.RabbitMq }, new InboxSettings { RetentionDays = 12 });

        posture.IsEnabled.Should().BeTrue();
        posture.RetentionDays.Should().Be(12);
        posture.Horizon.Should().Be(TimeSpan.FromDays(12));
    }

    [Fact]
    public void BrokerHost_DefaultsToAThirtyDayHorizon()
    {
        var posture = new InboxPosture(new MessageBusSettings { Provider = MessageBusProviders.RabbitMq }, new InboxSettings());

        posture.Horizon.Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    public void BrokerHost_RetentionZero_HasNoHorizon()
    {
        var posture = new InboxPosture(new MessageBusSettings { Provider = MessageBusProviders.RabbitMq }, new InboxSettings { RetentionDays = 0 });

        posture.IsEnabled.Should().BeTrue();
        posture.Horizon.Should().BeNull("rows kept forever dedupe an event of any age");
    }

    [Theory]
    [InlineData(MessageBusProviders.InProcess, true)]
    [InlineData(MessageBusProviders.RabbitMq, false)]
    public void HostWithoutAnInbox_HasNoWindowAndNoHorizon(string provider, bool enableInbox)
    {
        var posture = new InboxPosture(new MessageBusSettings { Provider = provider, EnableInbox = enableInbox }, new InboxSettings { RetentionDays = 12 });

        posture.IsEnabled.Should().BeFalse();
        posture.RetentionDays.Should().Be(0, "there are no inbox rows to sweep");
        posture.Horizon.Should().BeNull("there is nothing to dedupe against, so age proves nothing");
    }
}
