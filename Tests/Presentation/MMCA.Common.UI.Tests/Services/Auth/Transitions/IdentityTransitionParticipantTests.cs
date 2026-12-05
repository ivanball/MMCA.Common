#pragma warning disable VSTHRD002 // Synchronous wait in event handler: completed task in tests

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Transitions;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Auth.Transitions;

/// <summary>
/// The identity-transition extension point (T1): <see cref="JwtAuthenticationStateProvider"/> runs every
/// registered participant on the three definitive transitions (sign-in, sign-out, a session ended on the
/// server) and on nothing else, each isolated so one failure or hang cannot stop the others or the
/// transition, and the framework's own participant wipes the device-local document cache.
/// </summary>
public sealed class IdentityTransitionParticipantTests
{
    private readonly Mock<ITokenStorageService> _tokenStorage = new();

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // -- Which transitions run the participants --
    [Fact]
    public async Task SignOutAsync_RunsEveryParticipantWithSignedOut_BeforeAnnouncingAnonymous()
    {
        var order = new List<string>();
        var first = new RecordingParticipant("first", order);
        var second = new RecordingParticipant("second", order);
        var sut = new JwtAuthenticationStateProvider(_tokenStorage.Object, participants: [first, second]);
        sut.AuthenticationStateChanged += _ => order.Add("notified");

        await sut.SignOutAsync();

        order.Should().Equal("first:SignedOut", "second:SignedOut", "notified");
    }

    [Fact]
    public async Task SignInAsync_RunsEveryParticipantWithSignedIn_BeforeAnnouncingTheNewAccount()
    {
        var order = new List<string>();
        var sut = new JwtAuthenticationStateProvider(
            _tokenStorage.Object, participants: [new RecordingParticipant("only", order)]);
        sut.AuthenticationStateChanged += _ => order.Add("notified");

        await sut.SignInAsync(Jwt());

        order.Should().Equal("only:SignedIn", "notified");
    }

    [Fact]
    public async Task WhenTheStorageReportsTheSessionEnded_RunsEveryParticipantWithSessionEnded()
    {
        var storage = new SessionEndingStorage();
        var participant = new SignalingParticipant();
        _ = new JwtAuthenticationStateProvider(storage, participants: [participant]);

        storage.EndSession();

        (await participant.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Should().Be(IdentityTransition.SessionEnded);
    }

    [Fact]
    public async Task WhenTheSessionEndsOnABackgroundThread_TheParticipantsStillRun()
    {
        // MAUI raises SessionEnded from a hydrate continuation off the renderer's thread.
        var storage = new SessionEndingStorage();
        var participant = new SignalingParticipant();
        var sut = new JwtAuthenticationStateProvider(storage, participants: [participant]);
        Task<AuthenticationState>? notified = null;
        sut.AuthenticationStateChanged += task => notified = task;

        await Task.Run(storage.EndSession, Ct);

        (await participant.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Should().Be(IdentityTransition.SessionEnded);
        notified.Should().NotBeNull();
        (await notified!).User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task AnObservedAnonymousState_RunsNoParticipant()
    {
        // An expired token (what an offline device holds once its 15-minute access token lapses)
        // reads as anonymous; that is not a transition, so offline data must survive it.
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(Jwt(DateTime.UtcNow.AddMinutes(-5)));
        var order = new List<string>();
        var sut = new JwtAuthenticationStateProvider(
            _tokenStorage.Object, participants: [new RecordingParticipant("only", order)]);

        var state = await sut.GetAuthenticationStateAsync();
        sut.NotifyUserLogout();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
        order.Should().BeEmpty();
    }

    // -- Isolation --
    [Fact]
    public async Task AThrowingParticipant_DoesNotStopTheOthersOrTheSignOut()
    {
        var order = new List<string>();
        var throwing = new Mock<IIdentityTransitionParticipant>();
        throwing.Setup(p => p.OnIdentityTransitionAsync(It.IsAny<IdentityTransition>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store gone"));
        var sync = new Mock<IIdentityTransitionParticipant>();
        sync.Setup(p => p.OnIdentityTransitionAsync(It.IsAny<IdentityTransition>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("threw before returning a task"));
        var sut = new JwtAuthenticationStateProvider(
            _tokenStorage.Object,
            participants: [throwing.Object, sync.Object, new RecordingParticipant("last", order)]);
        sut.AuthenticationStateChanged += _ => order.Add("notified");

        Func<Task> signOut = sut.SignOutAsync;

        await signOut.Should().NotThrowAsync();
        order.Should().Equal("last:SignedOut", "notified");
    }

    [Fact]
    public async Task AHungParticipant_IsAbandonedAtTheBound_AndTheOthersStillRun()
    {
        var order = new List<string>();
        var hung = new Mock<IIdentityTransitionParticipant>();
        hung.Setup(p => p.OnIdentityTransitionAsync(It.IsAny<IdentityTransition>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        var sut = new JwtAuthenticationStateProvider(
            _tokenStorage.Object, participants: [hung.Object, new RecordingParticipant("last", order)])
        {
            ParticipantTimeout = TimeSpan.FromMilliseconds(50),
        };

        await sut.SignOutAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        order.Should().Equal("last:SignedOut");
    }

    // -- The framework's own participant --
    [Fact]
    public async Task LocalCacheParticipant_ClearsTheStoreOnEveryTransition()
    {
        var store = new Mock<ILocalCacheStore>();
        var sut = new LocalCacheIdentityTransitionParticipant(store.Object);

        foreach (var transition in Enum.GetValues<IdentityTransition>())
        {
            await sut.OnIdentityTransitionAsync(transition, Ct);
        }

        store.Verify(s => s.ClearAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task LocalCacheParticipant_WhenTheStoreIsUnreachable_DoesNotThrow()
    {
        var store = new Mock<ILocalCacheStore>();
        store.Setup(s => s.ClearAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("JS interop unavailable"));
        var sut = new LocalCacheIdentityTransitionParticipant(store.Object);

        Func<Task> act = () => sut.OnIdentityTransitionAsync(IdentityTransition.SignedOut, Ct);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void AddUIShared_RegistersTheLocalCacheParticipant_OnceAcrossRepeatedCalls()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        services.AddUIShared(configuration);
        services.AddUIShared(configuration);

        services.Where(d => d.ServiceType == typeof(IIdentityTransitionParticipant))
            .Should().ContainSingle()
            .Which.ImplementationType.Should().Be<LocalCacheIdentityTransitionParticipant>();
    }

    private static string Jwt(DateTime? expires = null)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "test",
            audience: "test",
            claims: [new Claim("sub", "1")],
            expires: expires ?? DateTime.UtcNow.AddMinutes(15),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>Records "{name}:{transition}" in a shared order list.</summary>
    private sealed class RecordingParticipant(string name, List<string> order) : IIdentityTransitionParticipant
    {
        public Task OnIdentityTransitionAsync(IdentityTransition transition, CancellationToken cancellationToken)
        {
            order.Add($"{name}:{transition}");
            return Task.CompletedTask;
        }
    }

    /// <summary>Completes <see cref="Ran"/> with the transition it was run for.</summary>
    private sealed class SignalingParticipant : IIdentityTransitionParticipant
    {
        public TaskCompletionSource<IdentityTransition> Ran { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task OnIdentityTransitionAsync(IdentityTransition transition, CancellationToken cancellationToken)
        {
            Ran.TrySetResult(transition);
            return Task.CompletedTask;
        }
    }

    /// <summary>A storage whose session the test ends on demand.</summary>
    private sealed class SessionEndingStorage : ISessionAwareTokenStorage
    {
        public event EventHandler? SessionEnded;

        public void EndSession() => SessionEnded?.Invoke(this, EventArgs.Empty);

        public Task<string?> GetAccessTokenAsync() => Task.FromResult<string?>(null);

        public Task<string?> GetRefreshTokenAsync() => Task.FromResult<string?>(null);

        public Task SetTokensAsync(string accessToken, string refreshToken) => Task.CompletedTask;

        public Task ClearTokensAsync() => Task.CompletedTask;
    }
}
