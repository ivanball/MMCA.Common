using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace MMCA.Common.Testing.Registrations;

/// <summary>
/// The provider <see cref="RegistrationGraphSnapshot"/> evaluates mechanism factories against.
/// Keyed requests are answered from the collection's own keyed descriptors (that is how a decorated
/// factory reaches the registration it wraps); a concrete implementation registration is answered
/// with a test double of the service type that remembers the concrete type it stands for; every
/// other dependency is a test double, so a decorator activates without the host's infrastructure.
/// </summary>
internal sealed class LenientServiceProvider(IReadOnlyList<ServiceDescriptor> descriptors)
    : IKeyedServiceProvider, ISupportRequiredService, IServiceProviderIsKeyedService
{
    private readonly ConditionalWeakTable<object, string> _leaves = [];

    private readonly HashSet<Type> _selfRegistered =
    [
        .. descriptors
            .Where(d => !d.IsKeyedService && d.ImplementationType is not null && d.ImplementationType == d.ServiceType)
            .Select(d => d.ServiceType),
    ];

    private object? _lastSelfResolved;

    /// <summary>Gets the keyed descriptors a decorated factory resolved, which the snapshot omits.</summary>
    public HashSet<ServiceDescriptor> ConsumedKeyed { get; } = [with(ReferenceEqualityComparer.Instance)];

    /// <summary>
    /// Evaluates one mechanism factory and describes the result: the type it forwards to, or the
    /// decorator chain it builds (outermost first, ending at the concrete implementation).
    /// </summary>
    /// <param name="descriptor">A non-keyed descriptor with an implementation factory.</param>
    /// <returns>The description, e.g. <c>chain A -&gt; B -&gt; Concrete</c> or <c>forward Concrete</c>.</returns>
    public string Evaluate(ServiceDescriptor descriptor)
    {
        _lastSelfResolved = null;

        object? result;
        try
        {
            result = descriptor.ImplementationFactory!(this);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidCastException
            or MissingMethodException or TargetInvocationException or NotSupportedException)
        {
            return "unresolvable " + ex.GetType().Name;
        }

        if (result is null)
        {
            return "null";
        }

        if (_lastSelfResolved is not null && ReferenceEquals(result, _lastSelfResolved))
        {
            return "forward " + RegistrationGraphSnapshot.TypeName(result.GetType());
        }

        return "chain " + string.Join(" -> ", Unwrap(result, descriptor.ServiceType));
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceType == typeof(IServiceProvider) || serviceType == typeof(IKeyedServiceProvider)
            || serviceType == typeof(IServiceProviderIsService) || serviceType == typeof(IServiceProviderIsKeyedService))
        {
            return this;
        }

        if (_selfRegistered.Contains(serviceType))
        {
            var self = Activate(serviceType);
            _lastSelfResolved = self;
            return self;
        }

        return Double(serviceType);
    }

    /// <inheritdoc />
    public object GetRequiredService(Type serviceType) =>
        GetService(serviceType) ?? throw new InvalidOperationException("No double for " + serviceType);

    /// <inheritdoc />
    public object? GetKeyedService(Type serviceType, object? serviceKey)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        var keyed = descriptors.LastOrDefault(d =>
            d.IsKeyedService && d.ServiceType == serviceType && Equals(d.ServiceKey, serviceKey));

        if (keyed is null)
        {
            return Double(serviceType);
        }

        ConsumedKeyed.Add(keyed);

        if (keyed.KeyedImplementationInstance is { } instance)
        {
            _leaves.AddOrUpdate(instance, RegistrationGraphSnapshot.TypeName(instance.GetType()));
            return instance;
        }

        if (keyed.KeyedImplementationType is { } implementation)
        {
            return Leaf(serviceType, implementation);
        }

        // A factory the mechanism wrote is the next decorator down, so it is evaluated; an application
        // factory is the original registration, which may need real infrastructure, so it is the leaf.
        var factory = keyed.KeyedImplementationFactory!;
        return RegistrationGraphSnapshot.IsMechanismFactory(factory) && !WrapsOnlyApplicationFactories(factory)
            ? factory(this, serviceKey)
            : Leaf(serviceType, label: "factory");
    }

    /// <inheritdoc />
    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
        GetKeyedService(serviceType, serviceKey) ?? throw new InvalidOperationException("No double for " + serviceType);

    /// <inheritdoc />
    public bool IsService(Type serviceType) => CanDouble(serviceType) || _selfRegistered.Contains(serviceType);

    /// <inheritdoc />
    public bool IsKeyedService(Type serviceType, object? serviceKey) => IsService(serviceType);

    /// <summary>
    /// Whether a mechanism-written keyed copy merely re-keys an application factory (the original
    /// registration): every delegate it captured is application code.
    /// </summary>
    private static bool WrapsOnlyApplicationFactories(Delegate factory)
    {
        if (factory.Target is null)
        {
            return false;
        }

        var captured = factory.Target.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(field => field.GetValue(factory.Target))
            .OfType<Delegate>()
            .ToList();

        return captured.Count > 0 && captured.TrueForAll(inner => !RegistrationGraphSnapshot.IsMechanismFactory(inner));
    }

    private static bool CanDouble(Type type) =>
        type.IsInterface
        || IsUnsealedClass(type)
        || IsEnumerable(type);

    private static bool IsUnsealedClass(Type type) => type.IsClass && !type.IsSealed && type != typeof(string);

    private static bool IsEnumerable(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);

    private static object? Double(Type type)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ILogger<>))
        {
            return Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(type.GetGenericArguments()));
        }

        if (type == typeof(ILogger))
        {
            return NullLogger.Instance;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IOptions<>)
            && type.GetGenericArguments()[0].GetConstructor(Type.EmptyTypes) is not null)
        {
            var value = Activator.CreateInstance(type.GetGenericArguments()[0]);
            return Activator.CreateInstance(typeof(OptionsWrapper<>).MakeGenericType(type.GetGenericArguments()), value);
        }

        if (IsEnumerable(type))
        {
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        }

        if (type.IsInterface || IsUnsealedClass(type))
        {
            try
            {
                var mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(type))!;
                mock.DefaultValue = DefaultValue.Mock;
                return mock.Object;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or TargetInvocationException)
            {
                return null;
            }
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private object Activate(Type concrete) => ActivatorUtilities.CreateInstance(this, concrete);

    private object Leaf(Type serviceType, Type implementation)
    {
        var leaf = Double(serviceType) ?? Activate(implementation);
        _leaves.AddOrUpdate(leaf, RegistrationGraphSnapshot.TypeName(implementation));
        return leaf;
    }

    private object Leaf(Type serviceType, string label)
    {
        var leaf = Double(serviceType) ?? new object();
        _leaves.AddOrUpdate(leaf, label);
        return leaf;
    }

    private List<string> Unwrap(object outermost, Type serviceType)
    {
        var chain = new List<string>();
        var current = outermost;
        var guard = 0;

        while (guard++ < 64)
        {
            if (_leaves.TryGetValue(current, out var leafLabel))
            {
                chain.Add(leafLabel);
                return chain;
            }

            chain.Add(RegistrationGraphSnapshot.TypeName(current.GetType()));

            var inner = InstanceFields(current.GetType())
                .Select(field => field.GetValue(current))
                .FirstOrDefault(value => value is not null && serviceType.IsInstanceOfType(value) && !ReferenceEquals(value, current));

            if (inner is null)
            {
                return chain;
            }

            current = inner;
        }

        return chain;
    }

    private static IEnumerable<FieldInfo> InstanceFields(Type type)
    {
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                yield return field;
            }
        }
    }
}
