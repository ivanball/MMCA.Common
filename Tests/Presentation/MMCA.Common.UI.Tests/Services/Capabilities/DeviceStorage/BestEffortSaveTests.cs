using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using MMCA.Common.UI.Maui.Capabilities.DeviceStorage;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Capabilities.DeviceStorage;

/// <summary>A device setting that cannot be saved is logged and reported, never thrown at the page.</summary>
public sealed class BestEffortSaveTests
{
    [Fact]
    public void AFailedWrite_IsLoggedWithItsKey_AndAnsweredFalse()
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(LogLevel.Warning)).Returns(true);
        var failure = new IOException("disk full");

        BestEffortSave.Try("mmca.theme", () => throw failure, logger.Object).Should().BeFalse();

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("mmca.theme", StringComparison.Ordinal)),
            failure,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()));
    }

    [Fact]
    public void AFailedWrite_WithNoLogger_StillDoesNotThrow() =>
        BestEffortSave.Try("mmca.theme", static () => throw new IOException("disk full"), logger: null).Should().BeFalse();

    [Fact]
    public void AWriteThatWorks_IsAnsweredTrue()
    {
        var written = false;

        BestEffortSave.Try("mmca.theme", () => written = true, logger: null).Should().BeTrue();

        written.Should().BeTrue();
    }
}
