using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// The published origin lives exactly as long as the dispatch: a scope opened afterwards on the same
/// flow inherits nothing, an enclosing hop's origin is back in place, the saving scope is untouched,
/// and two requests dispatching at the same time do not see each other's tenant.
/// </summary>
public sealed class HandlerScopeLifetimeTests
{
    public enum Outcome
    {
        Succeeds,
        Throws,
        Cancels,
    }

    public static TheoryData<bool, bool, Outcome> Dispatches { get; } = new MatrixTheoryData<bool, bool, Outcome>(
        [false, true],
        [false, true],
        [Outcome.Succeeds, Outcome.Throws, Outcome.Cancels]);

    [Theory]
    [MemberData(nameof(Dispatches))]
    public async Task Control_AfterADispatch_ANewScopeInheritsNothing(bool outbox, bool throughTheBus, Outcome outcome)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var request = host.NewScope("acme", "corr-1");

        await DispatchAsync(host, request, throughTheBus, outcome);

        host.Work.Seen.Should().ContainSingle();
        AmbientOrigin.Current.Should().BeNull();
        await using var later = host.NewScope(tenantId: null);
        var view = HandlerWork.Read("later", later.ServiceProvider);
        view.TenantId.Should().BeNull();
        view.CorrelationId.Should().NotBe("corr-1");
    }

    [Theory]
    [MemberData(nameof(Dispatches))]
    public async Task Control_AfterADispatchInsideAHop_TheHopsOriginIsBack(bool outbox, bool throughTheBus, Outcome outcome)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        var hopOrigin = AmbientOrigin.Current;
        await using var saver = host.NewScope(tenantId: null);

        await DispatchAsync(host, saver, throughTheBus, outcome);

        host.Work.Seen.Should().ContainSingle();
        AmbientOrigin.Current.Should().BeSameAs(hopOrigin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_ADispatch_LeavesTheSavingScopeAsItWas(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthClaimTypes.Subject, "5")], "Test"));
        host.SetHttpUser(user);
        await using var request = host.NewScope("acme", "corr-1");
        var expected = new HandlerScopeView("saver", "acme", IsAllTenants: false, "corr-1", UserId: 5, user);
        HandlerScopeView? during = null;
        host.Work.Then = (_, _, _) =>
        {
            during = HandlerWork.Read("saver", request.ServiceProvider);
            return Task.CompletedTask;
        };

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, TestContext.Current.CancellationToken, "one");

        during.Should().Be(expected);
        HandlerWork.Read("saver", request.ServiceProvider).Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoRequestsDispatchingAtTheSameTime_EachHandlerScopeHasItsOwnTenant(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        var tenantAfterBothStarted = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        using var bothInTheirHandler = new CountdownEvent(2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Work.Then = async (step, _, ct) =>
        {
            if (bothInTheirHandler.Signal())
            {
                release.SetResult();
            }

            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

            // A second scope, opened while the other request's dispatch is running too.
            await using var second = host.Services.CreateAsyncScope();
            tenantAfterBothStarted[step] = second.ServiceProvider.GetRequiredService<ITenantContext>().TenantId;
        };

        await Task.WhenAll(RequestAsync("acme"), RequestAsync("globex"));

        host.Work.Seen.Should().HaveCount(2).And.OnlyContain(s => s.TenantId == s.Step && s.CorrelationId == "corr-" + s.Step);
        tenantAfterBothStarted.Should().BeEquivalentTo(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["acme"] = "acme",
            ["globex"] = "globex",
        });

        async Task RequestAsync(string tenantId)
        {
            await Task.Yield();
            await using var request = host.NewScope(tenantId, "corr-" + tenantId);
            await HandlerScopeHost.RaiseAsync(request.ServiceProvider, TestContext.Current.CancellationToken, tenantId);
        }
    }

    /// <summary>One dispatch, by a save or by the bus, whose handler ends in <paramref name="outcome"/>.</summary>
    private static async Task DispatchAsync(HandlerScopeHost host, AsyncServiceScope scope, bool throughTheBus, Outcome outcome)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        host.Work.Then = async (_, _, ct) =>
        {
            if (outcome == Outcome.Throws)
            {
                throw new InvalidOperationException("handler failed");
            }

            if (outcome == Outcome.Cancels)
            {
                await cancellation.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }
        };

        if (throughTheBus)
        {
            await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new TicketPublished("one"), cancellation.Token);
        }
        else
        {
            await HandlerScopeHost.RaiseAsync(scope.ServiceProvider, cancellation.Token, "one");
        }
    }
}
