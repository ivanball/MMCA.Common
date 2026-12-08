using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Domain.Attributes;

namespace MMCA.Common.Aspire.Tests.Logging;

/// <summary>
/// A <c>[Pii]</c> property logged through a source-generated logger reaches every provider erased
/// once <c>AddServiceDefaults()</c> has run, and in clear text without it: the attribute is a
/// data classification the extended logging generator emits as a classified tag, and the service
/// defaults turn redaction on with an erasing fallback.
/// </summary>
public sealed partial class LogRedactionTests
{
    private const string SubjectEmail = "ada@example.invalid";

    [Fact]
    public void APiiProperty_LoggedThroughTheGenerator_IsErased_WithTheServiceDefaults()
    {
        var record = LogSubjectSeen(withServiceDefaults: true);

        record.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.Email", string.Empty));
        record.Tags.Should().Contain(new KeyValuePair<string, string?>("subject.DisplayName", "Ada"),
            "an unmarked property is not classified, so it is written as it is");
        record.Message.Should().NotContain(SubjectEmail);
        record.Tags.Select(tag => tag.Value).Should().NotContain(SubjectEmail);
    }

    [Fact]
    // The control: the same extended logging pipeline with redaction off writes the value, so the
    // erasure above is the defaults' redaction and not an artefact of the capture. (A plain
    // LoggerFactory, with no extended logger at all, drops classified tags from the state.)
    public void APiiProperty_IsWrittenInClear_WithRedactionOff()
    {
        var record = LogSubjectSeen(withServiceDefaults: false);

        // The pass-through redactor the extended logger uses with no redaction configured keeps the
        // value (it appends a discriminator), so the address is in the output.
        record.Tags.Should().ContainSingle(tag => tag.Key == "subject.Email")
            .Which.Value.Should().Contain(SubjectEmail);
    }

    [Fact]
    public void ThePiiAttribute_CarriesThePiiClassification()
    {
        new PiiAttribute().Classification.Should().Be(PiiAttribute.PiiClassification);
        PiiAttribute.PiiClassification.TaxonomyName.Should().Be(PiiAttribute.TaxonomyName);
        PiiAttribute.PiiClassification.Value.Should().Be("Pii");
    }

    private static CapturedLog LogSubjectSeen(bool withServiceDefaults)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (withServiceDefaults)
        {
            builder.AddServiceDefaults();
        }
        else
        {
            // The extended logger factory with no redaction: what a host gets from
            // EnableEnrichment() alone.
            builder.Logging.EnableEnrichment();
        }

        var capture = new CapturingLoggerProvider();
        builder.Logging.AddProvider(capture);

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<LogRedactionTests>();

        SubjectSeen(logger, new DataSubject { Email = SubjectEmail, DisplayName = "Ada" });

        return capture.Records.Should().ContainSingle().Subject;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Data subject seen")]
    private static partial void SubjectSeen(ILogger logger, [LogProperties] DataSubject subject);

    internal sealed class DataSubject
    {
        [Pii]
        public required string Email { get; init; }

        public required string DisplayName { get; init; }
    }

    private sealed record CapturedLog(string Message, IReadOnlyList<KeyValuePair<string, string?>> Tags);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<CapturedLog> _records = [];

        public IReadOnlyList<CapturedLog> Records
        {
            get
            {
                lock (_records)
                {
                    return [.. _records];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void Dispose()
        {
            // Nothing to release: the records live as long as the test.
        }

        private void Add(CapturedLog record)
        {
            lock (_records)
            {
                _records.Add(record);
            }
        }

        private sealed class CapturingLogger(CapturingLoggerProvider provider, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id != 1 || !string.Equals(categoryName, typeof(LogRedactionTests).FullName, StringComparison.Ordinal))
                {
                    return;
                }

                var tags = (state as IEnumerable<KeyValuePair<string, object?>> ?? [])
                    .Select(tag => new KeyValuePair<string, string?>(tag.Key, tag.Value?.ToString()))
                    .ToList();
                provider.Add(new CapturedLog(formatter(state, exception), tags));
            }
        }
    }
}
