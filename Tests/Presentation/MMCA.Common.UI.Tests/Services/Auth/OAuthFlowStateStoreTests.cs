using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Tests.Infrastructure;

namespace MMCA.Common.UI.Tests.Services.Auth;

/// <summary>
/// Covers <see cref="OAuthFlowStateStore"/> (SEC-Common-85): the binding that stops a completion
/// code minted by someone else's provider round trip from being exchanged just because the URL was
/// deep-linked into this app. The attacker case is the one that matters: a completion arriving with
/// no attempt started here must be dropped, not redeemed.
/// </summary>
public sealed class OAuthFlowStateStoreTests
{
    private readonly FakeLocalCacheStore _store = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task TryCompleteAsync_WithNoAttemptStartedOnThisClient_Refuses()
    {
        var sut = new OAuthFlowStateStore(_store, _time);

        var allowed = await sut.TryCompleteAsync("someone-elses-state", TestContext.Current.CancellationToken);

        allowed.Should().BeFalse(
            "a code that arrives without a flow this client started is the forced-sign-in attack");
    }

    [Fact]
    public async Task TryCompleteAsync_WithTheValueThisClientMinted_Allows()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var state = await sut.BeginAsync(TestContext.Current.CancellationToken);

        var allowed = await sut.TryCompleteAsync(state, TestContext.Current.CancellationToken);

        state.Should().NotBeNullOrWhiteSpace();
        allowed.Should().BeTrue("the ordinary sign-in must keep working");
    }

    [Fact]
    public async Task TryCompleteAsync_WithADifferentValue_Refuses()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        await sut.BeginAsync(TestContext.Current.CancellationToken);

        var allowed = await sut.TryCompleteAsync("not-the-value-we-minted", TestContext.Current.CancellationToken);

        allowed.Should().BeFalse();
    }

    [Fact]
    public async Task TryCompleteAsync_WithAPendingAttemptButNoReturnedState_Refuses()
    {
        // M127: omitting the parameter must not bypass the binding.
        var sut = new OAuthFlowStateStore(_store, _time);

        await sut.BeginAsync(TestContext.Current.CancellationToken);
        var allowedWithNull = await sut.TryCompleteAsync(null, TestContext.Current.CancellationToken);

        await sut.BeginAsync(TestContext.Current.CancellationToken);
        var allowedWithEmpty = await sut.TryCompleteAsync(string.Empty, TestContext.Current.CancellationToken);

        allowedWithNull.Should().BeFalse("every legitimate flow round-trips the state");
        allowedWithEmpty.Should().BeFalse("an empty value carries no binding either");
    }

    [Fact]
    public async Task TryCompleteAsync_ConsumesTheAttempt_SoAValueIsGoodOnlyOnce()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var state = await sut.BeginAsync(TestContext.Current.CancellationToken);

        (await sut.TryCompleteAsync(state, TestContext.Current.CancellationToken)).Should().BeTrue();
        (await sut.TryCompleteAsync(state, TestContext.Current.CancellationToken)).Should().BeFalse(
            "a replayed completion must not find a live attempt waiting for it");
    }

    // UI-205: one pending slot let a second tab overwrite the first, and let any completion with a
    // wrong or missing state consume the legitimate attempt. Both are pinned here.
    [Fact]
    public async Task TryCompleteAsync_WithTwoAttemptsStarted_CompletesEachOnce()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var first = await sut.BeginAsync(TestContext.Current.CancellationToken);
        var second = await sut.BeginAsync(TestContext.Current.CancellationToken);

        (await sut.TryCompleteAsync(first, TestContext.Current.CancellationToken)).Should().BeTrue("the first tab's callback still belongs to this client");
        (await sut.TryCompleteAsync(second, TestContext.Current.CancellationToken)).Should().BeTrue();
        (await sut.TryCompleteAsync(first, TestContext.Current.CancellationToken)).Should().BeFalse("each value is good once");
        _store.Keys.Should().NotContain(OAuthFlowStateStore.StorageKey, "the key goes once no attempt is left");
    }

    [Theory]
    [InlineData("a-stale-or-forged-state")]
    [InlineData(null)]
    [InlineData("")]
    public async Task TryCompleteAsync_WithAStrayCompletion_RefusesWithoutConsumingThePendingAttempt(string? strayState)
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var state = await sut.BeginAsync(TestContext.Current.CancellationToken);

        (await sut.TryCompleteAsync(strayState, TestContext.Current.CancellationToken)).Should().BeFalse();

        (await sut.TryCompleteAsync(state, TestContext.Current.CancellationToken)).Should().BeTrue(
            "a stray completion must not burn the attempt the real callback is about to complete");
    }

    [Fact]
    public async Task BeginAsync_PastTheCap_DropsTheOldestAttempt()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var states = new List<string?>();
        for (var i = 0; i < 6; i++)
        {
            states.Add(await sut.BeginAsync(TestContext.Current.CancellationToken));
        }

        (await sut.TryCompleteAsync(states[0], TestContext.Current.CancellationToken)).Should().BeFalse("the list is bounded");
        (await sut.TryCompleteAsync(states[1], TestContext.Current.CancellationToken)).Should().BeTrue();
        (await sut.TryCompleteAsync(states[5], TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task TryCompleteAsync_AfterTheAttemptExpires_Refuses()
    {
        var sut = new OAuthFlowStateStore(_store, _time);
        var state = await sut.BeginAsync(TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(11));

        var allowed = await sut.TryCompleteAsync(state, TestContext.Current.CancellationToken);

        allowed.Should().BeFalse("an abandoned attempt must not stay redeemable indefinitely");
    }

    [Fact]
    public async Task BeginAsync_MintsADifferentValueEveryTime()
    {
        var sut = new OAuthFlowStateStore(_store, _time);

        var first = await sut.BeginAsync(TestContext.Current.CancellationToken);
        var second = await sut.BeginAsync(TestContext.Current.CancellationToken);

        second.Should().NotBe(first, "a predictable value would be forgeable by the attacker");
    }

    [Fact]
    public async Task OnAHostWithNoDurableStorage_TheCompletionIsRefused()
    {
        var sut = new OAuthFlowStateStore(new FakeLocalCacheStore { IsAvailable = false }, _time);

        sut.IsEnforced.Should().BeFalse();
        (await sut.BeginAsync(TestContext.Current.CancellationToken)).Should().BeNull();
        (await sut.TryCompleteAsync(null, TestContext.Current.CancellationToken)).Should().BeFalse(
            "nothing durable can be written across the redirect there, so no completion can be bound to this client");
    }

    // M188: a store that reports itself available but drops the write (quota, blocked site data,
    // private mode) must be caught BEFORE the redirect, not one redirect too late at completion.
    [Fact]
    public async Task BeginAsync_WhenTheStoreDropsTheWrite_ThrowsInsteadOfArmingAnUnpersistedAttempt()
    {
        var sut = new OAuthFlowStateStore(new FakeLocalCacheStore { DropWrites = true }, _time);

        Func<Task> act = () => sut.BeginAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // B7: a host that registered no device store (AddUIShared alone, neither the browser nor the
    // native capability set) refuses every completion: one started on this client, one carrying
    // any value, and one carrying none.
    [Fact]
    public async Task WithNoDeviceStoreRegistered_EveryCompletionIsRefused()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUIShared(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<OAuthFlowStateStore>();

        var started = await sut.BeginAsync(TestContext.Current.CancellationToken);
        var withStarted = await sut.TryCompleteAsync(started, TestContext.Current.CancellationToken);
        var withAnyValue = await sut.TryCompleteAsync("any-returned-state", TestContext.Current.CancellationToken);
        var withNone = await sut.TryCompleteAsync(null, TestContext.Current.CancellationToken);

        withStarted.Should().BeFalse("nothing durable binds the completion to this client");
        withAnyValue.Should().BeFalse();
        withNone.Should().BeFalse();
    }
}
