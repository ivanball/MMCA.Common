using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.DependencyInjection;

/// <summary>How <see cref="ServiceCollectionDecoration.AddAssignableTypes"/> registers each type it finds.</summary>
internal enum ScanRegistration
{
    /// <summary>One registration per implemented interface, each mapping to the class.</summary>
    ImplementedInterfaces,

    /// <summary>
    /// The class registered as itself, plus one registration per implemented interface that forwards
    /// to that self registration, so every interface resolves the same instance within its lifetime.
    /// </summary>
    SelfWithInterfaces,
}

/// <summary>
/// The framework's own assembly scanning and decoration over <see cref="IServiceCollection"/>, with
/// no third-party dependency. One internal source file, linked into each framework project that
/// registers by scan or decorates a service.
/// </summary>
/// <remarks>
/// <para>
/// <b>Decoration.</b> Decorating a registration moves the original to a private keyed copy (same
/// lifetime, so the container still owns its creation and disposal) and replaces it in place with a
/// factory that activates the decorator over that copy. The registration's position is unchanged,
/// so "last registration wins" and <c>IEnumerable&lt;T&gt;</c> order are preserved. Decorating again
/// wraps the previous decorator, so the decorator applied LAST is the OUTERMOST at runtime.
/// </para>
/// <para>
/// <b>Open generics.</b> An open generic service type decorates every CLOSED registration of it,
/// closing the decorator over that registration's type arguments. An open generic registration
/// (<c>AddScoped(typeof(IHandler&lt;,&gt;), typeof(Handler&lt;,&gt;))</c>) cannot be wrapped, because
/// the container has no open generic factories; it is left untouched, and the CQRS pipeline's
/// <c>VerifyDecoratorPipeline</c> reports it rather than letting it run undecorated.
/// </para>
/// <para>
/// <b>Scanning.</b> A scan considers every public, non-abstract, non-compiler-generated class of the
/// assembly (nested public classes included) that is assignable to the given type, where an open
/// generic target matches any closed implementation of it on the class or its base types.
/// Registrations are appended, never de-duplicated.
/// </para>
/// </remarks>
internal static class ServiceCollectionDecoration
{
    /// <summary>
    /// Registers every public concrete class of <paramref name="assembly"/> assignable to
    /// <paramref name="assignableTo"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The assembly to scan.</param>
    /// <param name="assignableTo">The base type or interface; may be an open generic definition.</param>
    /// <param name="registration">Which service types each class is registered under.</param>
    /// <param name="lifetime">The lifetime of every registration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddAssignableTypes(
        this IServiceCollection services,
        Assembly assembly,
        Type assignableTo,
        ScanRegistration registration,
        ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(assignableTo);

        var types = assembly.DefinedTypes
            .Select(t => t.AsType())
            .Where(type => IsScannableClass(type) && IsAssignableTo(type, assignableTo))
            .ToList();

        if (registration == ScanRegistration.SelfWithInterfaces)
        {
            // Two passes, every self registration before any interface: the order a consumer's
            // IEnumerable<T> and last-registration-wins resolution has always seen.
            foreach (var type in types)
            {
                services.Add(new ServiceDescriptor(type, type, lifetime));
            }

            // An open generic class gets its self registration only: a forwarding factory cannot be
            // open, so its interfaces are not registered in this mode.
            foreach (var type in types.Where(type => !type.IsGenericTypeDefinition))
            {
                foreach (var serviceType in ServiceInterfaces(type))
                {
                    services.Add(new ServiceDescriptor(serviceType, ForwardTo(type), lifetime));
                }
            }

            return services;
        }

        foreach (var type in types)
        {
            foreach (var serviceType in ServiceInterfaces(type))
            {
                services.Add(new ServiceDescriptor(serviceType, type, lifetime));
            }
        }

        return services;
    }

    /// <summary>
    /// Wraps every registration of <paramref name="serviceType"/> in <paramref name="decoratorType"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceType">The service type; an open generic definition decorates each closed registration.</param>
    /// <param name="decoratorType">The decorator; an open generic definition is closed per registration.</param>
    /// <returns><see langword="true"/> when at least one registration was decorated.</returns>
    public static bool TryDecorateWith(this IServiceCollection services, Type serviceType, Type decoratorType)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(serviceType);
        ArgumentNullException.ThrowIfNull(decoratorType);

        return DecorateEach(services, serviceType, closedService =>
        {
            var closedDecorator = decoratorType.IsGenericTypeDefinition
                ? decoratorType.MakeGenericType(closedService.GenericTypeArguments)
                : decoratorType;

            return (provider, inner) => ActivatorUtilities.CreateInstance(provider, closedDecorator, inner);
        });
    }

    /// <summary>Wraps every registration of <typeparamref name="TService"/> in <typeparamref name="TDecorator"/>.</summary>
    /// <typeparam name="TService">The service type.</typeparam>
    /// <typeparam name="TDecorator">The decorator, activated with the wrapped instance as a constructor argument.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns><see langword="true"/> when at least one registration was decorated.</returns>
    public static bool TryDecorateWith<TService, TDecorator>(this IServiceCollection services)
        where TDecorator : TService =>
        services.TryDecorateWith(typeof(TService), typeof(TDecorator));

    /// <summary>Wraps every registration of <typeparamref name="TService"/> with a factory.</summary>
    /// <typeparam name="TService">The service type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="decorator">Builds the decorator from the wrapped instance and the scope's provider.</param>
    /// <returns><see langword="true"/> when at least one registration was decorated.</returns>
    public static bool TryDecorateWith<TService>(
        this IServiceCollection services,
        Func<TService, IServiceProvider, TService> decorator)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(decorator);

        return DecorateEach(services, typeof(TService), _ =>
            (provider, inner) => decorator((TService)inner, provider));
    }

    /// <summary>
    /// Wraps every registration of <typeparamref name="TService"/> in <typeparamref name="TDecorator"/>,
    /// and throws when there is none.
    /// </summary>
    /// <typeparam name="TService">The service type.</typeparam>
    /// <typeparam name="TDecorator">The decorator.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="InvalidOperationException">No <typeparamref name="TService"/> is registered.</exception>
    public static IServiceCollection DecorateWith<TService, TDecorator>(this IServiceCollection services)
        where TDecorator : TService
    {
        if (!services.TryDecorateWith<TService, TDecorator>())
        {
            throw new InvalidOperationException(
                $"Cannot decorate {typeof(TService).FullName} with {typeof(TDecorator).FullName}: no registration of "
                + $"{typeof(TService).Name} exists yet. Register the service before decorating it.");
        }

        return services;
    }

    private static bool DecorateEach(
        IServiceCollection services,
        Type serviceType,
        Func<Type, Func<IServiceProvider, object, object>> activatorFor)
    {
        var matches = new List<int>();
        for (var index = 0; index < services.Count; index++)
        {
            if (Matches(services[index], serviceType))
            {
                matches.Add(index);
            }
        }

        foreach (var index in matches)
        {
            var original = services[index];
            var closedService = original.ServiceType;
            var key = new DecorationKey(closedService);
            var activate = activatorFor(closedService);

            services.Add(AsKeyed(original, key));
            services[index] = new ServiceDescriptor(
                closedService,
                provider => activate(provider, provider.GetRequiredKeyedService(closedService, key)),
                original.Lifetime);
        }

        return matches.Count > 0;
    }

    private static bool Matches(ServiceDescriptor descriptor, Type serviceType)
    {
        if (descriptor.IsKeyedService)
        {
            return false;
        }

        if (!serviceType.IsGenericTypeDefinition)
        {
            return descriptor.ServiceType == serviceType;
        }

        return descriptor.ServiceType.IsGenericType
            && !descriptor.ServiceType.ContainsGenericParameters
            && descriptor.ServiceType.GetGenericTypeDefinition() == serviceType;
    }

    private static ServiceDescriptor AsKeyed(ServiceDescriptor original, DecorationKey key)
    {
        if (original.ImplementationType is { } implementation)
        {
            return new ServiceDescriptor(original.ServiceType, key, implementation, original.Lifetime);
        }

        if (original.ImplementationInstance is { } instance)
        {
            return new ServiceDescriptor(original.ServiceType, key, instance);
        }

        var factory = original.ImplementationFactory!;
        return new ServiceDescriptor(original.ServiceType, key, (provider, _) => factory(provider), original.Lifetime);
    }

    private static IEnumerable<Type> ServiceInterfaces(Type type) =>
        type.GetInterfaces()
            .Where(i => HasMatchingGenericArity(i, type))
            .Select(i => RegistrationType(i, type));

    private static Func<IServiceProvider, object> ForwardTo(Type self) =>
        provider => provider.GetRequiredService(self);

    private static bool IsScannableClass(Type type) =>
        !type.IsSpecialName
        && type.IsClass
        && !type.IsAbstract
        && !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: true)
        && (type.IsPublic || type.IsNestedPublic);

    private static bool IsAssignableTo(Type type, Type target)
    {
        if (!target.IsGenericTypeDefinition)
        {
            return target.IsAssignableFrom(type);
        }

        if (type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == target))
        {
            return true;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == target)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMatchingGenericArity(Type serviceInterface, Type type)
    {
        if (!type.IsGenericTypeDefinition)
        {
            return true;
        }

        return serviceInterface.IsGenericType
            && (!serviceInterface.ContainsGenericParameters
                || serviceInterface.GetGenericArguments().Length == type.GetGenericArguments().Length);
    }

    private static Type RegistrationType(Type serviceInterface, Type type) =>
        type.IsGenericTypeDefinition && serviceInterface.IsGenericType
            ? serviceInterface.GetGenericTypeDefinition()
            : serviceInterface;

    /// <summary>
    /// The private key a decorated registration's original lives under. A fresh instance per
    /// decoration, so stacked decorators each reach exactly the registration they wrapped.
    /// </summary>
    /// <param name="ServiceType">The decorated (closed) service type, kept for diagnostics.</param>
    private sealed record DecorationKey(Type ServiceType)
    {
        public bool Equals(DecorationKey? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
}
