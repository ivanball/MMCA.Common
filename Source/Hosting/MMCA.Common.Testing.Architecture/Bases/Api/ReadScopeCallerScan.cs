using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// The caller-read scan behind <see cref="EntityReadScopeDeclarationTestsBase"/>: whether a read-scope
/// override reads the caller, judged from the compiled IL with the <see cref="MetadataModule"/> reader
/// (nothing is executed). The walk starts at the override and reads every instruction of every method it
/// reaches:
/// <list type="bullet">
/// <item>a call, a delegate (<c>ldftn</c>) or a member token (<c>ldtoken</c>, which is how an expression
/// tree names a member) that lands on a method of the controller's own types is followed, at any depth,
/// each method once; the own types are the controller and its base types below <c>EntityControllerBase</c>,
/// and a call on one of them is matched by name and parameter count over all of them, so a virtual or
/// abstract helper reaches its override;</item>
/// <item>compiler-generated code counts as the code that wrote it: a lambda or local function body is
/// followed through its method like any call, and an async or iterator state machine nested in an own
/// type is followed whole (every method of it) as soon as a reached body touches it;</item>
/// <item>a method of <c>EntityControllerBase</c> or of any other type is never followed, so a call to the
/// base hook reads nothing.</item>
/// </list>
/// The walk stops with a caller read at the first instruction that names a caller source: a call,
/// delegate or member token whose declaring type, or whose <c>Type.Member</c>, is a source (a generic
/// type counts by its definition or any type argument); a type token or a method type argument naming a
/// source type; or a field of an own type whose declared type is, derives from or implements a source
/// type (an injected service held in a field or a captured primary-constructor parameter).
/// </summary>
internal sealed class ReadScopeCallerScan
{
    private const string StateMachineStepName = "MoveNext";

    private const BindingFlags DeclaredFields =
        BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private readonly HashSet<string> _sources;
    private readonly Dictionary<string, MetadataType> _ownTypes = [with(StringComparer.Ordinal)];
    private readonly List<MetadataType> _handWrittenTypes = [];
    private readonly Dictionary<string, Type> _runtimeTypes = [with(StringComparer.Ordinal)];

    private ReadScopeCallerScan(IEnumerable<Type> ownTypes, IReadOnlyCollection<string> callerSources)
    {
        _sources = callerSources.Select(MetadataName).ToHashSet(StringComparer.Ordinal);

        foreach (var type in ownTypes.Select(Definition))
        {
            AddRuntime(type);
            if (MetadataTypeOf(type) is { } metadata)
            {
                _handWrittenTypes.Add(metadata);
                AddOwn(metadata);
            }
        }
    }

    /// <summary>
    /// Whether the hook override reads the caller. An override the reader cannot open (an assembly with
    /// no file on disk) is judged as reading it, so the scan never reports what it could not read.
    /// </summary>
    /// <param name="hook">The most derived implementation of a read-scope hook.</param>
    /// <param name="ownTypes">The controller and its base types below <c>EntityControllerBase</c>.</param>
    /// <param name="callerSources">Type full names, or <c>Type.Member</c>, whose use reads the caller.</param>
    internal static bool ReadsTheCaller(MethodInfo hook, IEnumerable<Type> ownTypes, IReadOnlyCollection<string> callerSources)
    {
        var scan = new ReadScopeCallerScan(ownTypes, callerSources);
        var start = scan.MethodOf(hook);
        return start is null || scan.Reaches(start);
    }

    /// <summary>A type full name in metadata spelling: nested types separated by <c>/</c>.</summary>
    private static string MetadataName(string fullName) => fullName.Replace('+', '/');

    /// <summary>The generic definition of a generic type, else the type itself.</summary>
    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    /// <summary>A member name as a source entry spells it: a property accessor reads as the property.</summary>
    private static string MemberName(string methodName) =>
        methodName.StartsWith("get_", StringComparison.Ordinal) || methodName.StartsWith("set_", StringComparison.Ordinal)
            ? methodName[4..]
            : methodName;

    /// <summary>The metadata definition of a runtime type, or null when its assembly has no file on disk.</summary>
    private static MetadataType? MetadataTypeOf(Type type)
    {
        var location = type.Assembly.Location;
        if (string.IsNullOrEmpty(location) || !File.Exists(location) || type.FullName is not { } fullName)
        {
            return null;
        }

        return MetadataModule.Load(location).Types
            .FirstOrDefault(candidate => string.Equals(candidate.ReflectionFullName, fullName, StringComparison.Ordinal));
    }

    /// <summary>The type, its base types and every interface it implements.</summary>
    private static IEnumerable<Type> SelfAndAncestors(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }

        foreach (var contract in type.GetInterfaces())
        {
            yield return contract;
        }
    }

    /// <summary>Records an own type and the compiler-generated types nested in it, at any depth.</summary>
    private void AddOwn(MetadataType type)
    {
        _ownTypes[type.FullName] = type;
        foreach (var nested in type.NestedTypes.Where(nested => nested.IsCompilerGenerated))
        {
            AddOwn(nested);
        }
    }

    /// <summary>Records the runtime type and its nested types, read for the declared type of a field.</summary>
    private void AddRuntime(Type type)
    {
        if (type.FullName is { } fullName)
        {
            _runtimeTypes[MetadataName(fullName)] = type;
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            AddRuntime(nested);
        }
    }

    /// <summary>The override's own method definition, or null when its type could not be read.</summary>
    private MetadataMethod? MethodOf(MethodInfo hook)
    {
        var declaring = hook.DeclaringType is { } type ? Definition(type).FullName : null;
        return declaring is not null && _ownTypes.TryGetValue(MetadataName(declaring), out var metadata)
            ? metadata.Methods.FirstOrDefault(method => method.MetadataToken == hook.MetadataToken)
            : null;
    }

    /// <summary>Walks from the override until a caller source is named or nothing is left to follow.</summary>
    private bool Reaches(MetadataMethod start)
    {
        var visited = new HashSet<MetadataMethod>();
        var pending = new Stack<MetadataMethod>();
        pending.Push(start);

        while (pending.Count > 0)
        {
            var method = pending.Pop();
            if (!visited.Add(method))
            {
                continue;
            }

            foreach (var operand in method.Instructions.Select(instruction => instruction.Operand))
            {
                if (ReadsASource(operand))
                {
                    return true;
                }

                foreach (var next in Followed(operand).Where(next => !visited.Contains(next)))
                {
                    pending.Push(next);
                }
            }
        }

        return false;
    }

    /// <summary>Whether one operand names a caller source (see the type summary).</summary>
    private bool ReadsASource(object? operand) => operand switch
    {
        MethodOperand method => IsSource(method.DeclaringType)
            || _sources.Contains(method.DeclaringType.ElementType.FullName + "." + MemberName(method.Name))
            || method.GenericArguments.Any(IsSource),
        FieldOperand field => IsSource(field.DeclaringType)
            || _sources.Contains(field.DeclaringType.ElementType.FullName + "." + field.Name)
            || HoldsASource(field),
        TypeSig type => IsSource(type),
        _ => false,
    };

    /// <summary>Whether a type signature names a source: the type itself, its definition, or any type argument.</summary>
    private bool IsSource(TypeSig type)
    {
        if (type.Kind == TypeSigKind.GenericInstance)
        {
            return IsSource(type.Element!) || type.Arguments.Any(IsSource);
        }

        return type.Element is { } element ? IsSource(element) : _sources.Contains(type.FullName);
    }

    /// <summary>Whether a field of an own type is declared as a source, or as a type deriving from or implementing one.</summary>
    private bool HoldsASource(FieldOperand field) =>
        _ownTypes.ContainsKey(field.DeclaringType.ElementType.FullName)
        && _runtimeTypes.TryGetValue(field.DeclaringType.ElementType.FullName, out var owner)
        && owner.GetField(field.Name, DeclaredFields) is { } declared
        && IsSourceType(declared.FieldType);

    /// <summary>Whether a runtime type is a source, derives from or implements one, or has one as a type argument.</summary>
    private bool IsSourceType(Type type)
    {
        if (type.HasElementType)
        {
            return IsSourceType(type.GetElementType()!);
        }

        if (type.IsGenericParameter)
        {
            return false;
        }

        if (type.IsGenericType && type.GetGenericArguments().Any(IsSourceType))
        {
            return true;
        }

        return SelfAndAncestors(type)
            .Any(ancestor => Definition(ancestor).FullName is { } fullName && _sources.Contains(MetadataName(fullName)));
    }

    /// <summary>The methods an operand leads the walk into (see the type summary).</summary>
    private IEnumerable<MetadataMethod> Followed(object? operand) => operand switch
    {
        MethodOperand method => Callees(method)
            .Concat(StateMachineOf(method.DeclaringType))
            .Concat(method.GenericArguments.SelectMany(StateMachineOf)),
        FieldOperand field => StateMachineOf(field.DeclaringType),
        TypeSig type => StateMachineOf(type),
        _ => [],
    };

    /// <summary>
    /// The own methods a call can land on: on a compiler-generated type, its methods of that name and
    /// parameter count; on a hand-written own type, those of every hand-written own type.
    /// </summary>
    private IEnumerable<MetadataMethod> Callees(MethodOperand callee)
    {
        if (!_ownTypes.TryGetValue(callee.DeclaringType.ElementType.FullName, out var declaring))
        {
            return [];
        }

        IEnumerable<MetadataType> candidates = declaring.IsCompilerGenerated ? [declaring] : _handWrittenTypes;
        return candidates
            .SelectMany(type => type.Methods)
            .Where(method => string.Equals(method.Name, callee.Name, StringComparison.Ordinal)
                && method.ParameterTypes.Length == callee.ParameterTypes.Length);
    }

    /// <summary>Every method of an own async or iterator state machine the type names, or none.</summary>
    private IEnumerable<MetadataMethod> StateMachineOf(TypeSig type) =>
        _ownTypes.TryGetValue(type.ElementType.FullName, out var named)
        && named.IsCompilerGenerated
        && named.Methods.Any(method => string.Equals(method.Name, StateMachineStepName, StringComparison.Ordinal))
            ? named.Methods
            : [];
}
