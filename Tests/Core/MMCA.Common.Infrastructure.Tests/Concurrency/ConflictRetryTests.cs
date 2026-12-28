using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;
using MMCA.Common.Shared.Abstractions;
using Moq;
using static MMCA.Common.Infrastructure.Tests.Concurrency.ConflictRetryDoubles;

namespace MMCA.Common.Infrastructure.Tests.Concurrency;

/// <summary>
/// When a unit of work runs again and when it does not: only after a save conflict, only while
/// attempts are left, never after an answer, and never once the caller gave up.
/// </summary>
public sealed class ConflictRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Options_HaveTheDocumentedDefaults()
    {
        var options = new ConflictRetryOptions();

        ConflictRetryOptions.DefaultMaxAttempts.Should().Be(3);
        options.MaxAttempts.Should().Be(ConflictRetryOptions.DefaultMaxAttempts);
        options.RetryUniqueViolations.Should().BeFalse();
        options.CallerScope.Should().BeNull();
        options.OnRetry.Should().BeNull();
    }

    [Fact]
    public void AddInfrastructure_RegistersItOnce_AsASingleton()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddInfrastructure(configuration);
        services.AddInfrastructure(configuration);

        services.Where(descriptor => descriptor.ServiceType == typeof(IConflictRetry))
            .Should().ContainSingle().Which.Lifetime.Should().Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddInfrastructure_KeepsTheAppsOwnRegistration()
    {
        var own = Mock.Of<IConflictRetry>();
        var services = new ServiceCollection();
        services.AddSingleton(own);

        services.AddInfrastructure(new ConfigurationBuilder().Build());

        services.Where(descriptor => descriptor.ServiceType == typeof(IConflictRetry))
            .Should().ContainSingle().Which.ImplementationInstance.Should().BeSameAs(own);
    }

    [Fact]
    public async Task WithNoConflict_TheUnitRunsOnce_AndItsValueComesBack()
    {
        await using var host = await StartHostAsync();
        var attempts = 0;
        var retries = 0;

        var value = await RetryOf(host).RunAsync(
            (_, _) => Task.FromResult(++attempts * 10),
            new ConflictRetryOptions { OnRetry = (_, _) => retries++ },
            Ct);

        value.Should().Be(10);
        attempts.Should().Be(1);
        retries.Should().Be(0);
    }

    [Fact]
    public async Task AfterAConcurrencyConflict_TheUnitRunsAgain_WithNoOptionsToo()
    {
        await using var host = await StartHostAsync();
        var attempts = 0;

        var value = await RetryOf(host).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<string>(ConcurrencyConflict()) : Task.FromResult("saved"),
            cancellationToken: Ct);

        value.Should().Be("saved");
        attempts.Should().Be(2);
    }

    // The detector decides, so a host on another engine or a wrapped conflict is covered.
    [Fact]
    public async Task WhatIsAConflict_IsTheRegisteredDetectorsAnswer()
    {
        var ownConflict = new InvalidOperationException("The row moved.");
        var detector = new Mock<IConcurrencyConflictDetector>();
        detector.Setup(d => d.IsConcurrencyConflict(ownConflict)).Returns(true);
        await using var host = await HandlerScopeHost.StartAsync(
            configure: (services, _) => services.AddSingleton(detector.Object));
        var attempts = 0;

        await RetryOf(host).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<int>(ownConflict) : Task.FromResult(1),
            cancellationToken: Ct);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task AfterAUniqueViolation_TheUnitRunsAgain_OnlyWhenAsked()
    {
        await using var host = await StartHostAsync();
        var violation = UniqueViolation();
        var attempts = 0;
        Task<int> Attempt(IServiceProvider services, CancellationToken cancellationToken) =>
            ++attempts == 1 ? Task.FromException<int>(violation) : Task.FromResult(attempts);

        var notAsked = () => RetryOf(host).RunAsync(Attempt, new ConflictRetryOptions(), Ct);

        (await notAsked.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(violation);
        attempts.Should().Be(1);

        attempts = 0;
        (await RetryOf(host).RunAsync(Attempt, new ConflictRetryOptions { RetryUniqueViolations = true }, Ct)).Should().Be(2);
    }

    [Fact]
    public async Task WithUniqueViolationsAsked_AConcurrencyConflictStillRunsAgain()
    {
        await using var host = await StartHostAsync();
        var attempts = 0;

        await RetryOf(host).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<int>(ConcurrencyConflict()) : Task.FromResult(1),
            new ConflictRetryOptions { RetryUniqueViolations = true },
            Ct);

        attempts.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnyOtherException_ComesOutAtOnce(bool retryUniqueViolations)
    {
        await using var host = await StartHostAsync();
        var failure = new InvalidOperationException("Not a conflict.");
        var attempts = 0;
        var retries = 0;

        var act = () => RetryOf(host).RunAsync(
            (_, _) =>
            {
                attempts++;
                return Task.FromException<int>(failure);
            },
            new ConflictRetryOptions { RetryUniqueViolations = retryUniqueViolations, OnRetry = (_, _) => retries++ },
            Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        attempts.Should().Be(1);
        retries.Should().Be(0);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 5)]
    public async Task WhenEveryAttemptLoses_TheLastExceptionComesOutAsItIs(int? maxAttempts, int expectedAttempts)
    {
        await using var host = await StartHostAsync();
        List<Exception> thrown = [];
        List<(int Attempt, Exception Exception)> retries = [];
        var options = new ConflictRetryOptions { OnRetry = (attempt, exception) => retries.Add((attempt, exception)) };
        if (maxAttempts is { } limit)
        {
            options = options with { MaxAttempts = limit };
        }

        var act = () => RetryOf(host).RunAsync(
            (_, _) =>
            {
                thrown.Add(ConcurrencyConflict());
                return Task.FromException<int>(thrown[^1]);
            },
            options,
            Ct);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(thrown[^1]);
        thrown.Should().HaveCount(expectedAttempts);
        retries.Should().Equal(
            thrown.Take(expectedAttempts - 1).Select((exception, index) => (index + 1, exception)),
            "each lost attempt that is followed by another one is told, with its own number and exception");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task FewerThanOneAttempt_IsRefused(int maxAttempts)
    {
        await using var host = await StartHostAsync();
        var attempts = 0;

        var act = () => RetryOf(host).RunAsync(
            (_, _) => Task.FromResult(++attempts),
            new ConflictRetryOptions { MaxAttempts = maxAttempts },
            Ct);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        attempts.Should().Be(0);
    }

    [Fact]
    public async Task AFailedResult_IsTheAnswer_AndIsNotRunAgain()
    {
        await using var host = await StartHostAsync();
        var failure = Result.Failure<int>(Error.Conflict("Order.Changed", "Someone else changed this order."));
        var attempts = 0;

        var result = await RetryOf(host).RunAsync(
            (_, _) =>
            {
                attempts++;
                return Task.FromResult(failure);
            },
            new ConflictRetryOptions { RetryUniqueViolations = true },
            Ct);

        result.Should().BeSameAs(failure);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task ACancelledCaller_GetsNoFurtherAttempt()
    {
        await using var host = await StartHostAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var attempts = 0;
        var attemptSawIt = false;

        var act = () => RetryOf(host).RunAsync<int>(
            async (_, cancellationToken) =>
            {
                attempts++;
                await cancellation.CancelAsync();
                attemptSawIt = cancellationToken.IsCancellationRequested;
                throw ConcurrencyConflict();
            },
            cancellationToken: cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
        attemptSawIt.Should().BeTrue("the attempt gets the caller's token");
    }

    // The caller gives up during the attempt, or while it is told about the lost one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledRun_StillReportsTheLostAttempt(bool cancelledInOnRetry)
    {
        await using var host = await StartHostAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var conflict = ConcurrencyConflict();
        var attempts = 0;
        List<(int Attempt, Exception Exception)> retries = [];

        var act = () => RetryOf(host).RunAsync<int>(
            async (_, _) =>
            {
                attempts++;
                if (!cancelledInOnRetry)
                {
                    await cancellation.CancelAsync();
                }

                throw conflict;
            },
            new ConflictRetryOptions
            {
                OnRetry = (attempt, exception) =>
                {
                    retries.Add((attempt, exception));
                    cancellation.Cancel();
                },
            },
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
        retries.Should().Equal((1, conflict));
    }

    [Fact]
    public async Task EveryAttempt_RunsInAFreshScope_DisposedBeforeTheNextOneStarts()
    {
        await using var host = await StartHostAsync();
        var trace = host.Services.GetRequiredService<RetryTrace>();
        List<IServiceProvider> scopes = [];

        await RetryOf(host).RunAsync(
            (services, _) =>
            {
                scopes.Add(services);
                var number = services.GetRequiredService<ScopeProbe>().Number;
                trace.Add(string.Create(CultureInfo.InvariantCulture, $"attempt {number}"));
                return number < 3 ? Task.FromException<int>(ConcurrencyConflict()) : Task.FromResult(number);
            },
            new ConflictRetryOptions { OnRetry = (attempt, _) => trace.Add(string.Create(CultureInfo.InvariantCulture, $"retry after {attempt}")) },
            Ct);

        scopes.Should().OnlyHaveUniqueItems();
        trace.Entries.Should().Equal(
            "attempt 1", "scope 1 disposed", "retry after 1", "attempt 2", "scope 2 disposed", "retry after 2", "attempt 3", "scope 3 disposed");
    }

    [Fact]
    public async Task WithTheCallersScope_TheFirstAttemptRunsInIt_AndTheOthersInFreshOnes()
    {
        await using var host = await StartHostAsync();
        var trace = host.Services.GetRequiredService<RetryTrace>();
        await using var caller = host.NewScope(tenantId: null);
        var callersProbe = caller.ServiceProvider.GetRequiredService<ScopeProbe>();
        List<IServiceProvider> scopes = [];

        await RetryOf(host).RunAsync(
            (services, _) =>
            {
                scopes.Add(services);
                trace.Add(string.Create(CultureInfo.InvariantCulture, $"attempt in scope {services.GetRequiredService<ScopeProbe>().Number}"));
                return scopes.Count < 3 ? Task.FromException<int>(ConcurrencyConflict()) : Task.FromResult(1);
            },
            new ConflictRetryOptions { CallerScope = caller.ServiceProvider },
            Ct);

        scopes[0].Should().BeSameAs(caller.ServiceProvider);
        scopes.Should().HaveCount(3).And.OnlyHaveUniqueItems();
        callersProbe.Number.Should().Be(1);
        trace.Entries.Should().Equal(
            ["attempt in scope 1", "attempt in scope 2", "scope 2 disposed", "attempt in scope 3", "scope 3 disposed"],
            "the caller's scope is the caller's to dispose");
    }
}
