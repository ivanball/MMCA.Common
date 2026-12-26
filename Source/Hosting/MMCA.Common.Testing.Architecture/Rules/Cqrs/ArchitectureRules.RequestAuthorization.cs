namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    // Matched by full name, like the other CQRS rules: this package takes no framework reference.
    private const string RequiresPermissionMarkerFullName = "MMCA.Common.Application.UseCases.Markers.IRequiresPermission";
    private const string AuthorizationNotRequiredAttributeFullName = "MMCA.Common.Application.UseCases.Markers.AuthorizationNotRequiredAttribute";

    /// <summary>
    /// Every concrete command and query declares its authorization (STRIDE-E-001): it implements
    /// <c>IRequiresPermission</c>, which the authorization decorators enforce on every hop, or it carries
    /// <c>[AuthorizationNotRequired("reason")]</c>, which records that it is deliberately open. A request
    /// with neither runs for any caller the hop admits, and only an HTTP endpoint adds a check of its own.
    /// Declaring both is a contradiction (the permission is enforced and the open mark is a lie), and an
    /// empty reason is no review.
    /// </summary>
    /// <param name="assemblies">The assemblies whose requests are scanned.</param>
    /// <param name="reviewedUndeclared">Requests reviewed as undeclared, by <c>FullName</c>; they may only lack both declarations.</param>
    public static void RequestsDeclareAuthorization(IEnumerable<Assembly> assemblies, IReadOnlyCollection<string>? reviewedUndeclared = null)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        var reviewed = reviewedUndeclared ?? [];
        var violations = CqrsRequestTypes(assemblies)
            .Select(request => (Request: request, Problem: AuthorizationDeclarationProblem(request)))
            .Where(result => result.Problem is not null
                && !(result.Problem == UndeclaredAuthorizationProblem && reviewed.Contains(result.Request.FullName, StringComparer.Ordinal)))
            .Select(result => $"  - {result.Request.FullName} {result.Problem}")
            .Order(StringComparer.Ordinal);

        ArchitectureAssert.NoViolations(violations,
            "every command and query must declare its authorization: implement IRequiresPermission, or mark it [AuthorizationNotRequired(\"reason\")] when it is deliberately open to any caller");
    }

    /// <summary>
    /// The concrete commands and queries in <paramref name="assemblies"/>: every non-abstract, closed type
    /// implementing <c>ICommand&lt;TResult&gt;</c> or <c>IQuery&lt;TResult&gt;</c>, plus the request type of
    /// every closed <c>ICommandHandler&lt;TCommand, TResult&gt;</c> or <c>IQueryHandler&lt;TQuery, TResult&gt;</c>
    /// a class there implements (all matched by full name), an abstract handler base included: a package
    /// that ships only the base ships the request too. The result-type marker is optional, so a request
    /// without it is still found through its handler, wherever the request type is declared.
    /// </summary>
    /// <param name="assemblies">The assemblies to scan.</param>
    /// <returns>The request types, distinct.</returns>
    public static IEnumerable<Type> CqrsRequestTypes(IEnumerable<Assembly> assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        var types = assemblies
            .Distinct()
            .SelectMany(assembly => assembly.LoadableTypes)
            .ToList();

        var marked = types.Where(type => IsConcreteClosedType(type) && type.GetInterfaces().Any(IsCqrsContractMarker));
        var handled = types
            .Where(type => !type.IsInterface)
            .SelectMany(type => type.GetInterfaces())
            .Where(contract => contract.IsGenericType
                && contract.GetGenericTypeDefinition().FullName is CommandHandlerInterfaceFullName or QueryHandlerInterfaceFullName)
            .Select(contract => contract.GetGenericArguments()[0])
            .Where(IsConcreteClosedType);

        return marked.Concat(handled).Distinct();
    }

    private static bool IsConcreteClosedType(Type type) =>
        type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false };

    /// <summary>
    /// What is wrong with <paramref name="request"/>'s authorization declaration, or null when it declares
    /// exactly one of <c>IRequiresPermission</c> or a reasoned <c>[AuthorizationNotRequired]</c>.
    /// </summary>
    /// <param name="request">A command or query type.</param>
    /// <returns>The problem, phrased to follow the type name, or null.</returns>
    public static string? AuthorizationDeclarationProblem(Type request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requiresPermission = request.GetInterfaces()
            .Any(contract => string.Equals(contract.FullName, RequiresPermissionMarkerFullName, StringComparison.Ordinal));
        var openMark = request.GetCustomAttributes(inherit: true)
            .FirstOrDefault(attribute => string.Equals(attribute.GetType().FullName, AuthorizationNotRequiredAttributeFullName, StringComparison.Ordinal));

        return (requiresPermission, openMark) switch
        {
            (false, null) => UndeclaredAuthorizationProblem,
            (true, not null) => "declares both IRequiresPermission and [AuthorizationNotRequired]",
            (false, _) when string.IsNullOrWhiteSpace(openMark.GetType().GetProperty("Reason")?.GetValue(openMark) as string) =>
                "carries [AuthorizationNotRequired] with no reason",
            _ => null,
        };
    }

    /// <summary>The problem <see cref="AuthorizationDeclarationProblem"/> reports for a request with neither declaration.</summary>
    public const string UndeclaredAuthorizationProblem = "declares neither IRequiresPermission nor [AuthorizationNotRequired]";
}
