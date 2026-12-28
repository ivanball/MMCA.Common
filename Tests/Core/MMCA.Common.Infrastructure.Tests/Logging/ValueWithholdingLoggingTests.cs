using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Logging;

namespace MMCA.Common.Infrastructure.Tests.Logging;

/// <summary>
/// What a logging provider receives on a host that called <c>AddInfrastructure</c> and nothing else:
/// a line that names a stored value arrives without it, every other line arrives untouched, by
/// reference.
/// </summary>
public sealed class ValueWithholdingLoggingTests : IAsyncDisposable
{
    private const string Category = "Shop.Orders";

    // The German server's text, written without umlauts.
    private const string DuplicateInGerman = $"Der doppelte Schluesselwert ist ({SaveFailures.Email}).";

    private static readonly EventId SaveFailed = new(42, "SaveFailed");

    private readonly LogCapture _capture = new();
    private readonly ServiceProvider _services;

    public ValueWithholdingLoggingTests() => _services = BuildHost(LogLevel.Trace);

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _capture.Dispose();
    }

    [Theory]
    [InlineData(LogLevel.Trace)]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Critical)]
    public void AnExceptionThatNamesAValue_IsWithheld_AtEveryLevel(LogLevel level)
    {
        Logger().Log(level, SaveFailed, SaveFailures.Caught(), "Could not save {Entity} at attempt {Attempt}", "User", 2);

        var line = SingleLineWithoutTheValue();
        line.Level.Should().Be(level);
        line.Category.Should().Be(Category);
        line.EventId.Should().Be(SaveFailed);
        line.EventId.Name.Should().Be(SaveFailed.Name);
        line.Message.Should().Be("Could not save User at attempt 2");
        line.Exception.Should().BeOfType<ValuesWithheldException>();
        line.Exception!.ToString().Should().Contain(SaveFailures.IndexName)
            .And.Contain(typeof(DbUpdateException).FullName!)
            .And.Contain("SqlException");
    }

    [Fact]
    public void TheState_KeepsItsKeysAndTheOtherValues()
    {
        const string template = "Save of {Entity} by {UserId} in {Batch} at {At} failed: {Reason} {Error}";
        var failure = SaveFailures.Caught();
        var batch = Guid.NewGuid();
        var at = new DateTimeOffset(2027, 3, 14, 7, 30, 0, TimeSpan.Zero);

        Logger().LogWarning(failure, template, "User", 7, batch, at, SaveFailures.Duplicate, failure);

        var line = SingleLineWithoutTheValue();
        line.Values.Select(pair => pair.Key).Should().Equal("Entity", "UserId", "Batch", "At", "Reason", "Error", "{OriginalFormat}");
        line.Value("Entity").Should().Be("User");
        line.Value("UserId").Should().BeOfType<int>().Which.Should().Be(7);
        line.Value("Batch").Should().BeOfType<Guid>().Which.Should().Be(batch);
        line.Value("At").Should().BeOfType<DateTimeOffset>().Which.Should().Be(at);
        line.Value("Reason").Should().Be(SaveFailures.DuplicateWithheld);
        line.Value("Error")!.ToString().Should().Contain(SaveFailures.IndexName);
        line.Value("{OriginalFormat}").Should().Be(template);
        line.Message.Should().Contain("Save of User by 7").And.Contain(SaveFailures.DuplicateWithheld);
    }

    [Fact]
    public void AFormatterThatWritesTheException_GetsNoValueOut()
    {
        Logger().Log(
            LogLevel.Error,
            SaveFailed,
            new List<KeyValuePair<string, object?>> { new("Entity", "User") },
            SaveFailures.Caught(),
            static (state, exception) => $"{state[0].Value}: {exception}");

        SingleLineWithoutTheValue().Message.Should().StartWith("User: ").And.Contain(SaveFailures.IndexName);
    }

    // A state need not be a list of named values: a plain text is one too.
    [Fact]
    public void AStateThatIsNoList_NextToAnExceptionThatNamesAValue_IsWithheld()
    {
        Logger().Log(LogLevel.Information, SaveFailed, SaveFailures.Duplicate, SaveFailures.Caught(), static (state, _) => $"Failed. {state}");

        SingleLineWithoutTheValue().Message.Should().Be($"Failed. {SaveFailures.DuplicateWithheld}");
    }

    [Fact]
    public void AValueInsideAnAggregate_IsWithheld()
    {
        var aggregate = new AggregateException(new TimeoutException("other"), SaveFailures.Caught());

        Logger().LogInformation(aggregate, "Several saves failed");

        SingleLineWithoutTheValue().Exception!.ToString().Should().Contain(nameof(TimeoutException))
            .And.Contain(SaveFailures.IndexName);
    }

    [Fact]
    public void ASqlErrorInAnotherLanguage_IsWithheld()
    {
        var failure = SaveFailures.Caught(2601, DuplicateInGerman);

        Logger().LogWarning(failure, "Could not save {Entity}", "User");

        SingleLineWithoutTheValue().Exception.Should().BeOfType<ValuesWithheldException>();
    }

    // The text matches no phrase, so only the exception beside it says that it holds a value.
    [Theory]
    [InlineData(LogLevel.Information, "")]
    [InlineData(LogLevel.Warning, "")]
    [InlineData(LogLevel.Warning, "Save refused. ")]
    public void ASqlErrorInAnotherLanguage_IsWithheldFromTheTextsThatRepeatIt(LogLevel level, string before)
    {
        var failure = SaveFailures.Caught(2601, DuplicateInGerman);

        Logger().Log(level, SaveFailed, failure, "Could not save {Entity} of user {UserId}: {Reason}", "User", 7, before + DuplicateInGerman);

        var line = SingleLineWithoutTheValue();
        line.Message.Should().StartWith("Could not save User of user 7: ");
        line.Values.Select(pair => pair.Key).Should().Equal("Entity", "UserId", "Reason", "{OriginalFormat}");
        line.Value("Entity").Should().Be("User");
        line.Value("UserId").Should().Be(7);
        line.Exception.Should().BeOfType<ValuesWithheldException>();
    }

    [Theory]
    [InlineData(LogLevel.Warning, SaveFailures.Duplicate)]
    [InlineData(LogLevel.Error, SaveFailures.Duplicate)]
    [InlineData(LogLevel.Critical, SaveFailures.Duplicate)]
    [InlineData(LogLevel.Warning, DuplicateInGerman)]
    public void AnExceptionThatIsOnlyAStateValue_IsWithheld_FromWarningUp(LogLevel level, string serverText)
    {
        var failure = SaveFailures.Caught(2601, serverText);

        Logger().Log(level, SaveFailed, "Could not save user {UserId}: {Reason} {Error}", 7, serverText, failure);

        var line = SingleLineWithoutTheValue();
        line.Message.Should().StartWith("Could not save user 7: ").And.Contain("SqlException");
        line.Value("UserId").Should().Be(7);
        line.Value("Error")!.ToString().Should().Contain("SqlException");
        line.Exception.Should().BeNull();
        line.Level.Should().Be(level);
    }

    [Fact]
    public void AnExceptionThatIsOnlyAStateValue_BelowWarning_IsPassedOnUntouched() =>
        AssertUntouched(LogLevel.Information, [new("Attempt", 1), new("Error", SaveFailures.Caught())], exception: null);

    [Theory]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Critical)]
    public void ATextThatNamesAValue_IsWithheld_FromWarningUp(LogLevel level)
    {
        Logger().Log(level, SaveFailed, "Could not save user {UserId}: {Reason}", 7, SaveFailures.Duplicate);

        var line = SingleLineWithoutTheValue();
        line.Message.Should().Be($"Could not save user 7: {SaveFailures.DuplicateWithheld}");
        line.Value("Reason").Should().Be(SaveFailures.DuplicateWithheld);
        line.Value("UserId").Should().Be(7);
        line.Exception.Should().BeNull();
        line.Level.Should().Be(level);
        line.EventId.Should().Be(SaveFailed);
    }

    // The text of an exception used as the whole message ends up in {OriginalFormat}, which is a
    // string value of the state like any other.
    [Fact]
    public void AMessageThatIsItselfTheDatabasesText_IsWithheld()
    {
        Logger().LogWarning(SaveFailures.Duplicate);

        SingleLineWithoutTheValue().Message.Should().Be(SaveFailures.DuplicateWithheld);
    }

    [Theory]
    [InlineData(LogLevel.Trace)]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.Information)]
    public void ATextThatNamesAValue_BelowWarning_IsPassedOnUntouched(LogLevel level) =>
        AssertUntouched(level, [new("Reason", SaveFailures.Duplicate), new("Attempt", 1)], exception: null);

    [Theory]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Error)]
    public void ALineThatNamesNoValue_IsPassedOnUntouched(LogLevel level)
    {
        AssertUntouched(level, [new("Entity", "User"), new("Attempt", 1)], exception: null);
        AssertUntouched(
            level,
            [new("Entity", "User"), new("Attempt", 1)],
            SaveFailures.Caught(547, "The INSERT statement conflicted with the FOREIGN KEY constraint 'FK_Orders_Users'."));
    }

    [Fact]
    public void ALoggerOfAType_IsCoveredToo()
    {
        _services.GetRequiredService<ILogger<ValueWithholdingLoggingTests>>().LogWarning(SaveFailures.Caught(), "Could not save");

        SingleLineWithoutTheValue().Category.Should().Be(typeof(ValueWithholdingLoggingTests).FullName);
    }

    [Fact]
    public async Task TheMinimumLevel_StaysInForce()
    {
        await using var services = BuildHost(LogLevel.Warning);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);

        logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
        logger.LogInformation(SaveFailures.Caught(), "Not written");
        _capture.Lines.Should().BeEmpty();
    }

    [Fact]
    public void AScope_ReachesTheProvider_WithTheSameState()
    {
        var scope = new object();

        using (Logger().BeginScope(scope))
        {
            _capture.Scopes.Should().ContainSingle().Which.Should().BeSameAs(scope);
        }
    }

    [Fact]
    public async Task AProviderAddedLater_GetsWithheldLines_AndIsDisposedWithTheHost()
    {
        var added = new LogCapture();
        await using (var services = BuildHost(LogLevel.Trace))
        {
            var factory = services.GetRequiredService<ILoggerFactory>();
            factory.AddProvider(added);
            factory.CreateLogger(Category).LogError(SaveFailures.Caught(), "Could not save");

            added.Lines.Should().ContainSingle().Which.Exception.Should().BeOfType<ValuesWithheldException>();
        }

        added.IsDisposed.Should().BeTrue("the inner factory owns a provider added to it, and it is disposed with the host");
    }

    private ServiceProvider BuildHost(LogLevel minimumLevel)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(minimumLevel).AddProvider(_capture));
        services.AddInfrastructure(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private ILogger Logger() => _services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);

    private CapturedLine SingleLineWithoutTheValue()
    {
        var line = _capture.Lines.Should().ContainSingle().Which;
        line.Texts().Should().NotContain(text => text.Contains(SaveFailures.Email, StringComparison.Ordinal));
        return line;
    }

    private void AssertUntouched(LogLevel level, List<KeyValuePair<string, object?>> state, Exception? exception)
    {
        Func<List<KeyValuePair<string, object?>>, Exception?, string> formatter = static (values, _) => $"{values[0].Value} written";

        Logger().Log(level, SaveFailed, state, exception, formatter);

        var line = _capture.Lines[^1];
        line.State.Should().BeSameAs(state);
        line.Exception.Should().BeSameAs(exception);
        line.Formatter.Should().BeSameAs(formatter);
        line.Message.Should().Be($"{state[0].Value} written");
        line.Level.Should().Be(level);
        line.EventId.Should().Be(SaveFailed);
        line.Category.Should().Be(Category);
    }
}
