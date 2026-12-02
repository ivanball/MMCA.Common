using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.UI.Maui.Capabilities.Notifications;
using MMCA.Common.UI.Services.Capabilities.Navigation;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Notifications;

/// <summary>
/// Tests for the notification-tap route rule (G26-1). <c>NotificationTapRoute</c> ships in the
/// MAUI-TFM package but uses no MAUI API, so the test project compiles the source file directly. The
/// tap arrives in a Plugin.LocalNotification callback, where a throw from the dispatcher's
/// <see cref="IDeepLinkDispatcher.Publish"/> would reach the unhandled-error handler; scheduling
/// refuses the same routes so the caller bug shows where it was written.
/// </summary>
public sealed class NotificationTapRouteTests
{
    public static TheoryData<string> UnsafeRoutes =>
    [
        "conference/sessions/42",
        "//attacker.example/p",
        "/\\attacker.example",
        "https://attacker.example/p",
        "/",
        "/a%00b",
        "/%2Fattacker.example/p",
        "/a/..%2Fb",
        "/a\r\nb",
    ];

    public static TheoryData<string> SafeRoutes =>
    [
        "/conference/sessions/42",
        "/conference/sessions/42?tab=info",
        "/auth/confirm?code=abc#token",
        "/a%20b",
    ];

    private readonly Mock<IDeepLinkDispatcher> _dispatcher = new();

    [Theory]
    [MemberData(nameof(SafeRoutes))]
    public void TryPublish_PublishesAnAppRelativeRoute(string route)
    {
        var published = NotificationTapRoute.TryPublish(_dispatcher.Object, route, NullLogger.Instance);

        published.Should().BeTrue();
        _dispatcher.Verify(d => d.Publish(route), Times.Once());
    }

    [Theory]
    [MemberData(nameof(UnsafeRoutes))]
    public void TryPublish_DropsAndLogsARouteThatIsNotSafe_WithoutThrowing(string route)
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var published = NotificationTapRoute.TryPublish(_dispatcher.Object, route, logger.Object);

        published.Should().BeFalse();
        _dispatcher.Verify(d => d.Publish(It.IsAny<string>()), Times.Never());
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryPublish_IgnoresATapWithoutARoute(string? route)
    {
        NotificationTapRoute.TryPublish(_dispatcher.Object, route, NullLogger.Instance).Should().BeFalse();

        _dispatcher.Verify(d => d.Publish(It.IsAny<string>()), Times.Never());
    }

    [Theory]
    [MemberData(nameof(UnsafeRoutes))]
    public void EnsureSchedulable_RefusesARouteThatCouldNeverBePublished(string route) =>
        FluentActions.Invoking(() => NotificationTapRoute.EnsureSchedulable(route))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(route));

    [Theory]
    [MemberData(nameof(SafeRoutes))]
    [InlineData(null)]
    [InlineData("")]
    public void EnsureSchedulable_AcceptsAnAppRelativeRouteOrNone(string? route) =>
        FluentActions.Invoking(() => NotificationTapRoute.EnsureSchedulable(route)).Should().NotThrow();
}
