using System.Security.Claims;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Legal;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Components.Legal;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities.Interop;
using MMCA.Common.UI.Services.Legal;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Legal;

/// <summary>
/// <see cref="TermsAcceptanceGate"/> torn down while it waits: a person who leaves before the sign-in
/// state (or the answer to an accept) arrives must see no error, and the gate asks the API nothing
/// more, or only with a token that is already cancelled.
/// </summary>
public sealed class TermsAcceptanceGateLifetimeTests : BunitTestBase
{
    private const string AgreeSelector = "input[data-testid='terms-acceptance-gate-agree']";
    private const string AcceptSelector = "button[data-testid='terms-acceptance-gate-accept']";

    private readonly PendingAuthenticationStateProvider _signIn = new();
    private readonly RecordingLegalService _legal = new();
    private readonly Mock<ILogger<TermsAcceptanceGate>> _logger = new();

    public TermsAcceptanceGateLifetimeTests()
    {
        Services.AddSingleton<ILegalAcceptanceUIService>(_legal);
        Services.AddSingleton(new Mock<IAuthUIService>().Object);
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
        Services.AddSingleton<AuthenticationStateProvider>(_signIn);
        Services.AddSingleton(_logger.Object);
    }

    [Fact]
    public async Task LeftWhileTheFirstSignInStateIsAwaited_RaisesNothingAndAsksNothing()
    {
        var state = _signIn.Hold();
        Render<TermsAcceptanceGate>();
        _signIn.Reads.Should().Be(1, "the gate waits for the sign-in state");

        await DisposeComponentsAsync();
        await AnswerAsync(state);

        AssertStoppedQuietly(_legal.ReadTokens);
    }

    [Fact]
    public async Task LeftWhileAChangedSignInStateIsAwaited_RaisesNothingAndAsksNothing()
    {
        _signIn.Answer(new ClaimsPrincipal(new ClaimsIdentity()));
        Render<TermsAcceptanceGate>();
        var change = NewSource<AuthenticationState>();
        _signIn.Announce(change.Task);

        await DisposeComponentsAsync();
        await AnswerAsync(change);

        AssertStoppedQuietly(_legal.ReadTokens);
    }

    [Fact]
    public async Task LeftWhileAnAcceptIsUnderWay_CancelsItsToken()
    {
        var click = await AcceptAsync();
        var token = _legal.AcceptTokens.Should().ContainSingle().Subject;
        token.IsCancellationRequested.Should().BeFalse("the dialog is still on screen");

        await DisposeComponentsAsync();

        token.IsCancellationRequested.Should().BeTrue();
        _legal.AcceptAnswer.SetCanceled(token);
        await click;
        AssertStoppedQuietly(_legal.ReadTokens.Skip(1));
    }

    // The one way an accept reaches a token after the gate is gone: the version moved on, so the
    // gate reads the sign-in state again, and the person leaves during that read.
    [Fact]
    public async Task LeftWhileARefusedAcceptReadsTheSignInStateAgain_RaisesNothingAndAsksNothing()
    {
        var click = await AcceptAsync();
        var state = _signIn.Hold();
        _legal.AcceptAnswer.SetResult(Result.Failure<LegalAcceptanceDTO>(
            Error.Conflict(LegalAcceptanceErrorCodes.VersionNotCurrent, "The terms changed.")));
        await EventuallyAsync(() => _signIn.Reads.Should().Be(2, "the refusal makes the gate read the sign-in state again"));

        await DisposeComponentsAsync();
        await AnswerAsync(state);
        var finished = () => click;

        await finished.Should().NotThrowAsync();
        AssertStoppedQuietly(_legal.ReadTokens.Skip(1));
    }

    /// <summary>Opens the dialog, ticks the box and presses Accept; the returned click ends when the accept does.</summary>
    private async Task<Task> AcceptAsync()
    {
        _signIn.Answer(TestPrincipal.AuthenticatedUser());
        var dialog = RenderMudProviders().Dialog;
        Render<TermsAcceptanceGate>();
        await dialog.WaitForAssertionAsync(() => dialog.FindAll(AgreeSelector).Should().ContainSingle());
        await dialog.Find(AgreeSelector).ChangeAsync(new ChangeEventArgs { Value = true });

        var click = dialog.Find(AcceptSelector).ClickAsync(new MouseEventArgs());
        await EventuallyAsync(() => _legal.AcceptTokens.Should().ContainSingle());
        return click;
    }

    /// <summary>Completes the held sign-in state and lets everything that waited for it run.</summary>
    private async Task AnswerAsync(TaskCompletionSource<AuthenticationState> state)
    {
        await Renderer.Dispatcher.InvokeAsync(() => state.SetResult(new AuthenticationState(TestPrincipal.AuthenticatedUser())));
        for (var turn = 0; turn < 10; turn++)
        {
            await Renderer.Dispatcher.InvokeAsync(() => { });
            await Task.Delay(10, Xunit.TestContext.Current.CancellationToken);
        }
    }

    private void AssertStoppedQuietly(IEnumerable<CancellationToken> readTokens)
    {
        Renderer.UnhandledException.IsCompleted.Should().BeFalse("leaving the page is not a failure of the gate");
        _logger.Invocations.Should().NotContain(i => i.Method.Name == nameof(ILogger.Log), "there is nothing to report");
        readTokens.Where(token => !token.IsCancellationRequested).Should().BeEmpty("a gate that is gone has nothing left to ask");
    }

    private static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Answers at once with a principal, or holds the answer until the test gives it.</summary>
    private sealed class PendingAuthenticationStateProvider : AuthenticationStateProvider
    {
        private Task<AuthenticationState> _state = Task.FromResult(new AuthenticationState(new ClaimsPrincipal()));

        public int Reads { get; private set; }

        public void Answer(ClaimsPrincipal principal) => _state = Task.FromResult(new AuthenticationState(principal));

        public TaskCompletionSource<AuthenticationState> Hold()
        {
            var source = NewSource<AuthenticationState>();
            _state = source.Task;
            return source;
        }

        public void Announce(Task<AuthenticationState> state) => NotifyAuthenticationStateChanged(state);

        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            Reads++;
            return _state;
        }
    }

    /// <summary>Keeps every token it is handed, and like the real service gives up on a cancelled one.</summary>
    private sealed class RecordingLegalService : ILegalAcceptanceUIService
    {
        public List<CancellationToken> ReadTokens { get; } = [];

        public List<CancellationToken> AcceptTokens { get; } = [];

        public TaskCompletionSource<Result<LegalAcceptanceDTO>> AcceptAnswer { get; } = NewSource<Result<LegalAcceptanceDTO>>();

        public Task<Result<LegalAcceptanceDTO>> GetAsync(CancellationToken cancellationToken = default)
        {
            ReadTokens.Add(cancellationToken);
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<Result<LegalAcceptanceDTO>>(cancellationToken)
                : Task.FromResult(Result.Success(LegalAcceptanceDTO.Evaluate("v2", "v1", DateTime.UtcNow)));
        }

        public Task<Result<LegalAcceptanceDTO>> AcceptAsync(string version, CancellationToken cancellationToken = default)
        {
            AcceptTokens.Add(cancellationToken);
            return AcceptAnswer.Task;
        }
    }
}
