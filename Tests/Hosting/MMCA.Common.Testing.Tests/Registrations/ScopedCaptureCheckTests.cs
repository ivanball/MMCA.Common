using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Testing.Registrations;
using Xunit;

namespace MMCA.Common.Testing.Tests.Registrations;

/// <summary>
/// Covers <see cref="ScopedCaptureCheck"/> and its place in <see cref="RegistrationGraphSnapshot"/>:
/// a singleton that ends up holding a scoped service is named together with that service, whichever
/// way the constructor reaches it, and nothing is reported for a registration that only might.
/// </summary>
public sealed class ScopedCaptureCheckTests
{
    // -- The shapes that capture --
    [Fact]
    public void DomainEventHandlerTakingAScopedService_IsNamedWithIt()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        ShouldName(services, nameof(UnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void EveryCapturingSingleton_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, SecondUnitOfWorkHandler>();

        ShouldName(services, nameof(UnitOfWorkHandler), nameof(IUnitOfWorkProbe));
        ShouldName(services, nameof(SecondUnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void ScopedServiceRegisteredAsAnOpenGeneric_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped(typeof(IRepositoryProbe<>), typeof(RepositoryProbe<>));
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, RepositoryHandler>();

        ShouldName(services, nameof(RepositoryHandler), "IRepositoryProbe");
    }

    [Fact]
    public void OpenGenericSingletonTakingAScopedService_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton(typeof(ICacheProbe<>), typeof(UnitOfWorkCache<>));

        ShouldName(services, "UnitOfWorkCache", nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void OpenGenericSingletonTakingAScopedOpenGeneric_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped(typeof(IRepositoryProbe<>), typeof(RepositoryProbe<>));
        services.AddSingleton(typeof(ICacheProbe<>), typeof(RepositoryCache<>));

        ShouldName(services, "RepositoryCache", "IRepositoryProbe");
    }

    [Fact]
    public void ScopedServiceInsideAnEnumerable_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped<IRuleProbe, ScopedRule>();
        services.AddSingleton<IRuleProbe, SingletonRule>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, RulesHandler>();

        // The last registration is a singleton, but an enumerable resolves every one of them.
        ShouldName(services, nameof(RulesHandler), nameof(IRuleProbe));
    }

    [Fact]
    public void ScopedServiceBehindAnotherSingleton_IsNamedForBoth()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<ILookupProbe, UnitOfWorkLookup>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, LookupHandler>();

        ShouldName(services, nameof(LookupHandler), nameof(IUnitOfWorkProbe));
        ShouldName(services, nameof(UnitOfWorkLookup), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void ScopedServiceBehindATransient_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddTransient<ILookupProbe, UnitOfWorkLookup>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, LookupHandler>();

        ShouldName(services, nameof(LookupHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void ScopedServiceBuiltByAFactory_IsNamed()
    {
        // How the scoped service is built is unknown; that it is scoped is stated.
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe>(_ => new UnitOfWorkProbe());
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        ShouldName(services, nameof(UnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void ScopedRegistrationThatReplacesASingleton_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        ShouldName(services, nameof(UnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void KeyedScopedService_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddKeyedScoped<IUnitOfWorkProbe, UnitOfWorkProbe>("orders");
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, KeyedUnitOfWorkHandler>();

        ShouldName(services, nameof(KeyedUnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void KeyedSingletonTakingAScopedService_IsNamed()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddKeyedSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>("orders");

        ShouldName(services, nameof(UnitOfWorkHandler), nameof(IUnitOfWorkProbe));
    }

    // -- The shapes that do not --
    [Fact]
    public void HandlerTakingAScopeFactoryOrTheProvider_Passes()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, ScopeFactoryHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty();
    }

    [Fact]
    public void ScopedHandlerTakingAScopedService_Passes()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddScoped<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty();
    }

    [Fact]
    public void SingletonBuiltByAFactoryOrGivenAsAnInstance_IsSkipped()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(_ => new UnitOfWorkHandler(new UnitOfWorkProbe()));
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(new SecondUnitOfWorkHandler(new UnitOfWorkProbe()));

        ScopedCaptureCheck.Find(services).Should().BeEmpty("what a factory resolves is not stated by the registration");
    }

    [Fact]
    public void SingletonReachedThroughAFactory_IsNotLookedInto()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<ILookupProbe>(_ => new UnitOfWorkLookup(new UnitOfWorkProbe()));
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, LookupHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty();
    }

    [Fact]
    public void SingletonRegistrationThatReplacesAScopedOne_Passes()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty("a constructor gets the last registration");
    }

    [Fact]
    public void KeyedSingletonBesideAScopedServiceOfTheSameType_Passes()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddKeyedSingleton<IUnitOfWorkProbe, UnitOfWorkProbe>("orders");
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, KeyedUnitOfWorkHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty("the handler asks for the keyed registration");
    }

    [Fact]
    public void ConstructorTheContainerCannotUse_IsNotRead()
    {
        // ILookupProbe is not registered, so the container builds the handler without either argument.
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, TwoConstructorHandler>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty();
    }

    [Fact]
    public void ConstructorTheContainerPrefers_IsRead()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<ILookupProbe>(_ => new UnitOfWorkLookup(new UnitOfWorkProbe()));
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, TwoConstructorHandler>();

        ShouldName(services, nameof(TwoConstructorHandler), nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void SingletonsThatDependOnEachOther_DoNotHangTheCheck()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CycleLeft>();
        services.AddSingleton<CycleRight>();

        ScopedCaptureCheck.Find(services).Should().BeEmpty();
    }

    [Fact]
    public void NullCollection_IsRejected()
    {
        var act = () => ScopedCaptureCheck.Find(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // -- The snapshot runs the check --
    [Theory]
    [InlineData(nameof(RegistrationGraphSnapshot.Capture))]
    [InlineData(nameof(RegistrationGraphSnapshot.CaptureText))]
    public void Snapshot_OfACollectionThatCaptures_FailsNamingTheHandlerAndTheService(string entryPoint)
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, UnitOfWorkHandler>();

        var act = () => string.Equals(entryPoint, nameof(RegistrationGraphSnapshot.Capture), StringComparison.Ordinal)
            ? string.Concat(RegistrationGraphSnapshot.Capture(services))
            : RegistrationGraphSnapshot.CaptureText(services);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(nameof(UnitOfWorkHandler)).And.Contain(nameof(IUnitOfWorkProbe));
    }

    [Fact]
    public void Snapshot_OfACleanCollection_StillDescribesEveryRegistration()
    {
        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWorkProbe, UnitOfWorkProbe>();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>, ScopeFactoryHandler>();

        RegistrationGraphSnapshot.Capture(services).Should().HaveCount(2);
    }

    private static void ShouldName(IServiceCollection services, string singleton, string scoped) =>
        ScopedCaptureCheck.Find(services)
            .Where(line => line.Contains(singleton, StringComparison.Ordinal) && line.Contains(scoped, StringComparison.Ordinal))
            .Should().NotBeEmpty("a finding must name the singleton {0} and the scoped {1}", singleton, scoped);
}
