using System.Globalization;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.Registrations;

namespace MMCA.Common.Application.Tests.DependencyInjection;

/// <summary>
/// G5-1 differential: the framework's own scan and decorate helpers against Scrutor, which stays a
/// test-only oracle. Every case builds the same input twice, applies the operation through each
/// mechanism, and compares the registration graphs (<see cref="RegistrationGraphSnapshot"/>) and,
/// for decoration, the chains a REAL container resolves.
/// </summary>
public sealed class ServiceCollectionDecorationDifferentialTests
{
    private static readonly Type[] ScanTargets =
    [
        typeof(IDomainEventHandler<>),
        typeof(IIntegrationEventHandler<>),
        typeof(IEntityDTOMapper<,,>),
        typeof(IEntityDTOProjector<,,>),
        typeof(IEntityRequestMapper<,,>),
        typeof(IEntityUpdateApplier<,,>),
        typeof(IEntityUpdateCommandApplier<,,,>),
        typeof(ICommandHandler<,>),
        typeof(IQueryHandler<,>),
        typeof(IScanProbe<>),
        typeof(IScanProbe<int>),
        typeof(ProbeBase<>),
        typeof(IOtherProbe),
    ];

    private static readonly Assembly[] ScanAssemblies =
    [
        typeof(ServiceCollectionDecorationDifferentialTests).Assembly,
        typeof(ICommandHandler<,>).Assembly,
    ];

    [Fact]
    public void Scan_RegistersTheSameGraphAsScrutor_ForEveryTargetModeAndLifetime()
    {
        var mismatches = new List<string>();

        foreach (var assembly in ScanAssemblies)
        {
            foreach (var target in ScanTargets)
            {
                foreach (var mode in Enum.GetValues<ScanRegistration>())
                {
                    foreach (var lifetime in new[] { ServiceLifetime.Scoped, ServiceLifetime.Singleton })
                    {
                        var oracle = new ServiceCollection();
                        ScrutorScan(oracle, assembly, target, mode, lifetime);

                        var own = new ServiceCollection();
                        own.AddAssignableTypes(assembly, target, mode, lifetime);

                        var expected = RegistrationGraphSnapshot.Capture(oracle);
                        var actual = RegistrationGraphSnapshot.Capture(own);

                        if (!expected.SequenceEqual(actual))
                        {
                            mismatches.Add(
                                $"{assembly.GetName().Name} / {RegistrationGraphSnapshot.TypeName(target)} / {mode} / {lifetime}:"
                                + Environment.NewLine + "  only Scrutor: " + string.Join(" | ", expected.Except(actual))
                                + Environment.NewLine + "  only own:     " + string.Join(" | ", actual.Except(expected))
                                + Environment.NewLine + "  counts: " + expected.Count.ToString(CultureInfo.InvariantCulture) + " vs " + actual.Count.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                }
            }
        }

        mismatches.Should().BeEmpty("the framework scan must register exactly what Scrutor registered, in the same order");
    }

    [Fact]
    public void Scan_FindsTheEdgeShapes_ItIsMeantToFind()
    {
        var services = new ServiceCollection();
        services.AddAssignableTypes(
            typeof(ServiceCollectionDecorationDifferentialTests).Assembly,
            typeof(IScanProbe<>),
            ScanRegistration.ImplementedInterfaces,
            ServiceLifetime.Scoped);

        var implementations = services.Select(d => d.ImplementationType).Distinct().ToList();

        implementations.Should().Contain([
            typeof(PublicProbe), typeof(GenericProbe<>), typeof(DerivedProbe), typeof(RecordProbe),
            typeof(OuterProbes.NestedPublicProbe)]);
        implementations.Should().NotContain([typeof(AbstractProbe), typeof(InternalProbe)]);
    }

    [Fact]
    public void OpenGenericDecoration_ProducesTheSameGraphAndChainsAsScrutor()
    {
        static void Decorate(IServiceCollection services, bool own)
        {
            Type[] decorators =
            [
                typeof(InnerDecorationDecorator<,>),
                typeof(MiddleDecorationDecorator<,>),
                typeof(OuterDecorationDecorator<,>),
            ];

            foreach (var decorator in decorators)
            {
                var decorated = own
                    ? services.TryDecorateWith(typeof(ICommandHandler<,>), decorator)
                    : services.TryDecorate(typeof(ICommandHandler<,>), decorator);

                decorated.Should().BeTrue();
            }
        }

        AssertEquivalent(HandlerInput, Decorate);
    }

    [Fact]
    public void ClosedDecoration_ProducesTheSameGraphAndChainsAsScrutor()
    {
        static void Decorate(IServiceCollection services, bool own)
        {
            var first = own
                ? services.TryDecorateWith<IProbeService, ProbeDecorator>()
                : services.TryDecorate<IProbeService, ProbeDecorator>();
            var second = own
                ? services.TryDecorateWith<IProbeService, ProbeDecorator>()
                : services.TryDecorate<IProbeService, ProbeDecorator>();

            first.Should().BeTrue();
            second.Should().BeTrue();
        }

        AssertEquivalent(ProbeInput, Decorate);
    }

    [Fact]
    public void FactoryDecoration_ProducesTheSameGraphAndChainsAsScrutor()
    {
        static void Decorate(IServiceCollection services, bool own)
        {
            var decorated = own
                ? services.TryDecorateWith<IProbeService>((inner, _) => new ProbeFuncDecorator(inner, "func"))
                : services.TryDecorate<IProbeService>((inner, _) => new ProbeFuncDecorator(inner, "func"));

            decorated.Should().BeTrue();
        }

        AssertEquivalent(ProbeInput, Decorate);
    }

    [Fact]
    public void Decoration_OfAnUnregisteredService_ReportsFalse_AndDecorateThrows_LikeScrutor()
    {
        new ServiceCollection().TryDecorateWith<IProbeService, ProbeDecorator>().Should().BeFalse();
        new ServiceCollection().TryDecorate<IProbeService, ProbeDecorator>().Should().BeFalse();

        var own = () => new ServiceCollection().DecorateWith<IProbeService, ProbeDecorator>();
        var oracle = () => new ServiceCollection().Decorate<IProbeService, ProbeDecorator>();

        own.Should().Throw<InvalidOperationException>();
        oracle.Should().Throw<Exception>();
    }

    [Fact]
    public void Decoration_KeepsTheOriginalsLifetime_AndTheContainerOwnsTheWrappedInstance()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICommandHandler<DecorationPingA, Result>, DecorationPingAHandler>();
        services.TryDecorateWith(typeof(ICommandHandler<,>), typeof(OuterDecorationDecorator<,>));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();

        var first = scope.ServiceProvider.GetRequiredService<ICommandHandler<DecorationPingA, Result>>();
        var second = scope.ServiceProvider.GetRequiredService<ICommandHandler<DecorationPingA, Result>>();

        first.Should().BeSameAs(second, "the decorated registration keeps the original's scoped lifetime");
        services.Single(d => !d.IsKeyedService && d.ServiceType == typeof(ICommandHandler<DecorationPingA, Result>))
            .Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    private static void HandlerInput(IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<DecorationPingA, Result>, DecorationPingAHandler>();
        services.AddSingleton<ICommandHandler<DecorationPingB, Result>>(new DecorationPingBHandler());
        services.AddTransient<ICommandHandler<DecorationPingC, Result>>(_ => new DecorationPingCHandler());
        services.AddScoped<ICommandHandler<DecorationPingA, Result>, DecorationPingAHandler>();
        services.AddKeyedScoped<ICommandHandler<DecorationPingA, Result>, DecorationPingAHandler>("keyed");
        services.AddScoped(typeof(ICommandHandler<,>), typeof(OpenDecorationHandler<,>));
        services.AddSingleton<IProbeService, ProbeService>();
    }

    private static void ProbeInput(IServiceCollection services)
    {
        services.AddSingleton<IProbeService, ProbeService>();
        services.AddSingleton<IProbeService>(new ProbeService("instance"));
        services.AddScoped<IProbeService>(_ => new ProbeService("factory"));
        services.AddKeyedSingleton<IProbeService>("keyed", new ProbeService("keyed"));
        services.AddScoped<ICommandHandler<DecorationPingA, Result>, DecorationPingAHandler>();
    }

    private static void AssertEquivalent(Action<IServiceCollection> input, Action<IServiceCollection, bool> decorate)
    {
        var oracle = new ServiceCollection();
        input(oracle);
        decorate(oracle, false);

        var own = new ServiceCollection();
        input(own);
        decorate(own, true);

        RegistrationGraphSnapshot.Capture(own).Should().Equal(
            RegistrationGraphSnapshot.Capture(oracle),
            "the framework decoration must produce the registration graph Scrutor produced");

        ResolvedChains(own).Should().Equal(
            ResolvedChains(oracle),
            "a real container must resolve the same decorator chains, in the same order, for every registration");
    }

    /// <summary>
    /// Resolves every closed, non-keyed service type in a REAL container and describes each
    /// registration's chain (outermost first), so the comparison covers runtime behavior and not
    /// only the snapshot's reading of the descriptors.
    /// </summary>
    private static List<string> ResolvedChains(ServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var lines = new List<string>();
        foreach (var serviceType in services
            .Where(d => !d.IsKeyedService && !d.ServiceType.ContainsGenericParameters)
            .Select(d => d.ServiceType)
            .Distinct())
        {
            var all = scope.ServiceProvider.GetServices(serviceType);
            lines.AddRange(all.Select(instance => RegistrationGraphSnapshot.TypeName(serviceType) + " = " + Describe(instance!, serviceType)));
        }

        return lines;
    }

    private static string Describe(object instance, Type serviceType)
    {
        var chain = new List<string>();
        var current = instance;

        while (true)
        {
            chain.Add(current is IProbeService probe
                ? RegistrationGraphSnapshot.TypeName(current.GetType()) + ":" + probe.Name
                : RegistrationGraphSnapshot.TypeName(current.GetType()));

            var inner = current.GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Select(f => f.GetValue(current))
                .FirstOrDefault(v => v is not null && serviceType.IsInstanceOfType(v) && !ReferenceEquals(v, current));

            if (inner is null)
            {
                return string.Join(" -> ", chain);
            }

            current = inner;
        }
    }

    private static void ScrutorScan(
        IServiceCollection services,
        Assembly assembly,
        Type target,
        ScanRegistration mode,
        ServiceLifetime lifetime) =>
        services.Scan(scan =>
        {
            var classes = scan.FromAssemblies(assembly).AddClasses(c => c.AssignableTo(target));
            var registered = mode == ScanRegistration.ImplementedInterfaces
                ? classes.AsImplementedInterfaces()
                : classes.AsSelfWithInterfaces();
            registered.WithLifetime(lifetime);
        });
}
