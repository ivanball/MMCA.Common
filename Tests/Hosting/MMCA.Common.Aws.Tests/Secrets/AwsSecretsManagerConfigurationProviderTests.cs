using System.Collections.Concurrent;
using System.Globalization;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MMCA.Common.Aws.Secrets;
using Moq;

namespace MMCA.Common.Aws.Tests.Secrets;

/// <summary>
/// The Secrets Manager configuration provider against a mocked client: which secrets it reads (only
/// those whose name starts with the prefix, compared ordinally because the service's own name filter
/// is a case-insensitive prefix match), how each name becomes a configuration key (prefix stripped,
/// <c>--</c> to <c>:</c>, the Key Vault convention), how the values are fetched (batches of at most
/// 20, the BatchGetSecretValue cap for an id list), and that a failed read is loud at startup and
/// harmless on a timed reload.
/// </summary>
public sealed class AwsSecretsManagerConfigurationProviderTests
{
    private const string Prefix = "adc/prod/";

    [Theory]
    [InlineData("adc/prod/ConnectionStrings--Default", "ConnectionStrings:Default")]
    [InlineData("adc/prod/Jwt--SigningKey", "Jwt:SigningKey")]
    [InlineData("adc/prod/Plain", "Plain")]
    [InlineData("adc/prod/A--B--C", "A:B:C")]
    public void KeyFor_StripsThePrefix_AndMapsDoubleDashToTheSeparator(string secretName, string expected) =>
        AwsSecretsManagerConfigurationProvider.KeyFor(secretName, Prefix).Should().Be(expected);

    [Theory]
    [InlineData("adc/staging/ConnectionStrings--Default")]
    [InlineData("ADC/PROD/ConnectionStrings--Default")]
    [InlineData("adc/prod/")]
    [InlineData("other")]
    public void KeyFor_OutsideThePrefix_OrThePrefixItself_IsNull(string secretName) =>
        AwsSecretsManagerConfigurationProvider.KeyFor(secretName, Prefix).Should().BeNull();

    [Fact]
    public void Load_ReadsEverySecretUnderThePrefix_AsConfigurationKeys()
    {
        var store = new FakeSecretsStore(new()
        {
            ["adc/prod/ConnectionStrings--Default"] = "Server=db;Database=adc",
            ["adc/prod/Jwt--SigningKey"] = "signing-key",
        });

        var configuration = BuildConfiguration(store);

        configuration["ConnectionStrings:Default"].Should().Be("Server=db;Database=adc");
        configuration.GetConnectionString("Default").Should().Be("Server=db;Database=adc");
        configuration["Jwt:SigningKey"].Should().Be("signing-key");
    }

    [Fact]
    public void Load_FiltersTheListingByName_AndIgnoresASecretTheServiceFilterLetThrough()
    {
        // The service's name filter is a case-insensitive prefix match, so a secret named for another
        // environment in a different case comes back from the listing and must still be dropped.
        var store = new FakeSecretsStore(new()
        {
            ["adc/prod/Jwt--SigningKey"] = "prod-key",
            ["ADC/PROD/Jwt--Issuer"] = "wrong-environment",
        });

        var configuration = BuildConfiguration(store);

        store.ListRequests.Should().NotBeEmpty();
        store.ListRequests.Should().OnlyContain(r =>
            r.Filters.Count == 1
            && r.Filters[0].Key == FilterNameStringType.Name
            && r.Filters[0].Values.SequenceEqual(new[] { Prefix }));
        configuration["Jwt:SigningKey"].Should().Be("prod-key");
        configuration["Jwt:Issuer"].Should().BeNull();
        store.BatchRequests.SelectMany(r => r.SecretIdList).Should().NotContain("ADC/PROD/Jwt--Issuer");
    }

    [Fact]
    public void Load_FetchesValuesInBatchesOfTwenty_AcrossEveryListingPage()
    {
        var secrets = Enumerable.Range(0, 45).ToDictionary(
            i => string.Create(CultureInfo.InvariantCulture, $"adc/prod/Key{i:D2}"),
            i => (string?)string.Create(CultureInfo.InvariantCulture, $"value-{i}"),
            StringComparer.Ordinal);
        var store = new FakeSecretsStore(secrets, listPageSize: 10);

        var configuration = BuildConfiguration(store);

        store.ListRequests.Should().HaveCount(5, "45 secrets at 10 a page is five listing pages");
        store.BatchRequests.Select(r => r.SecretIdList.Count).Should().Equal(20, 20, 5);
        configuration["Key00"].Should().Be("value-0");
        configuration["Key44"].Should().Be("value-44");
    }

    [Fact]
    public void Load_SkipsASecretWithoutAStringValue()
    {
        var store = new FakeSecretsStore(new()
        {
            ["adc/prod/Text"] = "text",
            ["adc/prod/Binary"] = null,
        });

        var configuration = BuildConfiguration(store);

        configuration["Text"].Should().Be("text");
        configuration.AsEnumerable().Should().NotContain(pair => pair.Key == "Binary");
    }

    [Fact]
    public void Load_WithAFailedSecretRead_FailsNamingTheSecret()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "key" })
        {
            FailSecret = "adc/prod/Jwt--SigningKey",
        };

        var act = () => BuildConfiguration(store);

        act.Should().Throw<InvalidOperationException>(
            because: "a secret the host cannot read must stop startup rather than leave the setting silently missing")
            .WithMessage("*adc/prod/Jwt--SigningKey*AccessDeniedException*");
    }

    [Fact]
    public async Task ReloadInterval_PicksUpAChangedValue_AndRaisesTheChangeToken()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        using var provider = new AwsSecretsManagerConfigurationProvider(store.Client, Prefix, TimeSpan.FromMilliseconds(50));
        provider.Load();
        provider.TryGet("Jwt:SigningKey", out var initial).Should().BeTrue();
        initial.Should().Be("first");

        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = provider.GetReloadToken().RegisterChangeCallback(_ => reloaded.TrySetResult(), null);
        store.Set("adc/prod/Jwt--SigningKey", "second");

        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        provider.TryGet("Jwt:SigningKey", out var current).Should().BeTrue();
        current.Should().Be("second");
    }

    [Fact]
    public async Task ReloadInterval_AFailedReload_KeepsTheValuesItAlreadyHas()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        using var provider = new AwsSecretsManagerConfigurationProvider(store.Client, Prefix, TimeSpan.FromMilliseconds(50));
        provider.Load();

        store.FailSecret = "adc/prod/Jwt--SigningKey";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (provider.LastReloadFailure is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        provider.LastReloadFailure.Should().NotBeNull("the timed reload ran and failed");
        provider.TryGet("Jwt:SigningKey", out var current).Should().BeTrue();
        current.Should().Be("first", "a transient read failure on a reload must not blank a setting the host is already using");
    }

    // G28-7: a failed reload keeps the old values, so without a log line a revoked grant would leave
    // the host on stale secrets unnoticed.
    [Fact]
    public async Task ReloadInterval_AFailedReload_IsLoggedAsAWarning_NamingThePrefix()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        var logger = new RecordingLogger();
        using var provider = new AwsSecretsManagerConfigurationProvider(store.Client, Prefix, TimeSpan.FromMilliseconds(50))
        {
            ReloadLogger = logger,
        };
        provider.Load();

        store.FailSecret = "adc/prod/Jwt--SigningKey";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (logger.Entries.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        logger.Entries.Should().NotBeEmpty("the timed reload ran, failed and logged it");
        var entry = logger.Entries.First();
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().NotBeNull();
        entry.Message.Should().Contain(Prefix);
    }

    // The SDK reports a request that ran out of time as a cancellation. It is a failed read like any
    // other: were it taken for the end of the host, no later rotation would ever be read.
    [Fact]
    public async Task ReloadInterval_AReadThatTimedOut_IsLoggedAndTheNextReloadStillPicksUpAChange()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        var logger = new RecordingLogger();
        using var provider = new AwsSecretsManagerConfigurationProvider(store.Client, Prefix, TimeSpan.FromMilliseconds(50))
        {
            ReloadLogger = logger,
        };
        provider.Load();
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = provider.GetReloadToken().RegisterChangeCallback(_ => reloaded.TrySetResult(), null);
        var timedOut = false;
        store.BeforeList = _ =>
        {
            if (timedOut)
            {
                return Task.CompletedTask;
            }

            timedOut = true;
            store.Set("adc/prod/Jwt--SigningKey", "second");
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
        };

        var finished = await Task.WhenAny(reloaded.Task, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        timedOut.Should().BeTrue("control: the first timed reload ran");
        finished.Should().BeSameAs(reloaded.Task, "a read that timed out must not end the reloads");
        provider.TryGet("Jwt:SigningKey", out var current).Should().BeTrue();
        current.Should().Be("second");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Exception.Should().BeOfType<TaskCanceledException>();
    }

    // -- Control: the host going away is not a failure --
    [Fact]
    public async Task Dispose_DuringATimedReload_EndsTheReloadsWithoutAWarning()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        var logger = new RecordingLogger();
        var provider = new AwsSecretsManagerConfigurationProvider(store.Client, Prefix, TimeSpan.FromMilliseconds(50))
        {
            ReloadLogger = logger,
        };
        provider.Load();
        var reads = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeList = async cancellationToken =>
        {
            Interlocked.Increment(ref reads);
            reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        provider.Dispose();
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        logger.Entries.Should().BeEmpty();
        provider.LastReloadFailure.Should().BeNull();
        Volatile.Read(ref reads).Should().Be(1, "no reload starts after the provider is gone");
    }

    [Fact]
    public async Task ReloadLogging_AttachesTheHostLogger_ToTheProviderTheSourceBuilt()
    {
        var store = new FakeSecretsStore(new() { ["adc/prod/Jwt--SigningKey"] = "first" });
        var source = new AwsSecretsManagerConfigurationSource(() => store.Client, Prefix, reloadInterval: null);
        _ = new ConfigurationBuilder().Add(source).Build();
        var hostLogger = new RecordingLogger();
        var loggerFactory = new Mock<ILoggerFactory>();
        loggerFactory.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(hostLogger);

        await new AwsSecretsManagerReloadLogging(source, loggerFactory.Object).StartAsync(TestContext.Current.CancellationToken);

        source.Provider.Should().NotBeNull();
        source.Provider!.ReloadLogger.LogWarning("probe");
        hostLogger.Entries.Should().ContainSingle().Which.Message.Should().Be("probe");
        loggerFactory.Verify(x => x.CreateLogger(typeof(AwsSecretsManagerConfigurationProvider).FullName!), Times.Once, "the reload failure logs under the provider's own category");
    }

    private static IConfigurationRoot BuildConfiguration(FakeSecretsStore store) =>
        new ConfigurationBuilder()
            .Add(new AwsSecretsManagerConfigurationSource(() => store.Client, Prefix, reloadInterval: null))
            .Build();

    /// <summary>
    /// An in-memory stand-in for Secrets Manager behind a mocked <see cref="IAmazonSecretsManager"/>:
    /// the listing honors the name filter the way the service does (case-insensitive prefix) and pages
    /// by <c>NextToken</c>; the batch read returns the requested values, failing one on demand.
    /// </summary>
    private sealed class FakeSecretsStore
    {
        private readonly Dictionary<string, string?> _secrets;
        private readonly int _listPageSize;
        private readonly Lock _gate = new();

        public FakeSecretsStore(Dictionary<string, string?> secrets, int listPageSize = 100)
        {
            _secrets = new Dictionary<string, string?>(secrets, StringComparer.Ordinal);
            _listPageSize = listPageSize;

            var client = new Mock<IAmazonSecretsManager>(MockBehavior.Strict);
            client.Setup(c => c.ListSecretsAsync(It.IsAny<ListSecretsRequest>(), It.IsAny<CancellationToken>()))
                .Returns(async (ListSecretsRequest request, CancellationToken cancellationToken) =>
                {
                    if (BeforeList is { } before)
                    {
                        await before(cancellationToken);
                    }

                    return List(request);
                });
            client.Setup(c => c.BatchGetSecretValueAsync(It.IsAny<BatchGetSecretValueRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((BatchGetSecretValueRequest request, CancellationToken _) => Batch(request));
            client.Setup(c => c.Dispose());
            Client = client.Object;
        }

        public IAmazonSecretsManager Client { get; }

        public List<ListSecretsRequest> ListRequests { get; } = [];

        public List<BatchGetSecretValueRequest> BatchRequests { get; } = [];

        public string? FailSecret { get; set; }

        /// <summary>Runs before each listing answers, with the token the provider passed.</summary>
        public Func<CancellationToken, Task>? BeforeList { get; set; }

        public void Set(string name, string? value)
        {
            lock (_gate)
            {
                _secrets[name] = value;
            }
        }

        private ListSecretsResponse List(ListSecretsRequest request)
        {
            lock (_gate)
            {
                ListRequests.Add(request);
                var filter = request.Filters?.SingleOrDefault()?.Values?.SingleOrDefault() ?? string.Empty;
                var matching = _secrets.Keys
                    .Where(name => name.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                    .Order(StringComparer.Ordinal)
                    .ToList();
                var start = string.IsNullOrEmpty(request.NextToken) ? 0 : int.Parse(request.NextToken, CultureInfo.InvariantCulture);
                var page = matching.Skip(start).Take(_listPageSize).ToList();
                var next = start + page.Count;

                return new ListSecretsResponse
                {
                    SecretList = [.. page.Select(name => new SecretListEntry { Name = name })],
                    NextToken = next < matching.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
                };
            }
        }

        private BatchGetSecretValueResponse Batch(BatchGetSecretValueRequest request)
        {
            lock (_gate)
            {
                BatchRequests.Add(request);
                var response = new BatchGetSecretValueResponse { SecretValues = [], Errors = [] };
                foreach (var id in request.SecretIdList)
                {
                    if (string.Equals(id, FailSecret, StringComparison.Ordinal))
                    {
                        response.Errors.Add(new APIErrorType { SecretId = id, ErrorCode = "AccessDeniedException", Message = "denied" });
                        continue;
                    }

                    var value = _secrets[id];
                    response.SecretValues.Add(value is null
                        ? new SecretValueEntry { Name = id, SecretBinary = new MemoryStream([1, 2, 3]) }
                        : new SecretValueEntry { Name = id, SecretString = value });
                }

                return response;
            }
        }
    }

    /// <summary>Records every log entry; thread-safe, since a timed reload logs from a timer thread.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
