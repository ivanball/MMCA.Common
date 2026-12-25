using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Infrastructure.Mail;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Mail;

public sealed class SmtpEmailSenderTests
{
    private static SmtpEmailSender CreateSut() =>
        new(Options.Create(new SmtpSettings
        {
            Host = "smtp.test.com",
            Port = 587,
            Username = "user",
            Password = "pass",
            EnableSsl = true,
            From = "from@test.com",
            To = "default@test.com"
        }),
        new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(SmtpTransportSecurity.EnableSslConfigKey, "true")])
            .Build(),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production),
        NullLogger<SmtpEmailSender>.Instance);

    [Fact]
    public async Task SendAsync_WithNullTo_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync(null!, "subject", "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_WithEmptyTo_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync(string.Empty, "subject", "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_WithNullSubject_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("to@test.com", null!, "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_WithEmptySubject_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("to@test.com", string.Empty, "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_WithNullBody_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("to@test.com", "subject", null!);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_WithEmptyBody_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("to@test.com", "subject", string.Empty);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    // ── Two-parameter overload (subject, body) ──
    [Fact]
    public async Task SendAsync_TwoParams_WithNullSubject_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync(null!, "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_TwoParams_WithEmptySubject_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync(string.Empty, "body");
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_TwoParams_WithNullBody_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("subject", null!);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendAsync_TwoParams_WithEmptyBody_ThrowsArgumentException()
    {
        var sut = CreateSut();
        var act = () => sut.SendAsync("subject", string.Empty);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    // -- The TLS-off warning --
    // The container builds one sender per use, so a host that sends mail all day builds thousands. This is
    // the one test here that builds a sender with TLS off outside Development: the guard may be per process.
    [Fact]
    public void ManySendersOfAHostWithTlsOff_WarnOnce()
    {
        var warnings = new ConcurrentQueue<string>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new WarningLoggerProvider(warnings)));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(SmtpTransportSecurity.EnableSslConfigKey, "false")])
            .Build());
        services.AddSingleton(Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production));
        services.AddSingleton(Options.Create(new SmtpSettings { Host = "smtp-relay.example.com", From = "from@test.com" }));
        services.AddTransient<IEmailSender, SmtpEmailSender>();
        using var provider = services.BuildServiceProvider();

        List<IEmailSender> senders = [];
        for (var i = 0; i < 5; i++)
        {
            using var scope = provider.CreateScope();
            senders.Add(scope.ServiceProvider.GetRequiredService<IEmailSender>());
        }

        senders.Should().OnlyHaveUniqueItems("each use gets its own sender");
        warnings.Should().ContainSingle("the decision is the host's, not the message's")
            .Which.Should().Contain("smtp-relay.example.com").And.Contain(SmtpTransportSecurity.EnableSslConfigKey);
    }

    private sealed class WarningLoggerProvider(ConcurrentQueue<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new WarningLogger(warnings);

        public void Dispose()
        {
            // Nothing to release: the queue belongs to the test.
        }

        private sealed class WarningLogger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    // ── Bounded send (ADR-070) ──
    // SmtpClient's own default is 100 seconds. A relay that accepts the connection and then stops
    // answering would hold a request thread for the whole of it, one per message in a notification
    // burst, which is longer than any caller in front of it is willing to wait.
    [Fact]
    public void TimeoutSeconds_DefaultsTo30()
        => new SmtpSettings().TimeoutSeconds.Should().Be(30);

    [Fact]
    public void CreateClient_AppliesTheConfiguredTimeoutInMilliseconds()
    {
        using var client = SmtpEmailSender.CreateClient(
            new SmtpSettings { Host = "smtp.test.com", Port = 587, TimeoutSeconds = 45 },
            enableSsl: true);

        client.Timeout.Should().Be(45_000);
    }

    [Fact]
    public void CreateClient_AppliesTheDefaultTimeout_WhenTheHostConfiguresNone()
    {
        using var client = SmtpEmailSender.CreateClient(new SmtpSettings { Host = "smtp.test.com" }, enableSsl: false);

        client.Timeout.Should().Be(30_000, "and never SmtpClient's own 100-second default");
    }

    // ── Non-ASCII local parts (Run 18 D1) ──
    // The 7-bit default throws for an address such as "joseé@example.com", so confirmation,
    // reset and invite mail never reached a Unicode address.
    [Fact]
    public void CreateClient_UsesTheInternationalDeliveryFormat()
    {
        using var client = SmtpEmailSender.CreateClient(new SmtpSettings { Host = "smtp.test.com" }, enableSsl: false);

        client.DeliveryFormat.Should().Be(SmtpDeliveryFormat.International);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(601)]
    public void TimeoutSeconds_OutOfRange_FailsValidation(int seconds)
        => Validate(new SmtpSettings { TimeoutSeconds = seconds })
            .Should().Contain(r => r.MemberNames.Contains(nameof(SmtpSettings.TimeoutSeconds)));

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(600)]
    public void TimeoutSeconds_InRange_PassesValidation(int seconds)
        => Validate(new SmtpSettings { TimeoutSeconds = seconds })
            .Should().NotContain(r => r.MemberNames.Contains(nameof(SmtpSettings.TimeoutSeconds)));

    /// <summary>
    /// Runs the same data annotations the options pipeline runs at startup
    /// (<c>AddOptions&lt;SmtpSettings&gt;().ValidateDataAnnotations().ValidateOnStart()</c>), so an
    /// out-of-range timeout is a startup failure rather than an instant abort or an unbounded wait.
    /// </summary>
    private static List<ValidationResult> Validate(SmtpSettings settings)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(settings, new ValidationContext(settings), results, validateAllProperties: true);
        return results;
    }
}
