using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Sessions;

/// <summary>
/// Security fix 2026-12-03 item A4: a detected refresh-token reuse adds exactly one measurement to
/// <c>mmca.auth.refresh_reuse</c> on the <c>MMCA.Common.Auth</c> meter, with no user id, address or IP in
/// its tags, and nothing else a rotation can end in (a normal rotation, a race inside the grace, a
/// signed-out or already-swept token) counts.
/// </summary>
public sealed class AuthSessionIssuerRefreshReuseMetricTests
{
    private const UserIdentifierType UserId = 4711;
    private const string PresentedToken = "presented-refresh";
    private const string ClientIp = "198.51.100.23";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Now = FixedNow.UtcDateTime;

    [Fact]
    public async Task RotatedTokenPresentedPastTheGrace_CountsOneReuse_WithNoIdentifyingTag()
    {
        var store = new InMemoryRefreshSessionStore();
        var presented = Seed(store, PresentedToken);
        presented.Revoke(Now.AddSeconds(-60), RefreshSession.ReasonRotated, RefreshSession.HashToken("successor"));
        Seed(store, "other-device");
        using var recorder = new AuthCounterRecorder("mmca.auth.refresh_reuse");

        Result<AuthenticationResponse> result = await RotateAsync(store);

        result.IsFailure.Should().BeTrue();
        var measurement = recorder.Measurements.Should().ContainSingle("one reuse event is one increment").Subject;
        measurement.Value.Should().Be(1);
        foreach (var tag in measurement.Tags)
        {
            (tag.Value ?? string.Empty).Should().NotContain(UserId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            (tag.Value ?? string.Empty).Should().NotContain(ClientIp);
        }
    }

    [Theory]
    [InlineData("live")]
    [InlineData("rotated-within-grace")]
    [InlineData("signed-out")]
    [InlineData("already-swept")]
    [InlineData("unknown-token")]
    public async Task EveryOtherRotationOutcome_CountsNothing(string state)
    {
        var store = new InMemoryRefreshSessionStore();
        var presented = Seed(store, state == "unknown-token" ? "something-else" : PresentedToken);
        switch (state)
        {
            case "rotated-within-grace":
                presented.Revoke(Now.AddSeconds(-2), RefreshSession.ReasonRotated, RefreshSession.HashToken("successor"));
                break;
            case "signed-out":
                presented.Revoke(Now.AddSeconds(-60), RefreshSession.ReasonSignedOut);
                break;
            case "already-swept":
                presented.Revoke(Now.AddSeconds(-60), RefreshSession.ReasonReuseDetected);
                break;
            default:
                break;
        }

        using var recorder = new AuthCounterRecorder("mmca.auth.refresh_reuse");

        await RotateAsync(store);

        recorder.Measurements.Should().BeEmpty("only a detected reuse is counted");
    }

    private static RefreshSession Seed(InMemoryRefreshSessionStore store, string token) =>
        store.SeedLive(UserId, token, Now.AddHours(-1), Now.AddDays(6));

    private static Task<Result<AuthenticationResponse>> RotateAsync(InMemoryRefreshSessionStore store)
    {
        var tokenService = new Mock<ITokenService>();
        tokenService.Setup(t => t.GenerateRefreshToken()).Returns("next-refresh");
        var sut = new AuthSessionIssuer(
            tokenService.Object,
            store,
            Options.Create(new RefreshSessionSettings()),
            new FakeTimeProvider(FixedNow));

        return sut.RotateAsync(UserId, PresentedToken, _ => "access", ClientIp, "agent", TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Listens to one instrument on the <c>MMCA.Common.Auth</c> meter and keeps only the measurements
    /// recorded in the async flow of the test that created it (the meter is process-wide).
    /// </summary>
    private sealed class AuthCounterRecorder : IDisposable
    {
        private static readonly AsyncLocal<AuthCounterRecorder?> Current = new();

        private readonly MeterListener _listener = new();
        private readonly List<(long Value, List<KeyValuePair<string, string?>> Tags)> _measurements = [];
        private readonly Lock _gate = new();

        public AuthCounterRecorder(string instrumentName)
        {
            Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MMCA.Common.Auth" && instrument.Name == instrumentName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (!ReferenceEquals(Current.Value, this))
                {
                    return;
                }

                var copied = new List<KeyValuePair<string, string?>>();
                foreach (var tag in tags)
                {
                    copied.Add(new KeyValuePair<string, string?>(tag.Key, tag.Value?.ToString()));
                }

                lock (_gate)
                {
                    _measurements.Add((value, copied));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, List<KeyValuePair<string, string?>> Tags)> Measurements
        {
            get
            {
                lock (_gate)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
