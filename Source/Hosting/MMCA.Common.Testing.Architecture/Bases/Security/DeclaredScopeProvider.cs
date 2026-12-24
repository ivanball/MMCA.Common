namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// One concrete <c>IEntityScopeProvider&lt;TEntity, TId&gt;</c> and the contract it implements, matched by
/// full name so this package keeps no reference to the framework.
/// </summary>
/// <param name="Provider">The provider type.</param>
/// <param name="Contract">The closed provider interface.</param>
internal sealed record DeclaredScopeProvider(Type Provider, Type Contract)
{
    internal const string ContractFullName = "MMCA.Common.Application.UseCases.Crud.Scoping.IEntityScopeProvider`2";

    /// <summary>Gets the entity whose rows the provider scopes.</summary>
    internal Type Entity => Contract.GetGenericArguments()[0];

    /// <summary>Every concrete scope provider in the assemblies, once per scope contract it implements.</summary>
    /// <param name="assemblies">The assemblies to search.</param>
    /// <returns>The declared providers.</returns>
    internal static IEnumerable<DeclaredScopeProvider> In(IEnumerable<Assembly> assemblies) =>
        assemblies
            .Distinct()
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false })
            .SelectMany(type => type.GetInterfaces(), (provider, contract) => new DeclaredScopeProvider(provider, contract))
            .Where(declared => declared.Contract.IsGenericType
                && string.Equals(declared.Contract.GetGenericTypeDefinition().FullName, ContractFullName, StringComparison.Ordinal));
}
