using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.AI.Chat;
using MMCA.Common.AI.Guardrails;
using MMCA.Common.AI.Tests.Fixtures;

namespace MMCA.Common.AI.Tests.Guardrails;

/// <summary>
/// PII redaction is a DEFAULT: an enabled host whose registrations hold no <see cref="IPiiRedactor"/>
/// fails at registration, and the failure names the fix and the switch. The requirement is separate
/// from the prompt-injection one (<see cref="GuardrailRegistrationTests"/>): neither defense stands in
/// for the other, and neither switch relaxes the other.
/// </summary>
public sealed class PiiRedactionRequirementTests
{
    private static readonly (string Key, string Value) NoInjectionDefense = ("Ai:RequireGuardrail", "false");
    private static readonly (string Key, string Value) NoPiiRedaction = ("Ai:RequirePiiRedaction", "false");

    [Fact]
    // The content policy reads for instructions, not for contact details: a prompt that carries an
    // email address and a phone number goes through it unchanged.
    public void Enabled_WithTheContentPolicyAlone_ThrowsNamingTheFixTheMarkerAndTheSwitch() =>
        Registering(services => services.AddContentPolicyGuardrail(Configuration()))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*AddPiiRedactionGuardrail()*", "the one-line fix is in the message")
            .WithMessage("*IPiiRedactor*", "the marker a custom redactor carries is named")
            .WithMessage("*Ai:RequirePiiRedaction*", "the setting that relaxes it is named");

    [Fact]
    public void Enabled_WithTheContentPolicyAndTheShippedRedactor_BuildsTheGuardedClient()
    {
        using var inner = new StubChatClient();
        var services = Services();
        services.AddContentPolicyGuardrail(Configuration());
        services.AddPiiRedactionGuardrail();

        services.AddMmcaChatClient(Configuration(), _ => inner);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IChatClient>().GetService(typeof(GuardrailChatClient)).Should().NotBeNull();
    }

    [Fact]
    public void Enabled_WithTheRequirementTurnedOff_BuildsTheClientOnTheContentPolicyAlone()
    {
        using var inner = new StubChatClient();
        var services = Services();
        services.AddContentPolicyGuardrail(Configuration());

        services.AddMmcaChatClient(Configuration(NoPiiRedaction), _ => inner);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IChatClient>().Should().BeOfType<BoundedChatClient>();
    }

    [Fact]
    public void TurningOffTheInjectionRequirement_StillRequiresARedactor() =>
        Registering(_ => { }, NoInjectionDefense)
            .Should().Throw<InvalidOperationException>().WithMessage("*Ai:RequirePiiRedaction*");

    [Fact]
    public void TurningOffTheRedactionRequirement_StillRequiresAnInjectionDefense() =>
        Registering(_ => { }, NoPiiRedaction)
            .Should().Throw<InvalidOperationException>().WithMessage("*Ai:RequireGuardrail*");

    [Fact]
    public void TheShippedRedactor_SatisfiesItsOwnRequirementWithoutTheContentPolicy() =>
        Registering(services => services.AddPiiRedactionGuardrail(), NoInjectionDefense).Should().NotThrow();

    [Theory]
    [InlineData("guardrail-type")]
    [InlineData("guardrail-instance")]
    [InlineData("guardrail-typed-factory")]
    [InlineData("redactor-type")]
    [InlineData("redactor-instance")]
    [InlineData("redactor-typed-factory")]
    // A host's own redactor counts under either contract, as long as the registration names its type.
    public void Enabled_WithACustomMarkedRedactor_RegistersTheClient(string registration) =>
        Registering(
            services => _ = registration switch
            {
                "guardrail-type" => services.AddSingleton<IChatGuardrail, MarkedRedactor>(),
                "guardrail-instance" => services.AddSingleton<IChatGuardrail>(new MarkedRedactor()),
                "guardrail-typed-factory" => services.AddSingleton<IChatGuardrail, MarkedRedactor>(_ => new MarkedRedactor()),
                "redactor-type" => services.AddSingleton<IChatRequestRedactor, MarkedRedactor>(),
                "redactor-instance" => services.AddSingleton<IChatRequestRedactor>(new MarkedRedactor()),
                _ => services.AddSingleton<IChatRequestRedactor, MarkedRedactor>(_ => new MarkedRedactor()),
            },
            NoInjectionDefense)
            .Should().NotThrow("a redactor marked IPiiRedactor is what the requirement asks for");

    [Theory]
    [InlineData("unmarked")]
    [InlineData("keyed")]
    [InlineData("marker-only")]
    // Each of these leaves the outgoing prompt unredacted as far as anyone can tell: the first never
    // says it redacts PII, the guardrail layer never resolves the second, and the third is not in it.
    public void Enabled_WithARegistrationThatDoesNotCount_ThrowsAtRegistration(string registration) =>
        Registering(
            services => _ = registration switch
            {
                "unmarked" => services.AddSingleton<IChatRequestRedactor, UnmarkedRedactor>(),
                "keyed" => services.AddKeyedSingleton<IChatRequestRedactor, MarkedRedactor>("elsewhere"),
                _ => services.AddSingleton<IPiiRedactor, MarkedRedactor>(),
            },
            NoInjectionDefense)
            .Should().Throw<InvalidOperationException>().WithMessage("*Ai:RequirePiiRedaction*");

    [Fact]
    public void Disabled_NeverRequiresARedactor()
    {
        using var inner = new StubChatClient();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Ai:Enabled"] = "false",
                ["Ai:RequirePiiRedaction"] = "true",
            })
            .Build();

        FluentActions.Invoking(() => Services().AddMmcaChatClient(configuration, _ => inner))
            .Should().NotThrow("the section ships in every appsettings file, switched off");
    }

    [Fact]
    public void TheDefault_IsToRequirePiiRedaction() =>
        new AiSettings().RequirePiiRedaction.Should().BeTrue("an absence nobody configured must read as the safe answer");

    [Fact]
    public void OnlyThePiiRedactor_OfTheShippedGuardrails_CarriesTheMarker()
    {
        typeof(IPiiRedactor).IsAssignableFrom(typeof(PiiRedactionGuardrail)).Should().BeTrue();
        typeof(IPiiRedactor).IsAssignableFrom(typeof(ContentPolicyGuardrail)).Should().BeFalse();
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services;
    }

    /// <summary>Registers the client in an enabled host after <paramref name="register"/> has run.</summary>
    private static Action Registering(Action<IServiceCollection> register, params (string Key, string Value)[] settings) => () =>
    {
        using var inner = new StubChatClient();
        var services = Services();
        register(services);
        services.AddMmcaChatClient(Configuration(settings), _ => inner);
    };

    private static IConfiguration Configuration(params (string Key, string Value)[] extra) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new[]
                {
                    ("Ai:Enabled", "true"),
                    ("Ai:Provider", "Stub"),
                    ("Ai:Model", "claude-haiku-4-5"),
                    ("Ai:ApiKey", "test-key"),
                }
                .Concat(extra)
                .ToDictionary(entry => entry.Item1, entry => (string?)entry.Item2, StringComparer.Ordinal))
            .Build();

    /// <summary>A host-written redactor that carries the marker, under both contracts.</summary>
    private sealed class MarkedRedactor : IChatGuardrail, IChatRequestRedactor, IPiiRedactor
    {
        public IReadOnlyList<ChatMessage> Redact(IReadOnlyList<ChatMessage> messages) => messages;

        public ValueTask<GuardrailVerdict> InspectRequestAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options,
            CancellationToken cancellationToken) => ValueTask.FromResult(GuardrailVerdict.Allow);

        public ValueTask<GuardrailVerdict> InspectResponseAsync(
            ChatResponse response,
            ChatOptions? options,
            CancellationToken cancellationToken) => ValueTask.FromResult(GuardrailVerdict.Allow);
    }

    /// <summary>A redactor that does not say what it redacts.</summary>
    private sealed class UnmarkedRedactor : IChatRequestRedactor
    {
        public IReadOnlyList<ChatMessage> Redact(IReadOnlyList<ChatMessage> messages) => messages;
    }
}
