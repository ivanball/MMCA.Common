using System.Reflection;
using AwesomeAssertions;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Testing.Registrations;

namespace MMCA.Common.Application.Tests.DependencyInjection;

/// <summary>
/// G5-1 differential at the level of the public registration calls: the framework's own
/// <c>ScanModuleApplicationServices</c> + <c>AddApplicationDecorators</c> + <c>AddApplicationProfiling</c>
/// against a verbatim Scrutor replica of the same three calls as they stood before Scrutor was
/// removed, over this test assembly (hundreds of handlers, mappers and validators). Passing before
/// the swap proves the replica is faithful; passing after it proves the swap changed nothing.
/// </summary>
public sealed class ApplicationPipelineDifferentialTests
{
    private static readonly Assembly ModuleAssembly = typeof(ApplicationPipelineDifferentialTests).Assembly;

    [Fact]
    public void FrameworkPipeline_RegistersTheSameGraphAsTheScrutorReplica()
    {
        var product = new ServiceCollection();
        product.AddApplication();
        product.ScanModuleApplicationServices(ModuleAssembly);
        product.AddQueryCaching(); // the replica predates the opt-in (G5-8), so it always decorated with the caching pair
        product.AddApplicationDecorators();
        product.AddApplicationProfiling();

        var oracle = new ServiceCollection();
        oracle.AddApplication();
        ScrutorScanModule(oracle, ModuleAssembly);
        ScrutorDecorators(oracle);

        Comparable(product).Should().Equal(
            Comparable(oracle),
            "replacing Scrutor must not change one registration, lifetime or decorator position");
    }

    // The seal and the query-caching opt-in are private marker types the replica cannot register;
    // they are the only lines that may differ, and VerifyDecoratorPipeline and QueryCachingOptInTests
    // cover them separately.
    private static List<string> Comparable(IServiceCollection services) =>
        [.. RegistrationGraphSnapshot.Capture(services).Where(IsComparable)];

    private static bool IsComparable(string line) =>
        !line.Contains("DecoratorPipelineSeal", StringComparison.Ordinal)
        && !line.Contains("QueryCachingOptIn", StringComparison.Ordinal);

    /// <summary>The pre-swap body of <c>ScanModuleApplicationServices</c>, verbatim.</summary>
    private static void ScrutorScanModule(IServiceCollection services, Assembly moduleAssembly)
    {
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IDomainEventHandler<>)))
            .AsImplementedInterfaces().WithSingletonLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IIntegrationEventHandler<>)))
            .AsImplementedInterfaces().WithSingletonLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityDTOMapper<,,>)))
            .AsSelfWithInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityDTOProjector<,,>)))
            .AsSelfWithInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityRequestMapper<,,>)))
            .AsSelfWithInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityUpdateApplier<,,>)))
            .AsSelfWithInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityUpdateCommandApplier<,,,>)))
            .AsSelfWithInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(ICommandHandler<,>)))
            .AsImplementedInterfaces().WithScopedLifetime());
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IQueryHandler<,>)))
            .AsImplementedInterfaces().WithScopedLifetime());

        // Not in the original three calls: scope providers joined the scan later (C4).
        services.Scan(scan => scan.FromAssemblies(moduleAssembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IEntityScopeProvider<,>)))
            .AsImplementedInterfaces().WithScopedLifetime());

        services.AddValidatorsFromAssembly(moduleAssembly);

        foreach (var commandType in moduleAssembly.GetTypes())
        {
            var requestInterface = commandType.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommandWithRequest<>));

            if (requestInterface is null)
                continue;

            var requestType = requestInterface.GetGenericArguments()[0];
            services.TryAddTransient(
                typeof(IValidator<>).MakeGenericType(commandType),
                typeof(CommandRequestValidator<,>).MakeGenericType(commandType, requestType));
        }
    }

    /// <summary>The pre-swap bodies of <c>AddApplicationDecorators</c> and <c>AddApplicationProfiling</c>, verbatim.</summary>
    private static void ScrutorDecorators(IServiceCollection services)
    {
        services.TryAddSingleton<IPermissionRegistry, UnconfiguredPermissionRegistry>();
        services.TryAddSingleton<IPermissionCatalog, UnconfiguredPermissionRegistry>();

        services.TryDecorate(typeof(ICommandHandler<,>), typeof(TransactionalCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(TimeoutCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(ValidatingCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(CachingCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(LoggingCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(AuthorizationCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(FeatureGateCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(ViewAsCommandDecorator<,>));

        services.TryDecorate(typeof(IQueryHandler<,>), typeof(TimeoutQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(ValidatingQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(CachingQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(LoggingQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(AuthorizationQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(FeatureGateQueryDecorator<,>));

        services.TryDecorate(typeof(ICommandHandler<,>), typeof(ProfilingCommandDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(ProfilingQueryDecorator<,>));
    }
}
