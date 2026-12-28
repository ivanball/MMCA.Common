using System.Collections.Concurrent;
using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Infrastructure;

namespace MMCA.Common.Aspire.Tests.Logging;

/// <summary>
/// The two protections of a host's logs together. A stored value a database error repeats is withheld
/// and a <c>[Pii]</c> property is erased, whichever of <c>AddServiceDefaults()</c> and
/// <c>AddInfrastructure()</c> runs first: each of them has a hand in the one <c>ILoggerFactory</c>,
/// and neither may take the other's work away.
/// </summary>
public sealed partial class ValueWithholdingServiceDefaultsTests
{
    private const string Address = "ada@example.invalid";
    private const string IndexName = "IX_Users_Email";
    private const string DuplicateBeforeTheValue =
        $"Cannot insert duplicate key row in object 'dbo.Users' with unique index '{IndexName}'. The duplicate key value is ";

    /// <summary>The registration calls of a host, in the order it makes them.</summary>
    public enum HostSetup
    {
        ServiceDefaultsOnly,
        ServiceDefaultsThenInfrastructure,
        InfrastructureThenServiceDefaults,
    }

    [Theory]
    [InlineData(HostSetup.ServiceDefaultsOnly)]
    [InlineData(HostSetup.ServiceDefaultsThenInfrastructure)]
    [InlineData(HostSetup.InfrastructureThenServiceDefaults)]
    public void ALineWithBoth_LosesTheStoredValueAndThePiiProperty(HostSetup setup)
    {
        var line = Capture(setup, static logger => SaveFailed(logger, Failure(), Duplicate(), 2, Subject()));

        line.Texts.Should().NotContain(text => text.Contains(Address, StringComparison.Ordinal));
        line.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.Email", string.Empty), "the [Pii] property is erased");
        line.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.DisplayName", "Ada"));
        line.Tags.Should().Contain(tag => string.Equals(tag.Value, "2", StringComparison.Ordinal), "the other values stay");
        line.Message.Should().Be($"Attempt 2 failed: {DuplicateBeforeTheValue}(withheld)");
        line.Level.Should().Be(LogLevel.Warning);
        line.EventId.Id.Should().Be(71);
        line.Exception!.ToString().Should().Contain(IndexName).And.Contain(typeof(InvalidOperationException).FullName!);
    }

    [Theory]
    [InlineData(HostSetup.ServiceDefaultsOnly)]
    [InlineData(HostSetup.ServiceDefaultsThenInfrastructure)]
    [InlineData(HostSetup.InfrastructureThenServiceDefaults)]
    public void AnAdHocLine_LosesTheStoredValue(HostSetup setup)
    {
        var line = Capture(setup, static logger => logger.LogInformation(new EventId(71), Failure(), "Could not save {Entity}", "User"));

        line.Texts.Should().NotContain(text => text.Contains(Address, StringComparison.Ordinal));
        line.Message.Should().Be("Could not save User");
        line.Tags.Should().Contain(new KeyValuePair<string, string?>("Entity", "User"));
        line.Exception!.ToString().Should().Contain(IndexName);
    }

    // The line names no stored value, so it goes through the wrapper untouched, and the redaction
    // behind the wrapper still has to see its classified tag.
    [Theory]
    [InlineData(HostSetup.ServiceDefaultsOnly)]
    [InlineData(HostSetup.ServiceDefaultsThenInfrastructure)]
    [InlineData(HostSetup.InfrastructureThenServiceDefaults)]
    public void ALineThatNamesNoStoredValue_StillLosesThePiiProperty(HostSetup setup)
    {
        var failure = new InvalidOperationException("The mailbox is full.");

        var line = Capture(setup, logger => SaveFailed(logger, failure, "mailbox full", 2, Subject()));

        line.Texts.Should().NotContain(text => text.Contains(Address, StringComparison.Ordinal));
        line.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.Email", string.Empty));
        line.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.DisplayName", "Ada"));
        line.Message.Should().Be("Attempt 2 failed: mailbox full");
        line.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public void AddInfrastructure_LeavesTheWrapperOfTheServiceDefaultsAlone()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddServiceDefaults();
        var wrapped = builder.Services.Last(descriptor => descriptor.ServiceType == typeof(ILoggerFactory));

        builder.Services.AddInfrastructure(builder.Configuration);

        builder.Services.Last(descriptor => descriptor.ServiceType == typeof(ILoggerFactory))
            .Should().BeSameAs(wrapped, "one wrapper is enough, whichever assembly put it there");
    }

    private static CapturedLine Capture(HostSetup setup, Action<ILogger> write)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (setup == HostSetup.InfrastructureThenServiceDefaults)
        {
            builder.Services.AddInfrastructure(builder.Configuration);
        }

        builder.AddServiceDefaults();
        if (setup == HostSetup.ServiceDefaultsThenInfrastructure)
        {
            builder.Services.AddInfrastructure(builder.Configuration);
        }

        var capture = new CaptureProvider();
        builder.Logging.AddProvider(capture);
        using var host = builder.Build();

        write(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(CaptureProvider.Category));

        return capture.Lines.Should().ContainSingle().Which;
    }

    private static string Duplicate() => $"{DuplicateBeforeTheValue}({Address}).";

    private static InvalidOperationException Failure() =>
        new("An error occurred while saving the entity changes.", new InvalidOperationException(Duplicate()));

    private static DataSubject Subject() => new() { Email = Address, DisplayName = "Ada" };

    [LoggerMessage(EventId = 71, Level = LogLevel.Warning, Message = "Attempt {Attempt} failed: {Reason}")]
    private static partial void SaveFailed(ILogger logger, Exception exception, string reason, int attempt, [LogProperties] DataSubject subject);

    internal sealed class DataSubject
    {
        [Pii]
        public required string Email { get; init; }

        public required string DisplayName { get; init; }
    }

    private sealed record CapturedLine(
        LogLevel Level,
        EventId EventId,
        string Message,
        Exception? Exception,
        IReadOnlyList<KeyValuePair<string, string?>> Tags)
    {
        /// <summary>Everything a provider could write from this line.</summary>
        public IReadOnlyList<string> Texts
        {
            get
            {
                List<string?> texts = [Message, .. Tags.Select(tag => tag.Value)];
                for (var current = Exception; current is not null; current = current.InnerException)
                {
                    texts.Add(current.ToString());
                    texts.Add(current.Message);
                }

                return [.. texts.OfType<string>()];
            }
        }
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public const string Category = "Shop.Users";

        private readonly ConcurrentQueue<CapturedLine> _lines = new();

        public IReadOnlyList<CapturedLine> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

        public void Dispose()
        {
            // Nothing to release: the lines live as long as the test.
        }

        private sealed class CaptureLogger(CaptureProvider provider, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!string.Equals(categoryName, Category, StringComparison.Ordinal))
                {
                    return;
                }

                var tags = (state as IEnumerable<KeyValuePair<string, object?>> ?? [])
                    .Select(tag => new KeyValuePair<string, string?>(tag.Key, Convert.ToString(tag.Value, CultureInfo.InvariantCulture)))
                    .ToList();
                provider._lines.Enqueue(new CapturedLine(logLevel, eventId, formatter(state, exception), exception, tags));
            }
        }
    }
}
