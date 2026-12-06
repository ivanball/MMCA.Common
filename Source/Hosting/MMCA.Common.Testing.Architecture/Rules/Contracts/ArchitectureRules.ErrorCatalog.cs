using System.Reflection.Emit;
using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The framework's error value type; every code in the catalog is built through it.</summary>
    private const string ErrorTypeFullName = "MMCA.Common.Shared.Abstractions.Error";

    /// <summary>
    /// The framework's invariant helpers. Each <c>Ensure*</c> method takes the code a module owns and
    /// builds the <c>Error.Invariant</c> inside MMCA.Common.Domain, so the module's IL holds only the
    /// literal and a call to this type.
    /// </summary>
    private const string CommonInvariantsTypeFullName = "MMCA.Common.Domain.Invariants.CommonInvariants";

    /// <summary>
    /// Every <c>CommonInvariants.Ensure*</c> helper ends with the same four string parameters,
    /// <c>(code, message, source, target)</c>, so the code is this many arguments back from the call.
    /// </summary>
    private const int InvariantHelperTrailingStrings = 4;

    /// <summary>
    /// The framework's caller guard. <c>RequireUserId(code, ...)</c> takes the module's code and builds
    /// the <c>Error</c> inside MMCA.Common.Application, so the module's IL holds only the literal and a
    /// call to this type, like a <c>CommonInvariants.Ensure*</c> helper.
    /// </summary>
    private const string CurrentUserServiceExtensionsTypeFullName = "MMCA.Common.Application.Extensions.CurrentUserServiceExtensions";

    private const string RequireUserIdMethodName = "RequireUserId";

    /// <summary>
    /// The module layers whose code the catalog reads: every layer that can hand a code to a client
    /// (the domain and application layers, the shared layer's value types and validators, the API
    /// layer's controllers and MCP readers, and the infrastructure adapters whose failures surface as
    /// results). UI layers consume codes rather than own them, and test projects are never in a map.
    /// </summary>
    private static readonly Layer[] ErrorCatalogLayers =
        [Layer.Domain, Layer.Application, Layer.Shared, Layer.Api, Layer.Infrastructure];

    /// <summary>
    /// The <c>Error</c> members whose first argument is the machine-readable code: the static
    /// factories listed below, plus the primary constructor for the rare <c>new Error(...)</c>.
    /// The record's copy constructor is excluded by the first-parameter-is-string check in
    /// <c>IsErrorFactory</c>, so <c>error with { Source = ... }</c> is not mistaken for a new code.
    /// </summary>
    private static readonly string[] ErrorFactoryNames =
    [
        "Validation",
        "Invariant",
        "NotFoundError",
        "Conflict",
        "Unauthorized",
        "Forbidden",
        "UnprocessableEntity",
        "TooManyRequests",
        "Unavailable",
        "Unexpected",
        ".ctor",
    ];

    /// <summary>
    /// Error codes are the module's public vocabulary: a client switches on <c>Order.NotFound</c>, and
    /// a support ticket quotes it. Two modules that both ship <c>Item.Invalid</c> make that vocabulary
    /// ambiguous, and the ambiguity only surfaces in production. This rule fails when the same literal
    /// code is constructed by more than one type across the repo's module Domain, Application, Shared,
    /// API and Infrastructure assemblies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Scope.</b> Every module layer of the map except UI is read: the per-module Domain,
    /// Application, Shared, API and Infrastructure assemblies, because a shared value type, a
    /// controller, an MCP reader or an infrastructure adapter hands its code to a client exactly as a
    /// handler does. UI layers consume
    /// codes rather than own them, test projects are never in a map, and framework layers (an empty
    /// module name) are not the consumer's catalog.
    /// </para>
    /// <para>
    /// <b>Code sites.</b> A call to an <c>Error</c> factory or constructor, a call to a
    /// <c>CommonInvariants.Ensure*</c> helper, which receives the module's code and builds the
    /// <c>Error.Invariant</c> inside the framework, and a call to the <c>RequireUserId</c> caller
    /// guard. All are read from the caller's IL.
    /// </para>
    /// <para>
    /// <b>A caller-guard code is shared by design.</b> A code passed to <c>RequireUserId</c> is the
    /// module's one "no caller" refusal, reused by every handler that guards a per-user operation, so
    /// it is exempt from uniqueness (it still counts, and still meets the prefix rule).
    /// </para>
    /// <para>
    /// <b>Uniqueness is measured per declaring TYPE.</b> Reusing one code across two branches of the
    /// same class is one error with two exits and passes; the same code owned by two different types
    /// is the collision the rule exists to catch. That keeps a normal two-branch not-found handler out
    /// of the report.
    /// </para>
    /// <para>
    /// <b>Codes that are not literals</b> (built by concatenation, or read from a field) cannot be
    /// judged statically. They are neither passed nor failed: they are listed as UNVERIFIABLE in the
    /// failure message so the reader knows the catalog has a blind spot.
    /// </para>
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    /// <param name="allowedSharedCodes">
    /// Codes that are deliberately shared across types, typically the generic statics on <c>Error</c>
    /// itself (<c>Error.NotFound</c>, <c>Error.AlreadyDeleted</c>, <c>Error.InvalidEntityField</c>).
    /// </param>
    public static void ErrorCodesAreUnique(IArchitectureMap map, IReadOnlyCollection<string> allowedSharedCodes)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(allowedSharedCodes);

        var (sites, unverifiable) = CollectErrorCodes(map);

        // A code handed to the RequireUserId caller guard is the module's one "no caller" refusal,
        // shared by every handler that guards a per-user operation by design.
        var callerGuardCodes = sites
            .Where(site => site.CallerGuard)
            .Select(site => site.Code)
            .ToHashSet(StringComparer.Ordinal);

        var violations = sites
            .Where(site => !allowedSharedCodes.Contains(site.Code, StringComparer.Ordinal)
                && !callerGuardCodes.Contains(site.Code))
            .GroupBy(site => site.Code, StringComparer.Ordinal)
            .Select(group => (Code: group.Key, Owners: DistinctOwners(group)))
            .Where(entry => entry.Owners.Count > 1)
            .Select(entry => $"  - \"{entry.Code}\" is constructed by {string.Join(", ", entry.Owners)}")
            .Order(StringComparer.Ordinal)
            .ToList();

        ArchitectureAssert.NoViolations(violations, WithUnverifiable(
            "an error code is the module's public vocabulary, so one code must mean one thing across "
                + "the repo. Rename the collision, or add the code to the allowed shared codes when "
                + "the sharing is deliberate",
            "the code argument is not a literal",
            unverifiable));
    }

    /// <summary>
    /// Error codes are namespaced by their owning module (<c>Sales.OrderNotFound</c>), which is what
    /// makes a code traceable back to the code that raised it and keeps two modules from colliding by
    /// accident. This rule fails on any literal code whose prefix
    /// <paramref name="isCodeAllowed"/> rejects.
    /// </summary>
    /// <remarks>
    /// The prefix convention is the consumer's, not the framework's: pass a delegate that closes over
    /// the repo's module names (what <see cref="ErrorCatalogTestsBase"/> does by default), or over a
    /// hand-written prefix set when the catalog is namespaced by aggregate rather than by module.
    /// Codes that are not literals are reported as UNVERIFIABLE exactly as in
    /// <see cref="ErrorCodesAreUnique"/>.
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    /// <param name="isCodeAllowed">Returns true when a code carries an acceptable prefix.</param>
    /// <param name="allowedSharedCodes">Codes exempt from the convention, checked before the delegate.</param>
    public static void ErrorCodesUseAnAllowedPrefix(
        IArchitectureMap map,
        Func<string, bool> isCodeAllowed,
        IReadOnlyCollection<string> allowedSharedCodes)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(isCodeAllowed);
        ArgumentNullException.ThrowIfNull(allowedSharedCodes);

        var (sites, unverifiable) = CollectErrorCodes(map);

        var violations = sites
            .Where(site => !allowedSharedCodes.Contains(site.Code, StringComparer.Ordinal)
                && !isCodeAllowed(site.Code))
            .Select(site => $"  - \"{site.Code}\" in {site.Owner}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        ArchitectureAssert.NoViolations(violations, WithUnverifiable(
            "an error code must be prefixed with the module that owns it, so the code alone says "
                + "where it came from and two modules cannot collide by accident",
            "the code argument is not a literal",
            unverifiable));
    }

    /// <summary>
    /// The number of distinct literal error codes the scan found. Used by
    /// <see cref="ErrorCatalogTestsBase"/> as a non-vacuity guard: a map that resolves to no module
    /// assemblies would otherwise let both catalog rules pass without reading anything.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    /// <returns>The count of distinct literal codes across the module Domain, Application, Shared, API and Infrastructure assemblies.</returns>
    public static int DistinctErrorCodeCount(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var (sites, _) = CollectErrorCodes(map);
        return sites.Select(site => site.Code).Distinct(StringComparer.Ordinal).Count();
    }

    /// <summary>The distinct owning types of one code group, ordered for a stable message.</summary>
    private static List<string> DistinctOwners(IEnumerable<(string Code, string Owner, bool CallerGuard)> group) =>
        [.. group.Select(site => site.Owner).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Appends the sites a rule could not judge statically to its failure reason. Shared by every
    /// IL-reading rule that has a blind spot worth naming instead of silently passing.
    /// </summary>
    private static string WithUnverifiable(string reason, string explanation, List<string> unverifiable) =>
        unverifiable.Count == 0
            ? reason
            : $"{reason}.{Environment.NewLine}UNVERIFIABLE ({explanation}, so these were neither "
                + $"passed nor failed):{Environment.NewLine}{string.Join(Environment.NewLine, unverifiable)}";

    /// <summary>
    /// Every literal error code constructed in the repo's module Domain, Application, Shared, API and
    /// Infrastructure assemblies,
    /// paired with the type that owns it, plus the sites whose code could not be read statically.
    /// </summary>
    private static (List<(string Code, string Owner, bool CallerGuard)> Sites, List<string> Unverifiable) CollectErrorCodes(
        IArchitectureMap map)
    {
        var sites = new List<(string Code, string Owner, bool CallerGuard)>();
        var unverifiable = new List<string>();

        foreach (var location in ErrorCatalogAssemblyLocations(map))
        {
            var module = MetadataModule.Load(location);

            foreach (var type in module.Types)
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    CollectErrorCodesIn(type, method, sites, unverifiable);
                }
            }
        }

        return (sites, unverifiable);
    }

    /// <summary>The on-disk module assemblies of the <see cref="ErrorCatalogLayers"/>, de-duplicated.</summary>
    private static IEnumerable<string> ErrorCatalogAssemblyLocations(IArchitectureMap map) =>
        map.Layers
            .Where(layer => layer.Module.Length > 0 && ErrorCatalogLayers.Contains(layer.Layer))
            .Select(layer => layer.Assembly.Location)
            .Where(location => !string.IsNullOrEmpty(location) && File.Exists(location))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads every code site inside one method body: an <c>Error</c> construction, or a call into a
    /// <c>CommonInvariants.Ensure*</c> helper that constructs the <c>Error</c> on the caller's behalf.
    /// </summary>
    private static void CollectErrorCodesIn(
        MetadataType type,
        MetadataMethod method,
        List<(string Code, string Owner, bool CallerGuard)> sites,
        List<string> unverifiable)
    {
        foreach (var instruction in method.Instructions)
        {
            if (instruction.Operand is not MethodOperand callee)
            {
                continue;
            }

            var codeArgumentDistance = CodeArgumentDistance(callee);
            if (codeArgumentDistance == 0)
            {
                continue;
            }

            var codeArgument = ArgumentPush(instruction, codeArgumentDistance);
            if (codeArgument is not null && codeArgument.OpCode == OpCodes.Ldstr && codeArgument.Operand is string code)
            {
                sites.Add((code, OwnerName(type), IsCallerGuard(callee)));
            }
            else
            {
                unverifiable.Add($"  ? {OwnerName(type)}.{method.Name}");
            }
        }
    }

    /// <summary>
    /// How many arguments back from the call the code argument sits: every argument for an
    /// <c>Error</c> factory (the code is its first), four for a <c>CommonInvariants.Ensure*</c> helper
    /// (the code leads its trailing <c>code, message, source, target</c>), every argument but the
    /// receiver for <c>RequireUserId</c> (the code follows the <c>ICurrentUserService</c>), or 0 when
    /// the callee builds no error code.
    /// </summary>
    private static int CodeArgumentDistance(MethodOperand callee)
    {
        if (IsErrorFactory(callee))
        {
            return callee.ParameterTypes.Length;
        }

        if (IsCallerGuard(callee))
        {
            return callee.ParameterTypes.Length - 1;
        }

        return IsInvariantHelper(callee) ? InvariantHelperTrailingStrings : 0;
    }

    /// <summary>
    /// True when the callee is the static form of the <c>RequireUserId</c> extension member, whose
    /// second parameter (after the <c>ICurrentUserService</c> receiver) is the module's code.
    /// </summary>
    private static bool IsCallerGuard(MethodOperand callee) =>
        string.Equals(callee.DeclaringType?.FullName, CurrentUserServiceExtensionsTypeFullName, StringComparison.Ordinal)
        && string.Equals(callee.Name, RequireUserIdMethodName, StringComparison.Ordinal)
        && callee.ParameterTypes.Length >= 2
        && string.Equals(callee.ParameterTypes[1].FullName, "System.String", StringComparison.Ordinal);

    /// <summary>
    /// True when the callee is a <c>CommonInvariants.Ensure*</c> helper whose last four parameters are
    /// strings, the shape every helper that takes a code shares.
    /// </summary>
    private static bool IsInvariantHelper(MethodOperand callee) =>
        string.Equals(callee.DeclaringType?.FullName, CommonInvariantsTypeFullName, StringComparison.Ordinal)
        && callee.Name.StartsWith("Ensure", StringComparison.Ordinal)
        && callee.ParameterTypes.Length >= InvariantHelperTrailingStrings
        && callee.ParameterTypes.Skip(callee.ParameterTypes.Length - InvariantHelperTrailingStrings)
            .All(static parameter => string.Equals(parameter.FullName, "System.String", StringComparison.Ordinal));

    /// <summary>True when the callee is an <c>Error</c> factory (or constructor) taking a code first.</summary>
    private static bool IsErrorFactory(MethodOperand callee) =>
        string.Equals(callee.DeclaringType?.FullName, ErrorTypeFullName, StringComparison.Ordinal)
        && ErrorFactoryNames.Contains(callee.Name, StringComparer.Ordinal)
        && callee.ParameterTypes.Length > 0
        && string.Equals(callee.ParameterTypes[0].FullName, "System.String", StringComparison.Ordinal);

    /// <summary>
    /// The instruction that pushed the argument <paramref name="distance"/> slots below the top of the
    /// stack at <paramref name="call"/> (1 is the last argument), or null when it cannot be told.
    /// The walk goes back through straight-line IL, tracking each instruction's pops and pushes, so a
    /// computed argument after the code (an interpolated message builds and drains a string handler)
    /// is stepped over rather than ending the walk. A branch, return or throw on the way, an
    /// instruction whose stack effect is unknown (<c>calli</c>), or a slot filled by an instruction
    /// pushing more than one value (<c>dup</c>) makes the position unsound, and the site is reported
    /// as UNVERIFIABLE instead of guessed.
    /// Branch targets are not decoded, so a code picked by a conditional expression whose arms both
    /// end at the code slot reads as the arm compiled last.
    /// </summary>
    private static IlInstruction? ArgumentPush(IlInstruction call, int distance)
    {
        var depth = distance;
        for (var current = call.Previous; current is not null; current = current.Previous)
        {
            if (!TryStackEffect(current, out var pops, out var pushes))
            {
                return null;
            }

            if (depth <= pushes)
            {
                return pushes == 1 ? current : null;
            }

            depth += pops - pushes;
        }

        return null;
    }

    /// <summary>True when an instruction ends straight-line flow: a branch, return or throw.</summary>
    private static bool EndsStraightLine(IlInstruction? instruction) =>
        instruction is not null
        && instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw;

    /// <summary>
    /// How many values an instruction pops and pushes, or false when it ends straight-line flow or its
    /// effect cannot be read from the opcode and operand.
    /// </summary>
    private static bool TryStackEffect(IlInstruction instruction, out int pops, out int pushes)
    {
        pops = 0;
        pushes = 0;
        var opCode = instruction.OpCode;
        if (EndsStraightLine(instruction))
        {
            return false;
        }

        if (opCode.StackBehaviourPop == StackBehaviour.Varpop || opCode.StackBehaviourPush == StackBehaviour.Varpush)
        {
            if (instruction.Operand is not MethodOperand method)
            {
                return false;
            }

            var isConstruction = opCode == OpCodes.Newobj;
            pops = method.ParameterTypes.Length + (method.HasThis && !isConstruction ? 1 : 0);
            pushes = isConstruction || method.ReturnsValue ? 1 : 0;
            return true;
        }

        var popCount = PopCount(opCode.StackBehaviourPop);
        var pushCount = PushCount(opCode.StackBehaviourPush);
        if (popCount < 0 || pushCount < 0)
        {
            return false;
        }

        pops = popCount;
        pushes = pushCount;
        return true;
    }

    /// <summary>The fixed number of values a pop behaviour takes, or -1 when it is not fixed (<c>Varpop</c>).</summary>
    private static int PopCount(StackBehaviour behaviour) => SlotCount(behaviour, "Pop");

    /// <summary>The fixed number of values a push behaviour leaves, or -1 when it is not fixed (<c>Varpush</c>).</summary>
    private static int PushCount(StackBehaviour behaviour) => SlotCount(behaviour, "Push");

    /// <summary>
    /// Reads a stack behaviour's slot count from its name, which spells one segment per slot
    /// (<c>Popref_popi_popi</c> takes three, <c>Push1_push1</c> leaves two, <c>Pop0</c> none); -1 for
    /// a variable behaviour.
    /// </summary>
    private static int SlotCount(StackBehaviour behaviour, string prefix)
    {
        var name = behaviour.ToString();
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return -1;
        }

        return string.Equals(name, prefix + "0", StringComparison.Ordinal) ? 0 : name.Count(static c => c == '_') + 1;
    }

    /// <summary>
    /// The type credited with a code. Compiler-generated nested types (lambda closures, async state
    /// machines) are collapsed onto the type that declares them, so ownership reads like source.
    /// </summary>
    private static string OwnerName(MetadataType type)
    {
        var owner = type;
        while (owner.DeclaringType is not null && owner.Name.AsSpan().StartsWith('<'))
        {
            owner = owner.DeclaringType;
        }

        return owner.FullName;
    }
}
