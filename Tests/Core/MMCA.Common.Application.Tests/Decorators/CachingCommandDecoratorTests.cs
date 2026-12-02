using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Application.Tests.Decorators;

public sealed class CachingCommandDecoratorTests
{
    // ── Success with cache-invalidating command invalidates cache ──
    [Fact]
    public async Task HandleAsync_SuccessfulCacheInvalidatingCommand_RemovesCacheByPrefix()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance);

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Failure with cache-invalidating command does NOT invalidate cache ──
    [Fact]
    public async Task HandleAsync_FailedCacheInvalidatingCommand_DoesNotInvalidateCache()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("test", "failed")));

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance);

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());

        result.IsFailure.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Non-cache-invalidating command does not touch cache ──
    [Fact]
    public async Task HandleAsync_NonCacheInvalidatingCommand_DoesNotTouchCache()
    {
        var inner = new Mock<ICommandHandler<PlainTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<PlainTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<PlainTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<PlainTestCommand, Result>>.Instance);

        await sut.HandleAsync(new PlainTestCommand());

        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── A cache outage after commit must not fail the command (H15) ──
    [Fact]
    public async Task HandleAsync_WhenCacheInvalidationThrows_StillReturnsSuccessfulResult()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        cacheService.Setup(x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache unreachable"));

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance);

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());

        // The command committed; a best-effort invalidation failure must not turn it into a failure.
        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Post-commit cleanup is not cancelled by a client disconnect (L1) ──
    [Fact]
    public async Task HandleAsync_SuccessfulCacheInvalidatingCommand_InvalidatesWithNonCancellableToken()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand(), cts.Token);

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", CancellationToken.None),
            Times.Once);
    }

    // ── An empty prefix opts out; without the guard it would evict the whole cache (M50) ──
    [Fact]
    public async Task HandleAsync_WithEmptyCachePrefix_SkipsEviction()
    {
        var inner = new Mock<ICommandHandler<OptedOutCacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<OptedOutCacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<OptedOutCacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<OptedOutCacheInvalidatingTestCommand, Result>>.Instance);

        var result = await sut.HandleAsync(new OptedOutCacheInvalidatingTestCommand());

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── The generic delete command now evicts its aggregate's prefix (M50) ──
    [Fact]
    public async Task HandleAsync_DeleteEntityCommand_EvictsEntityPrefixOnSuccess()
    {
        var inner = new Mock<ICommandHandler<DeleteEntityCommand<CachingTestEntity, int>, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<DeleteEntityCommand<CachingTestEntity, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<DeleteEntityCommand<CachingTestEntity, int>, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<DeleteEntityCommand<CachingTestEntity, int>, Result>>.Instance);

        var result = await sut.HandleAsync(new DeleteEntityCommand<CachingTestEntity, int>(1));

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(typeof(CachingTestEntity).FullName + ":", CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_DeleteEntityCommandFailure_DoesNotEvict()
    {
        var inner = new Mock<ICommandHandler<DeleteEntityCommand<CachingTestEntity, int>, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<DeleteEntityCommand<CachingTestEntity, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("test", "missing")));

        var sut = new CachingCommandDecorator<DeleteEntityCommand<CachingTestEntity, int>, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<DeleteEntityCommand<CachingTestEntity, int>, Result>>.Instance);

        var result = await sut.HandleAsync(new DeleteEntityCommand<CachingTestEntity, int>(1));

        result.IsFailure.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── A command keyed by ICacheInvalidating<TEntity> evicts the entity prefix it never declared ──
    [Fact]
    public async Task HandleAsync_SuccessfulEntityKeyedCommand_EvictsTheEntityFullNamePrefix()
    {
        var inner = new Mock<ICommandHandler<EntityKeyedCacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<EntityKeyedCacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<EntityKeyedCacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<EntityKeyedCacheInvalidatingTestCommand, Result>>.Instance);

        var result = await sut.HandleAsync(new EntityKeyedCacheInvalidatingTestCommand(1));

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(typeof(CachingTestEntity).FullName + ":", CancellationToken.None),
            Times.Once);
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.Is<string>(p => p != typeof(CachingTestEntity).FullName + ":"), It.IsAny<CancellationToken>()),
            Times.Never,
            "the generic marker's default is exactly the entity prefix, nothing broader");
    }

    // ── Delayed re-invalidation closes the read-repopulate race (L2) ──
    [Fact]
    public async Task HandleAsync_SuccessfulCacheInvalidatingCommand_EvictsPrefixASecondTimeAfterTheDelay()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance)
        {
            // A real short delay, not a fake clock: the in-process xUnit v3 runner cannot drive
            // FakeTimeProvider through a fire-and-forget continuation.
            ReInvalidationDelay = TimeSpan.FromMilliseconds(50),
        };

        await sut.HandleAsync(new CacheInvalidatingTestCommand());
        await sut.InvalidationFollowUp;

        // A query that missed the cache before the command committed can re-populate the entry with
        // pre-write state right after the first eviction, so a second one has to follow.
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task HandleAsync_DelayedReInvalidationFails_IsSwallowed()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        cacheService
            .SetupSequence(x => x.RemoveByPrefixAsync("test-prefix:", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new InvalidOperationException("cache went away"));

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance)
        {
            ReInvalidationDelay = TimeSpan.FromMilliseconds(50),
        };

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());

        result.IsSuccess.Should().BeTrue();
        var followUp = async () => await sut.InvalidationFollowUp;
        await followUp.Should().NotThrowAsync("re-invalidation is best-effort, exactly like the first eviction");
    }

    // ── A misconfigured prefix is a bug: logged at Error, never retried, command still succeeds ──
    [Fact]
    public async Task HandleAsync_WhenTheCacheRejectsThePrefix_LogsAnErrorAndSchedulesNoRetry()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        cacheService.Setup(x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("A cache invalidation prefix must end at a ':' boundary."));

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(inner.Object, cacheService.Object, logger.Object)
        {
            ReInvalidationDelay = TimeSpan.FromMilliseconds(10),
        };

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());
        await sut.InvalidationFollowUp;
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        logger.Verify(
            l => l.Log(
                Microsoft.Extensions.Logging.LogLevel.Error,
                It.IsAny<Microsoft.Extensions.Logging.EventId>(),
                It.Is<It.IsAnyType>((state, _) => state != null && state.ToString()!.Contains(nameof(CacheInvalidatingTestCommand), StringComparison.Ordinal)),
                It.IsAny<ArgumentException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
        cacheService.Verify(
            x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the delayed attempt would fail identically, so none is scheduled");
    }

    // ── A failed first eviction still gets the delayed retry ──
    [Fact]
    public async Task HandleAsync_WhenTheFirstEvictionFails_StillRunsTheDelayedReInvalidation()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        cacheService
            .SetupSequence(x => x.RemoveByPrefixAsync("test-prefix:", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Redis write failed"))
            .Returns(Task.CompletedTask);

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance)
        {
            ReInvalidationDelay = TimeSpan.FromMilliseconds(10),
        };

        var result = await sut.HandleAsync(new CacheInvalidatingTestCommand());
        await sut.InvalidationFollowUp;

        result.IsSuccess.Should().BeTrue();
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", CancellationToken.None),
            Times.Exactly(2),
            "a failed immediate eviction (a lost generation write) must not leave the prefix un-invalidated");
    }

    // ── CQ-2: a handler that throws may already have committed, so it still evicts, then rethrows ──
    [Fact]
    public async Task HandleAsync_WhenTheHandlerThrows_EvictsTwiceThenRethrowsTheSameException()
    {
        var thrown = new InvalidOperationException("post-save hook failed");
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(thrown);

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance)
        {
            ReInvalidationDelay = TimeSpan.FromMilliseconds(10),
        };

        var act = () => sut.HandleAsync(new CacheInvalidatingTestCommand());

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(thrown);
        await sut.InvalidationFollowUp;
        cacheService.Verify(
            x => x.RemoveByPrefixAsync("test-prefix:", CancellationToken.None),
            Times.Exactly(2),
            "the eviction and its delayed follow-up both run for a write that may have committed");
    }

    [Fact]
    public async Task HandleAsync_WhenTheHandlerThrowsAndTheCacheFails_RethrowsTheHandlersException()
    {
        var inner = new Mock<ICommandHandler<CacheInvalidatingTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<CacheInvalidatingTestCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("handler"));
        cacheService.Setup(x => x.RemoveByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("cache down"));

        var sut = new CachingCommandDecorator<CacheInvalidatingTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<CacheInvalidatingTestCommand, Result>>.Instance)
        {
            ReInvalidationDelay = TimeSpan.FromMilliseconds(10),
        };

        var act = () => sut.HandleAsync(new CacheInvalidatingTestCommand());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler",
            "a cache outage must never mask the handler's own failure");
        await sut.InvalidationFollowUp;
    }

    [Fact]
    public async Task HandleAsync_WhenAHandlerOfANonInvalidatingCommandThrows_DoesNotTouchTheCache()
    {
        var inner = new Mock<ICommandHandler<PlainTestCommand, Result>>();
        var cacheService = new Mock<ICacheService>();
        inner.Setup(x => x.HandleAsync(It.IsAny<PlainTestCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var sut = new CachingCommandDecorator<PlainTestCommand, Result>(
            inner.Object,
            cacheService.Object,
            NullLogger<CachingCommandDecorator<PlainTestCommand, Result>>.Instance);

        var act = () => sut.HandleAsync(new PlainTestCommand());

        await act.Should().ThrowAsync<InvalidOperationException>();
        cacheService.VerifyNoOtherCalls();
    }
}

// ── Test types (must be public for Moq DynamicProxy) ──
public sealed record PlainTestCommand;

public sealed record CacheInvalidatingTestCommand : ICacheInvalidating
{
    public string CachePrefix => "test-prefix:";
}

public sealed record OptedOutCacheInvalidatingTestCommand : ICacheInvalidating
{
    public string CachePrefix => string.Empty;
}

public sealed record EntityKeyedCacheInvalidatingTestCommand(int Id) : ICacheInvalidating<CachingTestEntity>;

public sealed class CachingTestEntity : AuditableAggregateRootEntity<int>;
