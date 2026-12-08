using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// The message-template placeholders that mark a log line as per-message: it names the message,
    /// event or command it is about, so it fires once per delivery rather than once per host or sweep.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultPerMessageLogPlaceholders =
        ["{MessageId}", "{EventType}", "{CommandId}", "{CommandType}"];

    private const string LoggerMessageAttributeName = "Microsoft.Extensions.Logging.LoggerMessageAttribute";
    private const string LogLevelTypeName = "Microsoft.Extensions.Logging.LogLevel";
    private const string LoggerExtensionsTypeName = "Microsoft.Extensions.Logging.LoggerExtensions";

    // Microsoft.Extensions.Logging.LogLevel.Information. Read as a number so this package needs no
    // logging reference: Trace 0, Debug 1, Information 2, Warning 3, Error 4, Critical 5.
    private const int InformationLogLevel = 2;

    /// <summary>
    /// Per-message logs in the messaging pipeline are never emitted at Information: a source-generated
    /// <c>[LoggerMessage]</c> declared in a type under <paramref name="pipelineNamespaces"/> whose
    /// template names a <paramref name="perMessagePlaceholders"/> entry (it fires once per message,
    /// event or command) must be Debug or Trace when it reports success, or Warning and above when it
    /// reports a failure. Information is the level a steady-state deployment ingests, so a per-message
    /// line there is the "everything emitted at Information" cost red flag (rubric section 31), and the
    /// outbox's own success log is Debug by convention only until a rule pins it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Determinism.</b> The levels and templates are read from the <c>[LoggerMessage]</c> attribute
    /// data (no logger runs). A direct <c>LoggerExtensions.LogInformation</c> call in a pipeline type
    /// fails as well, wherever it sits, because its template is not attribute data the rule can
    /// classify; such a call must become a <c>[LoggerMessage]</c>.
    /// </para>
    /// <para>
    /// <b>Allow list.</b> An entry is keyed <c>{Type.FullName}.{MethodName}</c> (reflection spelling, so
    /// a generic type carries its arity, <c>IntegrationEventConsumer`1</c>) and its value is the written
    /// reason the line may stay at Information. An empty reason fails, and so does an entry that names
    /// no scanned <c>[LoggerMessage]</c> method, so the list cannot rot.
    /// </para>
    /// </remarks>
    /// <param name="assemblies">The assemblies holding the pipeline types.</param>
    /// <param name="pipelineNamespaces">The namespaces of the per-message pipeline; a type in one of them or below is scanned.</param>
    /// <param name="perMessagePlaceholders">The placeholders that mark a template as per-message.</param>
    /// <param name="allowedInformationLogs">Reviewed exceptions, keyed <c>{Type.FullName}.{MethodName}</c>, each with its reason.</param>
    public static void PerMessageLogsStayBelowInformation(
        IReadOnlyCollection<Assembly> assemblies,
        IReadOnlyCollection<string> pipelineNamespaces,
        IReadOnlyCollection<string> perMessagePlaceholders,
        IReadOnlyDictionary<string, string> allowedInformationLogs)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(pipelineNamespaces);
        ArgumentNullException.ThrowIfNull(perMessagePlaceholders);
        ArgumentNullException.ThrowIfNull(allowedInformationLogs);

        var violations = new List<string>();
        var scannedLogMethods = new HashSet<string>(StringComparer.Ordinal);
        var perMessageLogCount = 0;

        foreach (var assembly in assemblies.Distinct())
        {
            foreach (var type in assembly.GetTypes().Where(t => InPipelineNamespace(t.FullName, pipelineNamespaces)))
            {
                foreach (var (method, level, template) in LoggerMessagesDeclaredBy(type))
                {
                    var key = $"{type.FullName}.{method.Name}";
                    scannedLogMethods.Add(key);
                    if (!perMessagePlaceholders.Any(p => template.Contains(p, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    perMessageLogCount++;
                    if (level == InformationLogLevel && !allowedInformationLogs.ContainsKey(key))
                    {
                        violations.Add($"  - {key} logs a per-message line at Information: \"{template}\"");
                    }
                }
            }

            violations.AddRange(DirectLogInformationCalls(assembly, pipelineNamespaces));
        }

        perMessageLogCount.Should().BePositive(
            because: "the per-message log rule found no per-message [LoggerMessage] in the pipeline namespaces, so it would verify nothing");

        violations.AddRange(allowedInformationLogs
            .Where(entry => string.IsNullOrWhiteSpace(entry.Value))
            .Select(entry => $"  - allow-list entry {entry.Key} states no reason"));
        violations.AddRange(allowedInformationLogs.Keys
            .Where(key => !scannedLogMethods.Contains(key))
            .Select(key => $"  - allow-list entry {key} names no scanned [LoggerMessage] method (stale: remove it)"));

        ArchitectureAssert.NoViolations(
            violations.Order(StringComparer.Ordinal),
            "A log line the messaging pipeline writes once per message, event or command stays at Debug "
                + "(success) or Warning and above (failure), never Information, which every deployment "
                + "ingests. Lower the level, or review it and add it to the allow list with its reason; "
                + "replace a direct LogInformation call with a [LoggerMessage]");
    }

    private static bool InPipelineNamespace(string? typeFullName, IReadOnlyCollection<string> pipelineNamespaces) =>
        typeFullName is not null
        && pipelineNamespaces.Any(ns => typeFullName.StartsWith(ns + ".", StringComparison.Ordinal));

    /// <summary>The <c>[LoggerMessage]</c> methods one type declares, with their level and template.</summary>
    private static IEnumerable<(MethodInfo Method, int Level, string Template)> LoggerMessagesDeclaredBy(Type type)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        foreach (var method in type.GetMethods(declared))
        {
            var attribute = method.CustomAttributes.FirstOrDefault(a =>
                string.Equals(a.AttributeType.FullName, LoggerMessageAttributeName, StringComparison.Ordinal));
            if (attribute is null)
            {
                continue;
            }

            var arguments = attribute.ConstructorArguments
                .Concat(attribute.NamedArguments.Select(n => n.TypedValue))
                .ToList();
            var level = arguments
                .Where(a => string.Equals(a.ArgumentType.FullName, LogLevelTypeName, StringComparison.Ordinal))
                .Select(a => Convert.ToInt32(a.Value, System.Globalization.CultureInfo.InvariantCulture))
                .FirstOrDefault(-1);
            var template = arguments
                .Where(a => a.ArgumentType == typeof(string))
                .Select(a => a.Value as string)
                .FirstOrDefault(s => s is not null) ?? string.Empty;

            yield return (method, level, template);
        }
    }

    /// <summary>Direct <c>LoggerExtensions.LogInformation</c> calls in pipeline types, one line per calling type.</summary>
    private static IEnumerable<string> DirectLogInformationCalls(Assembly assembly, IReadOnlyCollection<string> pipelineNamespaces)
    {
        if (string.IsNullOrEmpty(assembly.Location) || !File.Exists(assembly.Location))
        {
            yield break;
        }

        var module = MetadataModule.Load(assembly.Location);
        var callers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in module.Types)
        {
            var owner = type;
            while (owner.IsCompilerGenerated && owner.DeclaringType is not null)
            {
                owner = owner.DeclaringType;
            }

            if (!InPipelineNamespace(owner.ReflectionFullName, pipelineNamespaces))
            {
                continue;
            }

            var callsLogInformation = type.Methods
                .Where(method => method.HasBody)
                .SelectMany(method => method.Instructions)
                .Select(instruction => instruction.Operand as MethodOperand)
                .Any(callee => callee is not null
                    && string.Equals(callee.DeclaringType.FullName, LoggerExtensionsTypeName, StringComparison.Ordinal)
                    && string.Equals(callee.Name, "LogInformation", StringComparison.Ordinal));
            if (callsLogInformation)
            {
                callers.Add(owner.ReflectionFullName);
            }
        }

        foreach (var caller in callers)
        {
            yield return $"  - {caller} calls LoggerExtensions.LogInformation directly";
        }
    }
}
