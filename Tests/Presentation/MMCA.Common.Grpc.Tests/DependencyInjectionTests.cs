using AwesomeAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Net.Client;
using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Grpc.Interceptors;
using MMCA.Common.Shared.Resilience;
using Xunit;

namespace MMCA.Common.Grpc.Tests;

/// <summary>
/// Registration-level assertions for <see cref="DependencyInjection"/>: the typed-client
/// convention must wire the JWT-forwarding interceptor (client-scoped) plus the accessor it
/// depends on and point the client at the service-discovery address, and the server defaults
/// must register the Result-to-RpcException interceptor with detailed errors off. Channel and
/// call behavior is covered elsewhere (<see cref="ResilienceHandlerTests"/>,
/// <see cref="JwtForwardingClientInterceptorTests"/>).
/// </summary>
public sealed class DependencyInjectionTests
{
    private sealed class FakeClient;

    // ── AddTypedGrpcClient: supporting registrations ──
    [Fact]
    public void AddTypedGrpcClient_RegistersJwtForwardingInterceptorAndHttpContextAccessor()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeClient>("catalog");

        services.Should().Contain(d =>
            d.ServiceType == typeof(JwtForwardingClientInterceptor)
            && d.Lifetime == ServiceLifetime.Transient);
        services.Should().Contain(d => d.ServiceType == typeof(IHttpContextAccessor));
    }

    // -- G13-12 / G13-1: the default deadline and the deadline observer come with every typed client --
    [Fact]
    public void AddTypedGrpcClient_RegistersTheDefaultDeadlineInterceptorAndTheDeadlineObserver()
    {
        var services = new ServiceCollection();

        services.AddTypedGrpcClient<FakeClient>("catalog");

        services.Should().Contain(d =>
            d.ServiceType == typeof(GrpcDefaultDeadlineInterceptor)
            && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(d => d.ServiceType == typeof(MMCA.Common.Grpc.Resilience.GrpcDeadlineObserverHandler));
        services.Should().Contain(d => d.ServiceType == typeof(TimeProvider));
    }

    [Fact]
    public async Task AddTypedGrpcClient_KeepsAHostRegisteredClock()
    {
        var services = new ServiceCollection();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        services.AddSingleton<TimeProvider>(clock);

        services.AddTypedGrpcClient<FakeClient>("catalog");
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<TimeProvider>().Should().BeSameAs(clock);
    }

    // ── AddTypedGrpcClient: service-discovery address ──
    [Fact]
    public async Task AddTypedGrpcClient_PointsClientAtHttpServiceDiscoveryAddress()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeClient>("catalog");
        await using var provider = services.BuildServiceProvider();

        var options = provider
            .GetRequiredService<IOptionsMonitor<GrpcClientFactoryOptions>>()
            .Get(nameof(FakeClient));

        options.Address.Should().Be(
            new Uri("http://catalog"),
            "the address must be the h2c service-discovery form documented in DependencyInjection");
    }

    // ── AddTypedGrpcClient: client-scoped interceptor registration ──
    [Fact]
    public async Task AddTypedGrpcClient_AddsClientScopedInterceptorRegistrations()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeClient>("catalog");
        await using var provider = services.BuildServiceProvider();

        var options = provider
            .GetRequiredService<IOptionsMonitor<GrpcClientFactoryOptions>>()
            .Get(nameof(FakeClient));

        options.InterceptorRegistrations.Select(r => r.Creator(provider).GetType()).Should().Equal(
            [typeof(JwtForwardingClientInterceptor), typeof(GrpcDefaultDeadlineInterceptor)],
            "every typed client forwards the user's token and gets the default deadline");
        options.InterceptorRegistrations.Should().OnlyContain(
            r => r.Scope == InterceptorScope.Client,
            "one interceptor instance per client keeps the forwarding stateless per call chain");
    }

    // ── AddGrpcServiceDefaults: server-side defaults ──
    [Fact]
    public async Task AddGrpcServiceDefaults_RegistersResultInterceptorReflectionAndDisablesDetailedErrors()
    {
        var services = new ServiceCollection();

        services.AddGrpcServiceDefaults();

        services.Should().Contain(d =>
            d.ServiceType == typeof(GrpcResultExceptionInterceptor)
            && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(
            d => d.ServiceType.FullName != null
                && d.ServiceType.FullName.Contains("Reflection", StringComparison.Ordinal),
            "server reflection must be registered so grpcurl-style tooling can introspect the schema");

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;
        options.EnableDetailedErrors.Should().BeFalse("detailed errors must stay off by default");
        options.Interceptors.Should().ContainSingle(
            r => r.Type == typeof(GrpcResultExceptionInterceptor),
            "every gRPC service must translate Result failures via the shared interceptor");
    }

    // -- GRPC-3: the message-size limits are stated on both sides, from one constant --
    [Fact]
    public async Task AddGrpcServiceDefaults_SetsTheMessageSizeLimitsFromTheResilienceDefaults()
    {
        var services = new ServiceCollection();
        services.AddGrpcServiceDefaults();
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;

        options.MaxReceiveMessageSize.Should().Be(HttpResilienceDefaults.GrpcMaxMessageSize);
        options.MaxSendMessageSize.Should().Be(HttpResilienceDefaults.GrpcMaxMessageSize);
    }

    [Fact]
    public async Task AddTypedGrpcClient_SetsTheChannelMessageSizeLimitsFromTheResilienceDefaults()
    {
        var services = new ServiceCollection();
        services.AddTypedGrpcClient<FakeClient>("catalog");
        await using var provider = services.BuildServiceProvider();

        var factoryOptions = provider
            .GetRequiredService<IOptionsMonitor<GrpcClientFactoryOptions>>()
            .Get(nameof(FakeClient));
        var channel = new GrpcChannelOptions();
        foreach (var configure in factoryOptions.ChannelOptionsActions)
        {
            configure(channel);
        }

        channel.MaxReceiveMessageSize.Should().Be(HttpResilienceDefaults.GrpcMaxMessageSize);
        channel.MaxSendMessageSize.Should().Be(HttpResilienceDefaults.GrpcMaxMessageSize);
    }

    [Fact]
    public void GrpcMaxMessageSize_PinsFourMebibytes() =>
        HttpResilienceDefaults.GrpcMaxMessageSize.Should().Be(4 * 1024 * 1024);
}
