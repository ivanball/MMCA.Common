using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Messaging.OriginSigning;

/// <summary>
/// The <c>MessageBus:OriginSigning</c> section: what fails validation at startup, and the startup
/// Warning a broker or internal-command host gets when signing is inactive outside Development.
/// </summary>
public sealed class OriginSigningSettingsTests
{
    [Fact]
    public void TheDefault_IsPermissiveWithNoKey_AndValid()
    {
        var settings = new OriginSigningSettings();

        settings.Mode.Should().Be(OriginSigningMode.Permissive);
        new OriginSigningSettingsValidator().Validate(null, settings).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("a", "short", "a", OriginSigningMode.Enforce, "at least 32")]
    [InlineData("a.b", OriginSignerTests.KeyA, "a.b", OriginSigningMode.Enforce, "may hold only")]
    [InlineData("a", OriginSignerTests.KeyA, "missing", OriginSigningMode.Enforce, "CurrentKeyId")]
    [InlineData("a", OriginSignerTests.KeyA, null, OriginSigningMode.Permissive, "CurrentKeyId")]
    public void AnInvalidKeySet_FailsValidation(string keyId, string key, string? current, OriginSigningMode mode, string expected)
    {
        var settings = new OriginSigningSettings { Mode = mode, CurrentKeyId = current };
        settings.Keys[keyId] = key;

        var result = new OriginSigningSettingsValidator().Validate(null, settings);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(expected);
    }

    [Fact]
    public void Enforce_WithNoKey_FailsValidation() =>
        new OriginSigningSettingsValidator().Validate(null, new OriginSigningSettings { Mode = OriginSigningMode.Enforce })
            .FailureMessage.Should().Contain("no key is configured");

    [Fact]
    public void TheSection_BindsFromConfiguration()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddOriginSigning(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MessageBus:OriginSigning:Mode"] = "Enforce",
            ["MessageBus:OriginSigning:EnforceAfterUtc"] = "2026-12-11T00:00:00Z",
            ["MessageBus:OriginSigning:CurrentKeyId"] = "k2",
            ["MessageBus:OriginSigning:Keys:k1"] = OriginSignerTests.KeyA,
            ["MessageBus:OriginSigning:Keys:k2"] = OriginSignerTests.KeyB,
        }).Build());
        using var provider = services.BuildServiceProvider();

        var settings = provider.GetRequiredService<IOptions<OriginSigningSettings>>().Value;
        settings.Mode.Should().Be(OriginSigningMode.Enforce);
        settings.EnforceAfterUtc.Should().Be(new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero));
        settings.Keys.Should().HaveCount(2);
        provider.GetRequiredService<OriginSigner>().IsActive.Should().BeTrue();
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Development", false, false)]
    [InlineData("Production", true, false)]
    public async Task TheNotice_WarnsOnlyWhenInactiveOutsideDevelopment(string environment, bool configured, bool warns)
    {
        var log = new RecordingLogger<OriginSigningNoticeService>();
        var settings = configured ? OriginSignerTests.Settings() : new OriginSigningSettings();
        var signer = new OriginSigner(Options.Create(settings), TimeProvider.System, new RecordingLogger<OriginSigner>());
        var host = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == environment);

        await new OriginSigningNoticeService(signer, Options.Create(settings), log, host).StartAsync(TestContext.Current.CancellationToken);

        log.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(warns ? 1 : 0);
    }
}
