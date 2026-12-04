using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Infrastructure.Messaging.Transports.RabbitMq;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Transports.RabbitMq;

/// <summary>
/// The RabbitMQ transport outside Development: a connection on the default <c>guest</c>/<c>guest</c>
/// credentials or a cleartext <c>amqp://</c> URI produces ONE startup Warning naming
/// <c>MessageBus:ConnectionString</c>, and registration still succeeds (the transport warns, it does
/// not refuse). Development, and a TLS URI with its own credentials, log nothing. The hosted services
/// the transport registers are started exactly as a host starts them; no subscription is configured,
/// so no connection is opened.
/// </summary>
public sealed class RabbitMqConnectionSecurityNoticeTests
{
    private const string SettingName = "MessageBus:ConnectionString";

    [Theory]
    [InlineData("Production", "amqp://guest:guest@rabbit.internal:5672")]
    [InlineData("Staging", "amqp://guest:guest@rabbit.internal:5672")]
    [InlineData("Production", "amqps://guest:guest@rabbit.internal:5671")]
    [InlineData("Production", "amqp://app:s3cret@rabbit.internal:5672")]
    [InlineData("Production", null)]
    public async Task OutsideDevelopment_DefaultCredentialsOrCleartext_LogsOneWarningNamingTheSetting(string environmentName, string? connectionString)
    {
        var (warnings, provider) = await StartAsync(environmentName, connectionString);
        await using (provider)
        {
            warnings.Should().ContainSingle("exactly one startup notice is written")
                .Which.Should().Contain(SettingName);

            provider.GetRequiredService<IBrokerPublisher>().Should().NotBeNull("the transport warns and does not refuse");
        }
    }

    [Theory]
    [InlineData("amqp://guest:guest@localhost:5672")]
    [InlineData(null)]
    public async Task InDevelopment_LogsNothing(string? connectionString)
    {
        var (warnings, provider) = await StartAsync(Environments.Development, connectionString);
        await using (provider)
        {
            warnings.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task OutsideDevelopment_TlsWithOwnCredentials_LogsNothing(string environmentName)
    {
        var (warnings, provider) = await StartAsync(environmentName, "amqps://app:s3cret@rabbit.internal:5671");
        await using (provider)
        {
            warnings.Should().BeEmpty();
        }
    }

    private static async Task<(IReadOnlyList<string> Warnings, ServiceProvider Provider)> StartAsync(string environmentName, string? connectionString)
    {
        var warnings = new ConcurrentQueue<string>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new WarningRecordingLoggerProvider(warnings)));
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(environmentName));
        services.AddSingleton(Mock.Of<IBrokerReceivePipeline>());

        var context = new BrokerTransportContext(
            new MessageBusSettings { Provider = MessageBusProviders.RabbitMq, ConnectionString = connectionString },
            connectionString,
            new ConfigurationBuilder().Build(),
            new BrokerTopology("demo", "demo-billing", []));
        new RabbitMqBrokerTransport().Register(services, context);

        ServiceProvider provider = services.BuildServiceProvider();
        foreach (IHostedService hostedService in provider.GetServices<IHostedService>())
        {
            await hostedService.StartAsync(TestContext.Current.CancellationToken);
        }

        return ([.. warnings], provider);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "RabbitMqNoticeTests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class WarningRecordingLoggerProvider(ConcurrentQueue<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new WarningRecordingLogger(warnings);

        public void Dispose()
        {
        }

        private sealed class WarningRecordingLogger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
