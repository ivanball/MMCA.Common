using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Messaging;

namespace MMCA.Common.Infrastructure.Tests.Messaging;

/// <summary>
/// The backpressure knobs fail validation below 1 (ADR-070 fail-fast) instead of being dropped in
/// code, and stay optional: <see langword="null"/> keeps the transport's own default.
/// </summary>
public sealed class MessageBusSettingsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void PrefetchCount_BelowOne_FailsValidation(int value) =>
        Validate(new MessageBusSettings { PrefetchCount = value })
            .Should().ContainSingle().Which.MemberNames.Should().Equal(nameof(MessageBusSettings.PrefetchCount));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ConcurrentMessageLimit_BelowOne_FailsValidation(int value) =>
        Validate(new MessageBusSettings { ConcurrentMessageLimit = value })
            .Should().ContainSingle().Which.MemberNames.Should().Equal(nameof(MessageBusSettings.ConcurrentMessageLimit));

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(16)]
    public void BackpressureKnobs_UnsetOrPositive_PassValidation(int? value) =>
        Validate(new MessageBusSettings { PrefetchCount = value, ConcurrentMessageLimit = value })
            .Should().BeEmpty("null keeps the transport default and any positive value is applied");

    [Theory]
    [InlineData("MessageBus:PrefetchCount")]
    [InlineData("MessageBus:ConcurrentMessageLimit")]
    public void BoundSection_WithAZeroKnob_FailsTheDataAnnotationsOptionsValidation(string key)
    {
        // The same Bind + ValidateDataAnnotations chain AddInfrastructure registers with ValidateOnStart.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = "0" })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<MessageBusSettings>()
            .Bind(configuration.GetSection(MessageBusSettings.SectionName))
            .ValidateDataAnnotations();
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<MessageBusSettings>>().Value;

        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain(key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..]);
    }

    private static List<ValidationResult> Validate(MessageBusSettings settings)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(settings, new ValidationContext(settings), results, validateAllProperties: true);
        return results;
    }
}
