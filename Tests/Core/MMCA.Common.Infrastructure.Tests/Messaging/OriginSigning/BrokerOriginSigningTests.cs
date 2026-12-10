using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Tests.Messaging.Broker;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Messaging;

namespace MMCA.Common.Infrastructure.Tests.Messaging.OriginSigning;

/// <summary>
/// STRIDE-S-001/T-001 on the broker hop, end to end through <c>AddBrokerMessaging</c>: the real
/// <c>BrokerMessageBus</c> signs what it publishes, and the receive pipeline refuses, before any
/// handler runs, a message whose user, roles, permissions or tenant headers were forged or altered.
/// </summary>
public sealed class BrokerOriginSigningTests
{
    public sealed record class SignedEvent(string Sku) : BaseIntegrationEvent;

    [Fact]
    public async Task APublishedMessage_CarriesASignature_ThatVerifiesOnReceive()
    {
        var harness = Harness.Create(Enforce());
        var message = await harness.PublishAsync(new SignedEvent("sku-1"));

        message.Headers.Should().ContainKey(MessageHeaders.OriginSignature)
            .WhoseValue.Should().StartWith("v1.a.");
        var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, message, TestContext.Current.CancellationToken);

        dispositions.Should().ContainSingle().Which.Should().Be(BrokerDisposition.Complete);
        harness.Handler.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(MessageHeaders.UserId, "1")]
    [InlineData(MessageHeaders.UserRoles, "SuperAdmin")]
    [InlineData(MessageHeaders.UserPermissions, "[\"users:delete\"]")]
    [InlineData(MessageHeaders.TenantId, "another-tenant")]
    public async Task AnAlteredIdentityHeader_IsDeadLetteredBeforeAnyHandlerRuns(string header, string forged)
    {
        var harness = Harness.Create(Enforce());
        var message = With(await harness.PublishAsync(new SignedEvent("sku-1")), header, forged);

        var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, message, TestContext.Current.CancellationToken);

        dispositions.Should().ContainSingle().Which.Should().BeOfType<BrokerDisposition.DeadLetter>()
            .Which.Reason.Should().Be(BrokerReceivePipeline.OriginUnverifiedReason);
        harness.Handler.Calls.Should().Be(0, "a forged origin must never run as the identity it claims");
        harness.SignerLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("mismatch"));
    }

    [Fact]
    public async Task AnUnsignedMessageClaimingAUser_IsDeadLetteredUnderEnforcement()
    {
        var harness = Harness.Create(Enforce());
        var message = Without(await harness.PublishAsync(new SignedEvent("sku-1")), MessageHeaders.OriginSignature);

        var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, message, TestContext.Current.CancellationToken);

        dispositions.Should().ContainSingle().Which.Should().BeOfType<BrokerDisposition.DeadLetter>()
            .Which.Reason.Should().Be(BrokerReceivePipeline.OriginUnverifiedReason);
        harness.Handler.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AnUnsignedMessage_RunsInsideTheGraceWindow_AndUnderPermissive()
    {
        var grace = Harness.Create(Enforce(enforceAfter: DateTimeOffset.UtcNow.AddDays(1)));
        var permissive = Harness.Create(Enforce(mode: "Permissive"));

        foreach (var harness in new[] { grace, permissive })
        {
            var message = Without(await harness.PublishAsync(new SignedEvent("sku-1")), MessageHeaders.OriginSignature);

            var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, message, TestContext.Current.CancellationToken);

            dispositions.Should().ContainSingle().Which.Should().Be(BrokerDisposition.Complete);
            harness.Handler.Calls.Should().Be(1, "a message published by the previous version still drains during a rollout");
            harness.SignerLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);
        }
    }

    [Fact]
    public async Task AMessageWithNoIdentity_IsNotChecked()
    {
        var harness = Harness.Create(Enforce(), withUser: false);
        var message = await harness.PublishAsync(new SignedEvent("system"));

        message.Headers.Should().NotContainKey(MessageHeaders.OriginSignature, "there is nothing to protect");
        var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, message, TestContext.Current.CancellationToken);

        dispositions.Should().ContainSingle().Which.Should().Be(BrokerDisposition.Complete);
    }

    [Fact]
    public async Task AHostWithNoKey_PublishesAndReceivesAsBefore()
    {
        var harness = Harness.Create([]);
        var message = await harness.PublishAsync(new SignedEvent("sku-1"));

        message.Headers.Should().NotContainKey(MessageHeaders.OriginSignature);
        var dispositions = await InMemoryBroker.DeliverAsync(harness.Pipeline, With(message, MessageHeaders.UserId, "1"), TestContext.Current.CancellationToken);

        dispositions.Should().ContainSingle().Which.Should().Be(BrokerDisposition.Complete);
    }

    private static Dictionary<string, string?> Enforce(string mode = "Enforce", DateTimeOffset? enforceAfter = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MessageBus:OriginSigning:Mode"] = mode,
            ["MessageBus:OriginSigning:CurrentKeyId"] = "a",
            ["MessageBus:OriginSigning:Keys:a"] = OriginSignerTests.KeyA,
        };
        if (enforceAfter is { } cutoff)
        {
            settings["MessageBus:OriginSigning:EnforceAfterUtc"] = cutoff.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        return settings;
    }

    private static OutgoingBrokerMessage With(OutgoingBrokerMessage message, string header, string value) =>
        message with { Headers = new Dictionary<string, string>(message.Headers, StringComparer.Ordinal) { [header] = value } };

    private static OutgoingBrokerMessage Without(OutgoingBrokerMessage message, string header)
    {
        var headers = new Dictionary<string, string>(message.Headers, StringComparer.Ordinal);
        headers.Remove(header);
        return message with { Headers = headers };
    }

    private sealed class Harness
    {
        private Harness()
        {
        }

        public required IBrokerReceivePipeline Pipeline { get; init; }

        public required IServiceProvider Services { get; init; }

        public required CountingHandler Handler { get; init; }

        public required RecordingLogger<OriginSigner> SignerLog { get; init; }

        public static Harness Create(Dictionary<string, string?> signing, bool withUser = true)
        {
            var settings = new Dictionary<string, string?>(signing)
            {
                ["MessageBus:Provider"] = InMemoryBrokerTransport.DefaultName,
                ["MessageBus:QueueName"] = "q-" + Guid.NewGuid().ToString("N")[..12],
                ["MessageBus:RetryLimit"] = "0",
                ["Application:Namespace"] = "origin-signing-tests",
            };
            var handler = new CountingHandler();
            var signerLog = new RecordingLogger<OriginSigner>();

            var services = new ServiceCollection().AddLogging();
            services.AddSingleton<ILogger<OriginSigner>>(signerLog);
            services.AddSingleton<IIntegrationEventHandler<SignedEvent>>(handler);
            services.AddScoped<IInboxStore, NoInbox>();
            if (withUser)
            {
                services.AddScoped<ICurrentUserService>(_ => new DeferredPermissionGate.FixedCurrentUserService(
                    DeferredPermissionGate.ClaimOnlyPrincipal(7)));
            }

            services.AddBrokerTransport(new InMemoryBrokerTransport());
            services.AddBrokerMessaging(
                new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                consumers => consumers.RegisterIntegrationEventConsumer<SignedEvent>());

            var provider = services.BuildServiceProvider();
            return new Harness
            {
                Pipeline = provider.GetRequiredService<IBrokerReceivePipeline>(),
                Services = provider,
                Handler = handler,
                SignerLog = signerLog,
            };
        }

        public async Task<OutgoingBrokerMessage> PublishAsync(IIntegrationEvent integrationEvent)
        {
            using var scope = Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(integrationEvent, TestContext.Current.CancellationToken);
            return Services.GetRequiredService<InMemoryBroker>().Published[^1];
        }
    }

    private sealed class CountingHandler : IIntegrationEventHandler<SignedEvent>
    {
        private int _calls;

        public int Calls => _calls;

        public Task HandleAsync(SignedEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.CompletedTask;
        }
    }

    private sealed class NoInbox : IInboxStore
    {
        public Task<IReadOnlySet<string>> GetProcessedConsumersAsync(Guid messageId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

        public Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
