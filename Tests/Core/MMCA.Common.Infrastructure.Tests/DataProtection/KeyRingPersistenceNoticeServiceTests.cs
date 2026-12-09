using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.DataProtection;

namespace MMCA.Common.Infrastructure.Tests.DataProtection;

/// <summary>
/// Pins the key-ring persistence notice: one Warning outside Development when a feature that stores
/// data under the DataProtection key ring runs on the process-default ring, naming every such feature
/// once; nothing in Development, nothing once a persistence call has set
/// <see cref="KeyManagementOptions.XmlRepository"/>, nothing on Azure App Service. The options come
/// from the real <c>AddDataProtection()</c> registration, so the tests also pin the assumption the
/// check rests on: an unpersisted ring leaves <see cref="KeyManagementOptions.XmlRepository"/> null.
/// </summary>
public sealed class KeyRingPersistenceNoticeServiceTests
{
    [Fact]
    public async Task StartAsync_UnpersistedRingOutsideDevelopment_WarnsOnceNamingEveryFeature()
    {
        var (provider, logs) = Build(Environments.Production, persist: false, "webhook signing secrets", "two-factor secrets", "two-factor secrets");

        await StartNoticeAsync(provider);

        var warning = logs.Should().ContainSingle().Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("two-factor secrets, webhook signing secrets",
            "every feature is named once, in a stable order");
        warning.Message.Should().Contain("Production");
        warning.Message.Should().Contain("AddAzureDataProtection");
    }

    [Fact]
    public async Task StartAsync_InDevelopment_StaysSilent()
    {
        var (provider, logs) = Build(Environments.Development, persist: false, "session cookies");

        await StartNoticeAsync(provider);

        logs.Should().BeEmpty("a developer machine runs one process, where the default ring is correct");
    }

    [Fact]
    public async Task StartAsync_WithAPersistedRing_StaysSilent()
    {
        var (provider, logs) = Build(Environments.Production, persist: true, "session cookies");

        await StartNoticeAsync(provider);

        logs.Should().BeEmpty("PersistKeysTo... sets KeyManagementOptions.XmlRepository, as every vendor adapter does");
    }

    [Fact]
    public async Task StartAsync_OnAzureAppService_StaysSilent()
    {
        var (provider, logs) = Build(Environments.Production, persist: false, "session cookies");

        await StartNoticeAsync(provider, appServiceInstance: "0123abcd");

        logs.Should().BeEmpty("App Service shares a persisted ring across a site's instances by itself");
    }

    [Fact]
    public void Register_CalledByEveryFeature_AddsTheNoticeOnce()
    {
        var services = new ServiceCollection();

        services.AddKeyRingPersistenceNotice("two-factor secrets");
        services.AddKeyRingPersistenceNotice("webhook signing secrets");
        services.AddKeyRingPersistenceNotice("session cookies");

        services.Count(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(KeyRingPersistenceNoticeService))
            .Should().Be(1, "one notice names every feature instead of one line per feature");
        services.Count(d => d.ServiceType == typeof(KeyRingDependentFeature)).Should().Be(3);
    }

    [Fact]
    public void AddTwoFactorAuthentication_RegistersTheNotice()
    {
        var services = new ServiceCollection();

        services.AddTwoFactorAuthentication(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        services.Should().Contain(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(KeyRingPersistenceNoticeService));
        services.Where(d => d.ServiceType == typeof(KeyRingDependentFeature))
            .Select(d => ((KeyRingDependentFeature)d.ImplementationInstance!).Name)
            .Should().Equal("two-factor secrets");
    }

    [Fact]
    public void TheNotice_ResolvesFromTheContainer_WithoutAHostEnvironment()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddKeyRingPersistenceNotice("session cookies");

        using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>().OfType<KeyRingPersistenceNoticeService>().Should().ContainSingle(
            "the host environment is optional, as in the other startup notices: none reads as production");
    }

    private static (ServiceProvider Provider, ConcurrentQueue<(LogLevel Level, string Message)> Logs) Build(
        string environmentName,
        bool persist,
        params string[] features)
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new RecordingLoggerProvider(logs)));
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(environmentName));

        var dataProtection = services.AddDataProtection();
        if (persist)
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetTempPath(), "mmca-keyring-notice-tests")));
        }

        foreach (var feature in features)
        {
            services.AddKeyRingPersistenceNotice(feature);
        }

        return (services.BuildServiceProvider(), logs);
    }

    private static async Task StartNoticeAsync(ServiceProvider provider, string? appServiceInstance = null)
    {
        await using (provider)
        {
            // Constructed by hand so the App Service probe reads a fixed value instead of this machine's.
            var notice = new KeyRingPersistenceNoticeService(
                provider.GetServices<KeyRingDependentFeature>(),
                provider.GetRequiredService<IOptions<KeyManagementOptions>>(),
                provider.GetRequiredService<ILogger<KeyRingPersistenceNoticeService>>(),
                provider.GetRequiredService<IHostEnvironment>())
            {
                GetEnvironmentVariable = name =>
                    name == KeyRingPersistenceNoticeService.AppServiceInstanceVariable ? appServiceInstance : null,
            };

            await notice.StartAsync(TestContext.Current.CancellationToken);
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "KeyRingNoticeTests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class RecordingLoggerProvider(ConcurrentQueue<(LogLevel Level, string Message)> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(KeyRingPersistenceNoticeService).FullName ? new RecordingLogger(logs) : NullLoggerInstance;

        public void Dispose()
        {
        }

        private static readonly ILogger NullLoggerInstance = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
