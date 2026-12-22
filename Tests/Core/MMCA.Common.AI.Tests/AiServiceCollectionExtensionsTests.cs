using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using MMCA.Common.AI.Chat;
using MMCA.Common.AI.Tests.Fixtures;

namespace MMCA.Common.AI.Tests;

/// <summary>
/// Registration is asserted through the factory overload, so the pipeline is exercised end to end
/// with no credential and no network. The shape assertions walk the built client with
/// <c>GetService</c>, which is how a delegating pipeline reports what is in it.
/// </summary>
public sealed class AiServiceCollectionExtensionsTests
{
    private static IConfiguration Configuration(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value, StringComparer.Ordinal))
            .Build();

    private static IConfiguration EnabledConfiguration(params (string Key, string Value)[] extra) =>
        Configuration([
            ("Ai:Enabled", "true"),
            ("Ai:Provider", "Stub"),
            ("Ai:Model", "claude-haiku-4-5"),
            ("Ai:ApiKey", "test-key"),
            ("Ai:MaxOutputTokens", "256"),

            // These facts are about the pipeline's SHAPE, so they opt out of the guardrail
            // requirement rather than registering one: the default that makes the absence a startup
            // failure is pinned once, in Guardrails/GuardrailRegistrationTests.
            ("Ai:RequireGuardrail", "false"),
            ("Ai:RequirePiiRedaction", "false"),
            .. extra,
        ]);

    private static ServiceProvider Build(
        IConfiguration configuration,
        StubChatClient inner,
        bool withDistributedCache = false,
        IChatGuardrail? guardrail = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (withDistributedCache)
        {
            services.AddDistributedMemoryCache();
        }

        if (guardrail is not null)
        {
            services.AddSingleton(guardrail);
        }

        services.AddMmcaChatClient(configuration, _ => inner);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Disabled_RegistersNoChatClient()
    {
        using var inner = new StubChatClient();
        using var provider = Build(Configuration(("Ai:Enabled", "false")), inner);

        provider.GetService<IChatClient>().Should().BeNull(
            because: "a consumer gates on the client being resolvable, not on reading a flag");
    }

    [Fact]
    public void Absent_SectionRegistersNoChatClient()
    {
        using var inner = new StubChatClient();
        using var provider = Build(Configuration(), inner);

        provider.GetService<IChatClient>().Should().BeNull();
    }

    [Fact]
    public void Disabled_StillBindsAndExposesTheSettings()
    {
        using var inner = new StubChatClient();
        using var provider = Build(Configuration(("Ai:Enabled", "false")), inner);

        provider.GetRequiredService<IOptions<AiSettings>>().Value.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Enabled_BuildsTheGovernancePipelineWithBoundsOutermost()
    {
        using var inner = new StubChatClient();
        using var provider = Build(EnabledConfiguration(), inner);

        var client = provider.GetRequiredService<IChatClient>();

        client.Should().BeOfType<BoundedChatClient>(
            because: "nothing downstream may be asked to do what the configuration forbids");
        client.GetService(typeof(UsageRecordingChatClient)).Should().NotBeNull();
        client.GetService(typeof(StubChatClient)).Should().BeSameAs(inner);
    }

    [Fact]
    // The layer must not appear in a host that adopts no guardrail: an empty-loop client would change
    // the pipeline for every application that never asked for one.
    public void Enabled_WithoutGuardrails_AddsNoLayer()
    {
        using var inner = new StubChatClient();
        using var provider = Build(EnabledConfiguration(), inner);

        provider.GetRequiredService<IChatClient>()
            .GetService(typeof(GuardrailChatClient)).Should().BeNull();
    }

    [Fact]
    public async Task Enabled_WithAGuardrail_InsertsTheLayer()
    {
        var guardrail = new StubGuardrail();
        using var inner = new StubChatClient();
        await using var provider = Build(EnabledConfiguration(), inner, guardrail: guardrail);

        var client = provider.GetRequiredService<IChatClient>();

        client.Should().BeOfType<BoundedChatClient>(
            because: "bounds stay outermost; the guardrail sits inside them");
        client.GetService(typeof(GuardrailChatClient)).Should().NotBeNull();

        // Proves the registered instance is the one the layer runs, not just that a layer exists.
        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "score this")],
            options: null,
            TestContext.Current.CancellationToken);

        guardrail.RequestInspections.Should().Be(1);
    }

    [Fact]
    public void Enabled_WithoutCacheSettings_AddsNoCachingLayer()
    {
        using var inner = new StubChatClient();
        using var provider = Build(EnabledConfiguration(), inner, withDistributedCache: true);

        provider.GetRequiredService<IChatClient>()
            .GetService(typeof(DistributedCachingChatClient)).Should().BeNull();
    }

    [Fact]
    public void EnableCache_WithoutADistributedCache_AddsNoCachingLayer()
    {
        using var inner = new StubChatClient();
        using var provider = Build(EnabledConfiguration(("Ai:EnableCache", "true")), inner);

        provider.GetRequiredService<IChatClient>()
            .GetService(typeof(DistributedCachingChatClient)).Should().BeNull(
                because: "a cache layer over a store nobody registered would throw on the first call");
    }

    [Fact]
    public void EnableCache_WithADistributedCache_AddsTheCachingLayer()
    {
        using var inner = new StubChatClient();
        using var provider = Build(EnabledConfiguration(("Ai:EnableCache", "true")), inner, withDistributedCache: true);

        provider.GetRequiredService<IChatClient>()
            .GetService(typeof(DistributedCachingChatClient)).Should().NotBeNull();
    }

    [Fact]
    public async Task EnableCache_PrefixesEveryKeyWithTheApplicationNamespace()
    {
        var store = new RecordingDistributedCache();
        using var inner = new StubChatClient();
        await using var provider = BuildOverSharedStore(store, "app-a", inner);

        await provider.GetRequiredService<IChatClient>().GetResponseAsync(
            [new ChatMessage(ChatRole.User, "score this")],
            options: null,
            TestContext.Current.CancellationToken);

        store.Keys.Should().NotBeEmpty();
        store.Keys.Should().OnlyContain(key => key.StartsWith("app-a:ai:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnableCache_TwoApplicationsOnOneStore_DoNotShareACachedResponse()
    {
        var store = new RecordingDistributedCache();
        using var innerA = new StubChatClient();
        using var innerB = new StubChatClient();
        await using var appA = BuildOverSharedStore(store, "app-a", innerA);
        await using var appB = BuildOverSharedStore(store, "app-b", innerB);
        List<ChatMessage> prompt = [new ChatMessage(ChatRole.User, "the same prompt")];

        await appA.GetRequiredService<IChatClient>().GetResponseAsync(prompt, options: null, TestContext.Current.CancellationToken);
        await appB.GetRequiredService<IChatClient>().GetResponseAsync(prompt, options: null, TestContext.Current.CancellationToken);

        innerB.CallCount.Should().Be(1, because: "a response cached by another application must never be served here");
    }

    [Fact]
    public async Task EnableCache_WritesEveryEntryWithTheConfiguredLifetime()
    {
        var store = new RecordingDistributedCache();
        using var inner = new StubChatClient();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDistributedCache>(store);
        services.AddMmcaChatClient(
            EnabledConfiguration(("Ai:EnableCache", "true"), ("Ai:CacheTtl", "00:10:00")),
            _ => inner);
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<IChatClient>().GetResponseAsync(
            [new ChatMessage(ChatRole.User, "score this")],
            options: null,
            TestContext.Current.CancellationToken);

        store.Lifetimes.Should().NotBeEmpty();
        store.Lifetimes.Should().OnlyContain(lifetime => lifetime == TimeSpan.FromMinutes(10));
    }

    private static ServiceProvider BuildOverSharedStore(IDistributedCache store, string applicationNamespace, StubChatClient inner)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddMmcaChatClient(
            EnabledConfiguration(("Ai:EnableCache", "true"), ("Application:Namespace", applicationNamespace)),
            _ => inner);
        return services.BuildServiceProvider();
    }

    /// <summary>An in-memory store shared by two hosts that records every key written.</summary>
    private sealed class RecordingDistributedCache : IDistributedCache
    {
        private readonly MemoryDistributedCache _inner = new(Options.Create(new MemoryDistributedCacheOptions()));
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _keys = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<TimeSpan?> _lifetimes = new();

        public IReadOnlyCollection<string> Keys => _keys;

        /// <summary>The relative expiry each write asked for.</summary>
        public IReadOnlyCollection<TimeSpan?> Lifetimes => _lifetimes;

        public byte[]? Get(string key) => _inner.Get(key);

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => _inner.GetAsync(key, token);

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            _keys.Enqueue(key);
            _lifetimes.Enqueue(options.AbsoluteExpirationRelativeToNow);
            _inner.Set(key, value, options);
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            _keys.Enqueue(key);
            _lifetimes.Enqueue(options.AbsoluteExpirationRelativeToNow);
            return _inner.SetAsync(key, value, options, token);
        }

        public void Refresh(string key) => _inner.Refresh(key);

        public Task RefreshAsync(string key, CancellationToken token = default) => _inner.RefreshAsync(key, token);

        public void Remove(string key) => _inner.Remove(key);

        public Task RemoveAsync(string key, CancellationToken token = default) => _inner.RemoveAsync(key, token);
    }

    [Fact]
    public async Task Enabled_AppliesTheConfiguredBoundsToARealCall()
    {
        using var inner = new StubChatClient();
        await using var provider = Build(EnabledConfiguration(), inner);
        var client = provider.GetRequiredService<IChatClient>();

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "score this")],
            new ChatOptions { MaxOutputTokens = 100_000 },
            TestContext.Current.CancellationToken);

        inner.LastOptions!.MaxOutputTokens.Should().Be(256);
    }

    [Fact]
    public void Enabled_WithoutAModel_FailsValidation()
    {
        using var inner = new StubChatClient();
        using var provider = Build(
            Configuration(("Ai:Enabled", "true"), ("Ai:ApiKey", "test-key"), ("Ai:RequireGuardrail", "false"), ("Ai:RequirePiiRedaction", "false")),
            inner);

        var act = () => provider.GetRequiredService<IOptions<AiSettings>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Model*");
    }

    [Fact]
    public void Enabled_WithoutAnApiKey_FailsValidation()
    {
        using var inner = new StubChatClient();
        using var provider = Build(
            Configuration(("Ai:Enabled", "true"), ("Ai:Model", "claude-haiku-4-5"), ("Ai:RequireGuardrail", "false"), ("Ai:RequirePiiRedaction", "false")),
            inner);

        var act = () => provider.GetRequiredService<IOptions<AiSettings>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*ApiKey*");
    }

    [Fact]
    public void NullArguments_AreRejected()
    {
        var services = new ServiceCollection();
        using var inner = new StubChatClient();

        var nullConfiguration = () => services.AddMmcaChatClient(null!, _ => inner);
        var nullFactory = () => services.AddMmcaChatClient(Configuration(), null!);

        nullConfiguration.Should().Throw<ArgumentNullException>();
        nullFactory.Should().Throw<ArgumentNullException>();
    }

    // -- Ai:Endpoint transport: every call carries the API key, so http is Development-only --
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Enabled_WithAnHttpEndpoint_OutsideDevelopment_FailsValidation(string environmentName)
    {
        using var inner = new StubChatClient();
        using var provider = BuildInEnvironment(
            environmentName,
            EnabledConfiguration(("Ai:Endpoint", "http://gateway.example.com/openai/v1/")),
            inner);

        var act = () => provider.GetRequiredService<IOptions<AiSettings>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Endpoint*");
    }

    [Fact]
    public void Enabled_WithAnHttpEndpoint_InDevelopment_PassesValidation()
    {
        using var inner = new StubChatClient();
        using var provider = BuildInEnvironment(
            Environments.Development,
            EnabledConfiguration(("Ai:Endpoint", "http://localhost:11434/v1/")),
            inner);

        var settings = provider.GetRequiredService<IOptions<AiSettings>>().Value;

        settings.Endpoint.Should().Be(new Uri("http://localhost:11434/v1/"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Development")]
    public void Enabled_WithAnHttpsEndpoint_PassesValidationInEveryEnvironment(string environmentName)
    {
        using var inner = new StubChatClient();
        using var provider = BuildInEnvironment(
            environmentName,
            EnabledConfiguration(("Ai:Endpoint", "https://gateway.example.com/openai/v1/")),
            inner);

        var settings = provider.GetRequiredService<IOptions<AiSettings>>().Value;

        settings.Endpoint.Should().Be(new Uri("https://gateway.example.com/openai/v1/"));
    }

    private static ServiceProvider BuildInEnvironment(string environmentName, IConfiguration configuration, StubChatClient inner)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = environmentName });
        services.AddMmcaChatClient(configuration, _ => inner);
        return services.BuildServiceProvider();
    }
}
