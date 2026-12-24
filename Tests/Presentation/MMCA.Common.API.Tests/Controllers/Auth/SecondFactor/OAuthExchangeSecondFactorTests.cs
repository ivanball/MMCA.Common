using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using MMCA.Common.API.Controllers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Tests.Controllers.Auth.SecondFactor;

/// <summary>
/// The exchange half of an external sign-in to an account with a second factor
/// (<see cref="OAuthControllerBase.ExchangeAsync"/>): the identity waits on the server under the single-use
/// code, for five minutes and five wrong second-factor codes, and is spent by the one right code.
/// </summary>
public sealed class OAuthExchangeSecondFactorTests : IDisposable
{
    private const string Right = ExternalSecondFactorHarness.RightCode;
    private const string Wrong = ExternalSecondFactorHarness.WrongCode;

    private readonly ExternalSecondFactorHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task WithoutACode_AnswersThatOneIsNeeded_AndNothingElse()
    {
        var code = await _harness.StartAsync();

        var answer = await _harness.ExchangeAsync(code);

        AssertRefused(answer, StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorRequired);
        answer.Body.Should()
            .NotContain(ExternalSecondFactorHarness.Email)
            .And.NotContain(ExternalSecondFactorHarness.ProviderKey)
            .And.NotContain("Ada")
            .And.NotContain("Lovelace")
            .And.NotContain("Google")
            .And.NotContain("token");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task WithoutACode_AsOftenAsYouLike_KeepsTheAttempt(string? noCode)
    {
        var code = await _harness.StartAsync();

        for (var i = 0; i < 8; i++)
        {
            AssertRefused(await _harness.ExchangeAsync(code, noCode), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorRequired);
        }

        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task TheRightCode_SignsInTheSameIdentityTheProviderVouchedFor()
    {
        var code = await _harness.StartAsync();
        await _harness.ExchangeAsync(code);

        AssertSignedIn(await _harness.ExchangeAsync(code, Right));

        _harness.CallsWithACode.Should().Equal(new ExternalLoginCall(
            "Google", ExternalSecondFactorHarness.ProviderKey, ExternalSecondFactorHarness.Email, "Ada", "Lovelace", EmailVerified: true, Right)
        {
            IpAddress = _harness.ClientAddress.ToString(),
            UserAgent = _harness.ClientUserAgent,
        });
    }

    [Fact]
    public async Task TheRightCode_SpendsTheAttempt()
    {
        var code = await _harness.StartAsync();
        AssertSignedIn(await _harness.ExchangeAsync(code, Right));

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
        AssertInvalidAttempt(await _harness.ExchangeAsync(code));

        _harness.CallsWithACode.Should().ContainSingle();
        _harness.Store.LiveEntries.Should().Be(0);
    }

    [Fact]
    public async Task AWrongCode_AnswersWhatPasswordSignInAnswers_AndKeepsTheAttempt()
    {
        var code = await _harness.StartAsync();

        AssertRefused(await _harness.ExchangeAsync(code, Wrong), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorInvalid);

        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task FourWrongCodes_StillLeaveTheFifthTry()
    {
        var code = await _harness.StartAsync();
        await PresentWrongCodesAsync(code, 4);

        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task FiveWrongCodes_EndTheAttempt_EvenForTheRightCode()
    {
        var code = await _harness.StartAsync();
        await PresentWrongCodesAsync(code, 5);

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));

        _harness.CallsWithACode.Should().HaveCount(5, "an ended attempt never reaches the account");
        _harness.Store.LiveEntries.Should().Be(0);
    }

    [Fact]
    public async Task ManyWrongCodesAtOnce_ReachTheAccountFiveTimesAtMost()
    {
        var code = await _harness.StartAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _harness.ExchangeAsync(code, Wrong))));

        answers.Should().OnlyContain(a => a.Result.IsFailure);
        _harness.CallsWithACode.Should().HaveCount(5);
    }

    [Fact]
    public async Task TheAttempt_LastsFiveMinutes()
    {
        var code = await _harness.StartAsync();
        _harness.Clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));

        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task AfterFiveMinutes_TheAttemptIsGone()
    {
        var code = await _harness.StartAsync();
        _harness.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
        _harness.CallsWithACode.Should().BeEmpty();
    }

    [Fact]
    public async Task NeitherAWrongCodeNorAMissingOne_MakesTheAttemptLastLonger()
    {
        var code = await _harness.StartAsync();
        _harness.Clock.Advance(TimeSpan.FromMinutes(4));
        AssertRefused(await _harness.ExchangeAsync(code, Wrong), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorInvalid);
        AssertRefused(await _harness.ExchangeAsync(code), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorRequired);
        _harness.Clock.Advance(TimeSpan.FromSeconds(61));

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task TwoCallsAtOnceWithTheRightCode_SignInOnce()
    {
        var code = await _harness.StartAsync();
        var firstIsSigningIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSigningIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _harness.Answer = async presented =>
        {
            firstIsSigningIn.TrySetResult();
            await finishSigningIn.Task;
            return _harness.DefaultAnswer(presented);
        };

        var first = _harness.ExchangeAsync(code, Right);
        await firstIsSigningIn.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        while (await _harness.Lock.Attempted.WaitAsync(0, TestContext.Current.CancellationToken))
        {
            // Drop the attempts made so far, so the next one counted is the second call's.
        }

        var second = _harness.ExchangeAsync(code, Right);
        (await _harness.Lock.Attempted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
            .Should().BeTrue("the second call waits for the first under the same lock");
        finishSigningIn.SetResult();

        AssertSignedIn(await first);
        AssertInvalidAttempt(await second);
        _harness.CallsWithACode.Should().ContainSingle();
    }

    [Fact]
    public async Task ALockedAccount_AnswersWhatPasswordSignInAnswers_AndKeepsTheAttempt()
    {
        var code = await _harness.StartAsync();
        _harness.Answer = _ => Task.FromResult(Result.Failure<AuthenticationResponse>(
            Error.TooManyRequests("Auth.TooManyAttempts", "Too many failed login attempts. Please try again later.")));

        // More refusals than the five wrong codes the attempt allows: a lockout is not a wrong code.
        for (var i = 0; i < 6; i++)
        {
            AssertRefused(await _harness.ExchangeAsync(code, Right), StatusCodes.Status429TooManyRequests, "Auth.TooManyAttempts");
        }

        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task AnAccountDeactivatedBetweenTheTwoCalls_IsRefused_AndTheAttemptEnds()
    {
        var code = await _harness.StartAsync();
        AssertRefused(await _harness.ExchangeAsync(code), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorRequired);
        _harness.Answer = _ => Task.FromResult(Result.Failure<AuthenticationResponse>(
            Error.Forbidden("Auth.AccountDeactivated", "This account is deactivated.")));

        var answer = await _harness.ExchangeAsync(code, Right);

        AssertRefused(answer, StatusCodes.Status403Forbidden, "Auth.AccountDeactivated");
        answer.Body.Should().NotContain("the-access-token");
        _harness.Store.LiveEntries.Should().Be(0, "only a missing code, a wrong code or a lockout leaves the attempt waiting");
        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task ASignInThatBreaks_LeavesTheAttempt_SoTheUserCanTryAgain()
    {
        var code = await _harness.StartAsync();
        _harness.Answer = _ => throw new TimeoutException("The database did not answer.");
        var exchange = () => _harness.ExchangeAsync(code, Right);
        await exchange.Should().ThrowAsync<TimeoutException>();

        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Theory]
    [InlineData(false, StatusCodes.Status500InternalServerError)]
    [InlineData(true, StatusCodes.Status503ServiceUnavailable)]
    public async Task AServerFault_KeepsTheAttempt_AndUsesUpNoTry(bool unavailable, int status)
    {
        var code = await _harness.StartAsync();
        await PresentWrongCodesAsync(code, 4);
        AnswerWithAServerFault(unavailable);
        for (var i = 0; i < 6; i++)
        {
            AssertRefused(await _harness.ExchangeAsync(code, Right), status, "Test.StoreDown");
        }

        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
        AssertSignedIn(await _harness.ExchangeAsync(code, Right));
    }

    [Theory]
    [InlineData(false, StatusCodes.Status500InternalServerError)]
    [InlineData(true, StatusCodes.Status503ServiceUnavailable)]
    public async Task AServerFault_DoesNotMakeTheAttemptLastLonger(bool unavailable, int status)
    {
        var code = await _harness.StartAsync();
        _harness.Clock.Advance(TimeSpan.FromMinutes(4));
        AnswerWithAServerFault(unavailable);
        AssertRefused(await _harness.ExchangeAsync(code, Right), status, "Test.StoreDown");
        _harness.Clock.Advance(TimeSpan.FromSeconds(61));

        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
    }

    // == A caller that wants more than its tries ==
    [Fact]
    public async Task AWrongCode_FromACallerThatHangsUp_StillUsesUpATry()
    {
        var code = await _harness.StartAsync();

        for (var i = 0; i < 5; i++)
        {
            await ExchangeAndHangUpAsync(code, Wrong);
        }

        _harness.CallsWithACode.Should().HaveCount(5);
        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
    }

    [Fact]
    public async Task TheRightCode_FromACallerThatHangsUp_StillSpendsTheAttempt()
    {
        var code = await _harness.StartAsync();

        await ExchangeAndHangUpAsync(code, Right);

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
        _harness.CallsWithACode.Should().ContainSingle();
    }

    [Fact]
    public async Task ACodeSentForASignInThatNeedsNone_IsIgnored_AndTheTokensAreHandedOutOnce()
    {
        _harness.Answer = _ => Task.FromResult(Result.Success(_harness.TokenPair));
        var code = await _harness.StartAsync();

        AssertSignedIn(await _harness.ExchangeAsync(code, Wrong));

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right));
        _harness.CallsWithACode.Should().BeEmpty("the account signed in at the completion, so no code reaches it");
    }

    // == The proof key ==
    [Fact]
    public async Task AProofKeyFlow_WithItsVerifierOnBothCalls_SignsIn()
    {
        var code = await StartNativeAsync();

        AssertRefused(
            await _harness.ExchangeAsync(code, codeVerifier: ExternalSecondFactorHarness.Verifier),
            StatusCodes.Status401Unauthorized,
            AuthErrorCodes.TwoFactorRequired);
        AssertSignedIn(await _harness.ExchangeAsync(code, Right, ExternalSecondFactorHarness.Verifier));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData(ExternalSecondFactorHarness.OtherVerifier)]
    public async Task AProofKeyFlow_WithoutItsVerifier_IsAnInvalidCode_AndUsesUpNoTry(string? verifier)
    {
        var code = await StartNativeAsync();

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, codeVerifier: verifier));
        for (var i = 0; i < 6; i++)
        {
            AssertInvalidAttempt(await _harness.ExchangeAsync(code, Wrong, verifier));
            AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right, verifier));
        }

        _harness.CallsWithACode.Should().BeEmpty("a call that cannot prove the flow never reaches the account");
        AssertSignedIn(await _harness.ExchangeAsync(code, Right, ExternalSecondFactorHarness.Verifier));
    }

    [Fact]
    public async Task AFlowWithoutAProofKey_WithAVerifier_IsAnInvalidCode()
    {
        var code = await _harness.StartAsync();

        AssertInvalidAttempt(await _harness.ExchangeAsync(code, Right, ExternalSecondFactorHarness.Verifier));

        _harness.CallsWithACode.Should().BeEmpty();
    }

    // == Controls: what a sign-in without a second factor does today ==
    [Fact]
    public async Task Control_AnUnknownCode_IsAnInvalidCode_WhateverSecondFactorCodeComesWithIt()
    {
        AssertInvalidAttempt(await _harness.ExchangeAsync("UNKNOWN"));
        AssertInvalidAttempt(await _harness.ExchangeAsync("UNKNOWN", Right));

        _harness.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(119, true)]
    [InlineData(121, false)]
    public async Task Control_ASignInWithoutASecondFactor_StillWaitsTwoMinutes(int seconds, bool redeemed)
    {
        _harness.Answer = _ => Task.FromResult(Result.Success(_harness.TokenPair));
        var code = await _harness.StartAsync();
        _harness.Clock.Advance(TimeSpan.FromSeconds(seconds));

        var answer = await _harness.ExchangeAsync(code);

        answer.Result.IsSuccess.Should().Be(redeemed);
    }

    private void AnswerWithAServerFault(bool unavailable) =>
        _harness.Answer = _ => Task.FromResult(Result.Failure<AuthenticationResponse>(unavailable
            ? Error.Unavailable("Test.StoreDown", "The store is down.")
            : Error.Unexpected("Test.StoreDown", "The store is down.")));

    // The caller goes away once the account has answered. Whether the call still produces an answer that
    // nobody reads is not the point; what it leaves on the server is.
    private async Task ExchangeAndHangUpAsync(string code, string twoFactorCode)
    {
        using var request = new CancellationTokenSource();
        _harness.Answer = async presented =>
        {
            await request.CancelAsync();
            return _harness.DefaultAnswer(presented);
        };
        try
        {
            await _harness.ExchangeAsync(code, twoFactorCode, requestAborted: request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // An abandoned request may end this way.
        }

        _harness.Answer = presented => Task.FromResult(_harness.DefaultAnswer(presented));
    }

    private Task<string> StartNativeAsync() =>
        _harness.StartAsync(ExternalSecondFactorHarness.NativeReturnUrl, ExternalSecondFactorHarness.Challenge);

    private async Task PresentWrongCodesAsync(string code, int count)
    {
        for (var i = 0; i < count; i++)
        {
            AssertRefused(await _harness.ExchangeAsync(code, Wrong), StatusCodes.Status401Unauthorized, AuthErrorCodes.TwoFactorInvalid);
        }
    }

    private void AssertSignedIn(ExchangeAnswer answer)
    {
        answer.Status.Should().Be(StatusCodes.Status200OK);
        answer.Result.Value.Should().Be(_harness.TokenPair);
    }

    private static void AssertRefused(ExchangeAnswer answer, int status, string errorCode)
    {
        answer.Status.Should().Be(status);
        answer.Result.IsFailure.Should().BeTrue();
        answer.Result.Errors.Should().ContainSingle().Which.Code.Should().Be(errorCode);
    }

    private static void AssertInvalidAttempt(ExchangeAnswer answer)
    {
        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Body.Should().Contain("Invalid sign-in code");
    }
}
