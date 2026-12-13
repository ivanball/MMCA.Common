using System.Text.RegularExpressions;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// The message-template property names a <c>[LoggerMessage]</c> must not use, because the logging
    /// pipeline already writes a property of that name. <c>EventId</c> is the one in practice:
    /// Microsoft.Extensions.Logging stamps every entry with its own <c>EventId</c> (the id and the
    /// method name the generator assigns), and the Serilog provider writes it under that same name, so
    /// a template's <c>{EventId}</c> is overwritten and the domain id never reaches the log store.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedLogTemplatePropertyNames = ["EventId"];

    /// <summary>
    /// No <c>[LoggerMessage]</c> template in any assembly of <paramref name="map"/> names a property in
    /// <see cref="ReservedLogTemplatePropertyNames"/> (case-insensitive, with or without the <c>@</c> or
    /// <c>$</c> operator). Name the domain id instead: <c>{ConferenceEventId}</c>,
    /// <c>{WebhookEventId}</c>, and rename the method parameter to match.
    /// </summary>
    /// <remarks>
    /// Read from the attribute data alone (no logger runs). A repo with no <c>[LoggerMessage]</c> passes.
    /// </remarks>
    /// <param name="map">The repo's architecture map; every registered assembly is scanned.</param>
    public static void LogTemplatesAvoidReservedPropertyNames(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var violations = new List<string>();
        foreach (var assembly in map.Layers.Select(layer => layer.Assembly).Distinct())
        {
            foreach (var type in assembly.GetTypes())
            {
                foreach (var (method, _, template) in LoggerMessagesDeclaredBy(type))
                {
                    var reserved = TemplatePropertyRegex.Matches(template)
                        .Select(match => match.Groups["name"].Value)
                        .Where(name => ReservedLogTemplatePropertyNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (reserved.Count > 0)
                    {
                        violations.Add($"  - {type.FullName}.{method.Name} uses {{{string.Join("}, {", reserved)}}}: \"{template}\"");
                    }
                }
            }
        }

        ArchitectureAssert.NoViolations(
            violations.Order(StringComparer.Ordinal),
            "A [LoggerMessage] template must not name a property the logging pipeline already writes: "
                + "Microsoft.Extensions.Logging's own EventId overwrites a template's {EventId}, so the "
                + "domain id is lost. Name the id for what it is ({ConferenceEventId}, {WebhookEventId}) "
                + "and rename the method parameter to match");
    }

    [GeneratedRegex(@"\{[@$]?(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TemplatePropertyRegex { get; }
}
