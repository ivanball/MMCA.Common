namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Fitness function: the log lines a messaging pipeline writes once per message, event or command
/// stay below Information (Debug for success, Warning and above for failure), so the cost red flag
/// "everything emitted at Information" cannot return unnoticed. A per-message line is a
/// <c>[LoggerMessage]</c> whose template names one of <see cref="PerMessagePlaceholders"/>; a direct
/// <c>LogInformation</c> call in a pipeline type fails too. Rule body:
/// <see cref="ArchitectureRules.PerMessageLogsStayBelowInformation"/>.
/// <para>
/// Adoption: subclass, name the assemblies and namespaces of the per-message pipeline (outbox, inbox,
/// internal-command and broker-consumer types), run once with an empty allow list, and list each
/// reported line that must stay at Information with the reason it may (for example a line that fires
/// only on misconfiguration).
/// </para>
/// </summary>
public abstract class PerMessageLogLevelTestsBase
{
    /// <summary>Gets the assemblies that hold the pipeline types.</summary>
    protected abstract IReadOnlyCollection<Assembly> PipelineAssemblies { get; }

    /// <summary>Gets the namespaces of the per-message pipeline; a type in one of them or below is scanned.</summary>
    protected abstract IReadOnlyCollection<string> PipelineNamespaces { get; }

    /// <summary>
    /// Gets the template placeholders that mark a line as per-message. Defaults to
    /// <see cref="ArchitectureRules.DefaultPerMessageLogPlaceholders"/>.
    /// </summary>
    protected virtual IReadOnlyCollection<string> PerMessagePlaceholders => ArchitectureRules.DefaultPerMessageLogPlaceholders;

    /// <summary>
    /// Gets the reviewed per-message lines allowed at Information, keyed <c>{Type.FullName}.{MethodName}</c>
    /// (reflection spelling), each with the written reason it may stay there.
    /// </summary>
    protected abstract IReadOnlyDictionary<string, string> AllowedInformationLogs { get; }

    [Fact]
    public void Per_message_pipeline_logs_stay_below_Information() =>
        ArchitectureRules.PerMessageLogsStayBelowInformation(
            PipelineAssemblies,
            PipelineNamespaces,
            PerMessagePlaceholders,
            AllowedInformationLogs);
}
