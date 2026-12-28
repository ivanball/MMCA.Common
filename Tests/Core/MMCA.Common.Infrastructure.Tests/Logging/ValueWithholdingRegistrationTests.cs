using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Logging;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>
/// Where the withholding logger factory goes: in front of the last registered factory, however that
/// one was registered, once. And what the wrapper hands straight to the factory behind it.
/// </summary>
public sealed class ValueWithholdingRegistrationTests
{
    [Fact]
    public void WithNoLoggerFactory_NothingIsRegistered()
    {
        var services = new ServiceCollection();

        services.AddValueWithholding().Should().BeSameAs(services);

        services.Should().BeEmpty();
    }

    [Fact]
    public async Task OfTwoFactories_TheLastOneIsWrapped()
    {
        var firstCapture = new LogCapture();
        var lastCapture = new LogCapture();
        using var first = LoggerFactory.Create(logging => logging.AddProvider(firstCapture));
        using var last = LoggerFactory.Create(logging => logging.AddProvider(lastCapture));
        var services = new ServiceCollection();
        services.AddSingleton(first);
        services.AddSingleton(last);

        services.AddValueWithholding();

        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("Shop").LogWarning(SaveFailures.Caught(), "Could not save");
        lastCapture.Lines.Should().ContainSingle().Which.Exception.Should().BeOfType<ValuesWithheldException>();
        firstCapture.Lines.Should().BeEmpty();
        provider.GetServices<ILoggerFactory>().Should().Contain(first, "the earlier registration stays as it was");
    }

    [Fact]
    public async Task AFactoryRegisteredWithADelegate_IsWrapped()
    {
        var capture = new LogCapture();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging.AddProvider(capture)));

        services.AddValueWithholding();

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<ILoggerFactory>();
        factory.CreateLogger("Shop").LogWarning(SaveFailures.Caught(), "Could not save");
        capture.Lines.Should().ContainSingle().Which.Exception.Should().BeOfType<ValuesWithheldException>();
        provider.GetRequiredService<ILoggerFactory>().Should().BeSameAs(factory, "the factory stays a singleton");
    }

    [Fact]
    public void ASecondCall_ChangesNothing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValueWithholding();
        ServiceDescriptor[] afterTheFirst = [.. services];

        services.AddValueWithholding();

        services.Should().Equal(afterTheFirst);
    }

    [Fact]
    public void AddInfrastructureCalledByTwoModules_WrapsOnce()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var plain = LoggerFactoryOf(services);

        services.AddInfrastructure(configuration);
        var wrapped = LoggerFactoryOf(services);
        services.AddInfrastructure(configuration);

        wrapped.Should().NotBeSameAs(plain, "AddInfrastructure puts the wrapper in front");
        LoggerFactoryOf(services).Should().BeSameAs(wrapped);
    }

    [Fact]
    public void TheWrapper_HandsEverythingElseToTheInnerFactoryAndLogger()
    {
        var scope = new object();
        var scopeHandle = Mock.Of<IDisposable>();
        var provider = Mock.Of<ILoggerProvider>();
        var innerLogger = new Mock<ILogger>();
        innerLogger.Setup(logger => logger.IsEnabled(LogLevel.Debug)).Returns(true);
        innerLogger.Setup(logger => logger.BeginScope(scope)).Returns(scopeHandle);
        var inner = new Mock<ILoggerFactory>();
        inner.Setup(factory => factory.CreateLogger("Shop")).Returns(innerLogger.Object);

        var sut = new ValueWithholdingLoggerFactory(inner.Object);
        var logger = sut.CreateLogger("Shop");
        sut.AddProvider(provider);

        logger.IsEnabled(LogLevel.Debug).Should().BeTrue();
        logger.IsEnabled(LogLevel.Trace).Should().BeFalse();
        logger.BeginScope(scope).Should().BeSameAs(scopeHandle);
        inner.Verify(factory => factory.AddProvider(provider), Times.Once);
        inner.Verify(factory => factory.Dispose(), Times.Never);

        sut.Dispose();

        inner.Verify(factory => factory.Dispose(), Times.Once);
    }

    private static ServiceDescriptor LoggerFactoryOf(IServiceCollection services) =>
        services.Last(descriptor => descriptor.ServiceType == typeof(ILoggerFactory));
}
