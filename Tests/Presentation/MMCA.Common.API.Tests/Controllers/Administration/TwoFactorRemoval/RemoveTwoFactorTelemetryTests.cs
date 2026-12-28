using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Administration.TwoFactorRemoval;

/// <summary>
/// What a completed removal leaves behind at the controller: one <c>two_factor_remove</c> on
/// <c>mmca.auth.admin_action</c> and one Information line naming both accounts, never the identity
/// check. A refusal, and an app without the service, leave neither.
/// </summary>
public sealed class RemoveTwoFactorTelemetryTests : IDisposable
{
    private const UserIdentifierType TargetUserId = 4207;
    private const UserIdentifierType ActorUserId = 7151;
    private const string Check = "Passport shown on a video call";

    private readonly RecordingRemovalService _removal = new();
    private readonly InformationLines _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _logs.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACompletedRemoval_CountsOnce_WithOnlyItsActionTag(bool notified)
    {
        _removal.Answer = Result.Success(new TwoFactorRemovalResponse(notified));
        using var recorder = new AdminActionRecorder();

        await RemoveAsync(_removal);

        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Value.Should().Be(1);
        measurement.Tags.Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<string, string?>("action", "two_factor_remove"));
    }

    [Fact]
    public async Task ACompletedRemoval_WritesOneInformationLine_WithBothIdsAndWithoutTheCheck()
    {
        await RemoveAsync(_removal);

        _logs.Messages.Should().ContainSingle()
            .Which.Should().Contain("4207").And.Contain("7151").And.NotContain(Check);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalAndAMissingService_CountNothing_AndWriteNoInformationLine(bool registered)
    {
        _removal.Answer = Result.Failure<TwoFactorRemovalResponse>(
            Error.Conflict("Authentication.TwoFactorNotEnrolled", "Two-factor authentication is not on.", "userId"));
        using var recorder = new AdminActionRecorder();

        await RemoveAsync(registered ? _removal : null);

        recorder.Measurements.Should().BeEmpty();
        _logs.Messages.Should().BeEmpty();
    }

    // -- Helpers --
    private async Task RemoveAsync(ITwoFactorRemovalService? removal)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(_logs));
        var sut = new TestUsersAdminController(Mock.Of<IUserAdministrationService<TestUserDto>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(AuthClaimTypes.Subject, ActorUserId.ToString(CultureInfo.InvariantCulture))], "Bearer")),
                    RequestServices = services.BuildServiceProvider(),
                },
            },
        };

        await sut.RemoveTwoFactorAsync(TargetUserId, new RemoveTwoFactorRequest(Check), removal, Ct);
    }

    /// <summary>Keeps the message of every Information line.</summary>
    private sealed class InformationLines : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
            {
                _messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Listens to <c>mmca.auth.admin_action</c>, keeping only the measurements recorded in the async flow
    /// of the test that created it (the meter is process-wide).
    /// </summary>
    private sealed class AdminActionRecorder : IDisposable
    {
        private static readonly AsyncLocal<AdminActionRecorder?> Current = new();

        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(long Value, List<KeyValuePair<string, string?>> Tags)> _measurements = new();

        public AdminActionRecorder()
        {
            Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MMCA.Common.Auth" && instrument.Name == "mmca.auth.admin_action")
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

                _measurements.Enqueue((value, copied));
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, List<KeyValuePair<string, string?>> Tags)> Measurements => [.. _measurements];

        public void Dispose() => _listener.Dispose();
    }
}
