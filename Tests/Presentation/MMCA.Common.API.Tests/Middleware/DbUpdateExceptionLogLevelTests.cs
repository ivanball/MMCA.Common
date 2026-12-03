using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Middleware;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using Moq;

namespace MMCA.Common.API.Tests.Middleware;

/// <summary>
/// API-109: every <see cref="DbUpdateException"/> is still answered 409, but only a failure no retry
/// fixes is logged at Error. A concurrency conflict, and a unique-key race the host's detector
/// recognizes, are normal concurrent traffic and log at Warning, so they no longer page anyone.
/// </summary>
public sealed class DbUpdateExceptionLogLevelTests
{
    [Fact]
    public async Task AConcurrencyConflict_IsLoggedAtWarning()
    {
        var (level, status) = await HandleAsync(new DbUpdateConcurrencyException("token mismatch"), detector: null);

        level.Should().Be(LogLevel.Warning);
        status.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task AUniqueKeyViolationTheDetectorRecognizes_IsLoggedAtWarning()
    {
        var exception = new DbUpdateException("duplicate key", new InvalidOperationException("inner"));
        var detector = new Mock<IUniqueConstraintViolationDetector>();
        detector.Setup(x => x.IsUniqueConstraintViolation(exception)).Returns(true);

        var (level, status) = await HandleAsync(exception, detector.Object);

        level.Should().Be(LogLevel.Warning);
        status.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task AnUnclassifiedFailure_StaysAtError()
    {
        var exception = new DbUpdateException("foreign key", new InvalidOperationException("inner"));
        var detector = new Mock<IUniqueConstraintViolationDetector>();
        detector.Setup(x => x.IsUniqueConstraintViolation(exception)).Returns(false);

        var (level, status) = await HandleAsync(exception, detector.Object);

        level.Should().Be(LogLevel.Error, "a foreign-key or constraint failure is not fixed by a retry");
        status.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task WithNoDetectorRegistered_ANonConcurrencyFailureStaysAtError()
    {
        var (level, _) = await HandleAsync(
            new DbUpdateException("duplicate key", new InvalidOperationException("inner")), detector: null);

        level.Should().Be(LogLevel.Error);
    }

    private static async Task<(LogLevel Level, int Status)> HandleAsync(
        DbUpdateException exception,
        IUniqueConstraintViolationDetector? detector)
    {
        var services = new ServiceCollection();
        if (detector is not null)
            services.AddSingleton(detector);

        var problemDetailsService = new Mock<IProblemDetailsService>();
        problemDetailsService.Setup(x => x.TryWriteAsync(It.IsAny<ProblemDetailsContext>())).ReturnsAsync(true);
        var logger = new RecordingLogger();
        var sut = new DbUpdateExceptionHandler(problemDetailsService.Object, logger);
        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        await sut.TryHandleAsync(httpContext, exception, CancellationToken.None);

        logger.Levels.Should().ContainSingle();
        return (logger.Levels[0], httpContext.Response.StatusCode);
    }

    private sealed class RecordingLogger : ILogger<DbUpdateExceptionHandler>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}
