using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.Testing.Registrations;

/// <summary>
/// Reads from a list of descriptors which registrations a constructor would be given, by the
/// container's own rules: the last registration of a service wins, a closed registration wins over an
/// open generic one, an enumerable takes every registration, a key selects among the keyed ones, and
/// the longest constructor whose parameters are all available is the one called.
/// </summary>
/// <param name="descriptors">The registrations, in order.</param>
internal sealed class ConstructorGraph(IReadOnlyList<ServiceDescriptor> descriptors)
{
    /// <summary>The services the container provides itself, whatever is registered.</summary>
    private static readonly HashSet<Type> ContainerServices =
    [
        typeof(IServiceProvider),
        typeof(IServiceScopeFactory),
        typeof(IServiceProviderIsService),
        typeof(IServiceProviderIsKeyedService),
    ];

    private readonly ILookup<(Type ServiceType, object? Key), ServiceDescriptor> _byService =
        descriptors.ToLookup(descriptor => (descriptor.ServiceType, descriptor.ServiceKey));

    /// <summary>The registration a descriptor states, an open generic one left open.</summary>
    /// <param name="descriptor">One of the descriptors of this graph.</param>
    /// <returns>The registration.</returns>
    public static Registration Root(ServiceDescriptor descriptor) =>
        new(descriptor, ImplementationTypeOf(descriptor), descriptor.ServiceKey);

    /// <summary>
    /// The registrations the container passes to the constructor of <paramref name="registration"/>.
    /// Empty for a factory or an instance: what those use is not stated by the registration.
    /// </summary>
    /// <param name="registration">The registration to look into.</param>
    /// <returns>The registrations behind its constructor parameters, in parameter order.</returns>
    public IEnumerable<Registration> DependenciesOf(Registration registration)
    {
        if (registration.Implementation is not { } implementation)
        {
            return [];
        }

        return ConstructorOf(implementation, registration.Key)?.GetParameters()
            .Select(parameter => RequestOf(parameter, registration.Key))
            .OfType<(Type ServiceType, object? Key)>()
            .SelectMany(request => Resolve(request.ServiceType, request.Key)) ?? [];
    }

    /// <summary>
    /// The only constructor, or the longest one whose parameters are all available; null when the
    /// container can use none of several.
    /// </summary>
    private ConstructorInfo? ConstructorOf(Type implementation, object? key)
    {
        var constructors = implementation.GetConstructors();
        return constructors.Length == 1
            ? constructors[0]
            : constructors
                .OrderByDescending(constructor => constructor.GetParameters().Length)
                .FirstOrDefault(constructor => constructor.GetParameters().All(parameter => IsAvailable(parameter, key)));
    }

    private bool IsAvailable(ParameterInfo parameter, object? key) =>
        parameter.HasDefaultValue
        || RequestOf(parameter, key) is not { } request
        || IsContainerService(request.ServiceType, request.Key)
        || IsEnumerable(request.ServiceType)
        || Find(request.ServiceType, request.Key) is not null;

    /// <summary>What the container looks up for a parameter; null when it passes the service key itself.</summary>
    private static (Type ServiceType, object? Key)? RequestOf(ParameterInfo parameter, object? key)
    {
        if (key is not null && parameter.IsDefined(typeof(ServiceKeyAttribute), inherit: true))
        {
            return null;
        }

        var requestedKey = parameter.GetCustomAttribute<FromKeyedServicesAttribute>() switch
        {
            { LookupMode: ServiceKeyLookupMode.InheritKey } => key,
            { } keyed => keyed.Key,
            null => null,
        };

        return (parameter.ParameterType, requestedKey);
    }

    private IEnumerable<Registration> Resolve(Type serviceType, object? key)
    {
        if (IsContainerService(serviceType, key))
        {
            return [];
        }

        if (Find(serviceType, key) is { } descriptor)
        {
            return Close(descriptor, serviceType, key) is { } single ? [single] : [];
        }

        return IsEnumerable(serviceType) ? ResolveEvery(serviceType.GenericTypeArguments[0], key) : [];
    }

    /// <summary>The descriptor a single request gets: closed before open, its own key before any key.</summary>
    private ServiceDescriptor? Find(Type serviceType, object? key)
    {
        var found = FindByKey(serviceType, key);
        return found is null && serviceType.IsConstructedGenericType
            ? FindByKey(serviceType.GetGenericTypeDefinition(), key)
            : found;
    }

    private ServiceDescriptor? FindByKey(Type serviceType, object? key) =>
        _byService[(serviceType, key)].LastOrDefault()
        ?? (key is null ? null : _byService[(serviceType, KeyedService.AnyKey)].LastOrDefault());

    /// <summary>Every registration of an enumerable's item. An open generic one that does not fit is left out.</summary>
    private IEnumerable<Registration> ResolveEvery(Type itemType, object? key)
    {
        var definition = itemType.IsConstructedGenericType ? itemType.GetGenericTypeDefinition() : itemType;

        return descriptors
            .Where(descriptor => (descriptor.ServiceType == itemType || descriptor.ServiceType == definition)
                && IsAskedFor(descriptor, key))
            .Select(descriptor => Close(descriptor, itemType, descriptor.ServiceKey))
            .OfType<Registration>();
    }

    /// <summary>Whether an enumerable asked for with a key takes the registration. Any key takes every keyed one.</summary>
    private static bool IsAskedFor(ServiceDescriptor descriptor, object? key) =>
        ReferenceEquals(key, KeyedService.AnyKey)
            ? descriptor.IsKeyedService && !ReferenceEquals(descriptor.ServiceKey, KeyedService.AnyKey)
            : Equals(descriptor.ServiceKey, key);

    /// <summary>
    /// The registration with an open generic implementation closed over the requested arguments; null
    /// when they break its constraints. An implementation asked for with the type parameter of an open
    /// generic singleton stays open where the constraints cannot be decided yet.
    /// </summary>
    private static Registration? Close(ServiceDescriptor descriptor, Type serviceType, object? key)
    {
        var implementation = ImplementationTypeOf(descriptor);
        if (implementation is not { IsGenericTypeDefinition: true } || !serviceType.IsConstructedGenericType)
        {
            return new Registration(descriptor, implementation, key);
        }

        try
        {
            return new Registration(descriptor, implementation.MakeGenericType(serviceType.GenericTypeArguments), key);
        }
        catch (ArgumentException)
        {
            return serviceType.ContainsGenericParameters ? new Registration(descriptor, implementation, key) : null;
        }
    }

    private static Type? ImplementationTypeOf(ServiceDescriptor descriptor) =>
        descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType;

    private static bool IsContainerService(Type serviceType, object? key) =>
        key is null && ContainerServices.Contains(serviceType);

    private static bool IsEnumerable(Type serviceType) =>
        serviceType.IsConstructedGenericType && serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>);

    /// <summary>One registration as a request reaches it.</summary>
    /// <param name="Descriptor">The descriptor.</param>
    /// <param name="Implementation">The type the container constructs; null for a factory or an instance.</param>
    /// <param name="Key">The key it was asked for with, or null.</param>
    internal sealed record Registration(ServiceDescriptor Descriptor, Type? Implementation, object? Key)
    {
        /// <summary>The service type, with the implementation when the registration states it.</summary>
        /// <returns>For example <c>App.ILookup (App.Lookup)</c>.</returns>
        public string Describe()
        {
            var service = RegistrationGraphSnapshot.TypeName(Descriptor.ServiceType);
            return Implementation is null || Implementation == Descriptor.ServiceType
                ? service
                : $"{service} ({RegistrationGraphSnapshot.TypeName(Implementation)})";
        }
    }
}
