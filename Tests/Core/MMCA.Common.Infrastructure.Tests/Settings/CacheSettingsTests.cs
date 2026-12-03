using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Settings;
using MMCA.Common.Infrastructure.Caching;

namespace MMCA.Common.Infrastructure.Tests.Settings;

/// <summary>
/// The caching defaults moved from hard-coded constants to a bound <c>Cache</c> section. Two things
/// have to stay true: an unconfigured host keeps exactly the policy <see cref="CacheOptions"/>
/// defines (so nothing changed for anyone who sets nothing), and a configured host actually gets its
/// values through the options pipeline <c>AddCaching</c> wires.
/// </summary>
public sealed class CacheSettingsTests
{
    [Fact]
    public void SectionName_IsCache() =>
        CacheSettings.SectionName.Should().Be("Cache");

    public static TheoryData<string, TimeSpan?, string> DefaultValues => new()
    {
        {
            nameof(CacheSettings.DefaultDuration),
            CacheOptions.DefaultDuration,
            "CacheOptions stays the single source of truth for the value, so the two paths cannot drift"
        },
        {
            nameof(CacheSettings.LocalCacheDuration),
            null,
            "null keeps the two-level cache's built-in L1 ceiling rather than introducing a second default"
        },
        {
            nameof(CacheSettings.PopulateLockTimeout),
            QueryCachePipelineSettings.DefaultPopulateLockTimeout,
            "the Infrastructure and Application views of Cache:PopulateLockTimeout share one finite default"
        },
    };

    [Theory]
    [MemberData(nameof(DefaultValues))]
    public void Default_PropertyHasTheDocumentedValue(string property, TimeSpan? expected, string reason) =>
        typeof(CacheSettings).GetProperty(property)!.GetValue(new CacheSettings())
            .Should().Be(expected, reason);

    [Fact]
    public void Default_MemoryEntryLimit_IsOneHundredThousand() =>
        new CacheSettings().MemoryEntryLimit.Should().Be(CacheSettings.DefaultMemoryEntryLimit).And.Be(100_000);

    [Fact]
    public void Properties_RoundTrip()
    {
        var sut = new CacheSettings
        {
            DefaultDuration = TimeSpan.FromMinutes(2),
            LocalCacheDuration = TimeSpan.FromSeconds(5),
            PopulateLockTimeout = TimeSpan.FromSeconds(3),
        };

        sut.DefaultDuration.Should().Be(TimeSpan.FromMinutes(2));
        sut.LocalCacheDuration.Should().Be(TimeSpan.FromSeconds(5));
        sut.PopulateLockTimeout.Should().Be(TimeSpan.FromSeconds(3));
    }

    // ── Binding through AddCaching ──
    [Fact]
    public void AddCaching_WithConfiguration_BindsTheCacheSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Cache:DefaultDuration"] = "00:10:00",
                ["Cache:LocalCacheDuration"] = "00:00:05",
                ["Cache:PopulateLockTimeout"] = "00:00:02",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddCaching(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();
        CacheSettings settings = provider.GetRequiredService<IOptions<CacheSettings>>().Value;

        settings.DefaultDuration.Should().Be(TimeSpan.FromMinutes(10));
        settings.LocalCacheDuration.Should().Be(TimeSpan.FromSeconds(5));
        settings.PopulateLockTimeout.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void AddCaching_WithConfiguration_BindsTheApplicationLayerViewOfTheSameKey()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Cache:PopulateLockTimeout"] = "00:00:02",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddCaching(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<QueryCachePipelineSettings>>().Value.PopulateLockTimeout
            .Should().Be(
                TimeSpan.FromSeconds(2),
                "the decorator lives in a layer that cannot see CacheSettings, so Infrastructure binds its view of the same key");
    }

    // ── Startup validation (CA-7) ──
    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:05")]
    public void AddCaching_WithANonPositiveDefaultDuration_FailsValidation(string duration)
    {
        using ServiceProvider provider = BuildCaching(("Cache:DefaultDuration", duration));

        var act = () => provider.GetRequiredService<IOptions<CacheSettings>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*DefaultDuration*");
    }

    [Fact]
    public void AddCaching_WithANonPositiveMemoryEntryLimit_FailsValidation()
    {
        using ServiceProvider provider = BuildCaching(("Cache:MemoryEntryLimit", "0"));

        var act = () => provider.GetRequiredService<IOptions<CacheSettings>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*MemoryEntryLimit*");
    }

    [Theory]
    [InlineData("Cache:KeyPrefix", "adc")]
    [InlineData("Cache:CrossServiceKeyPrefix", "store-shared")]
    public void AddCaching_WithAPrefixThatDoesNotEndInAColon_FailsValidationNamingTheKey(string key, string value)
    {
        using ServiceProvider provider = BuildCaching((key, value));

        var act = () => provider.GetRequiredService<IOptions<CacheKeyPrefixOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage($"*{key}*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("adc:")]
    public void AddCaching_WithAnEmptyOrColonTerminatedPrefix_PassesValidation(string value)
    {
        using ServiceProvider provider = BuildCaching(("Cache:KeyPrefix", value), ("Cache:CrossServiceKeyPrefix", value));

        provider.GetRequiredService<IOptions<CacheKeyPrefixOptions>>().Value.KeyPrefix.Should().Be(value);
    }

    private static ServiceProvider BuildCaching(params (string Key, string Value)[] entries)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value, StringComparer.Ordinal))
            .Build();

        var services = new ServiceCollection();
        services.AddCaching(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddCaching_WithoutConfiguration_StillResolvesTheDefaults()
    {
        var services = new ServiceCollection();
        services.AddCaching();

        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<CacheSettings>>().Value.DefaultDuration
            .Should().Be(CacheOptions.DefaultDuration);
        provider.GetRequiredService<IOptions<QueryCachePipelineSettings>>().Value.PopulateLockTimeout
            .Should().Be(QueryCachePipelineSettings.DefaultPopulateLockTimeout);
    }
}
