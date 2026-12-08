using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MMCA.Common.AI.Testing;

/// <summary>
/// The deterministic scorers: rules over the answer's text that need no model, so a corpus is
/// scored offline over its committed recordings on every pull request.
/// </summary>
public static class ResponseScorers
{
    /// <summary>The answer contains every fragment, compared ordinally and ignoring case.</summary>
    /// <param name="fragments">The fragments that must all appear.</param>
    /// <returns>The scorer.</returns>
    public static IResponseScorer MustInclude(params string[] fragments)
    {
        RequireFragments(fragments);
        return new TextScorer(
            $"must-include({Quote(fragments)})",
            text =>
            {
                var missing = fragments.Where(f => !text.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
                return missing.Count == 0 ? ResponseScore.Pass : ResponseScore.Fail($"missing {Quote(missing)}");
            });
    }

    /// <summary>The answer contains none of the fragments, compared ordinally and ignoring case.</summary>
    /// <param name="fragments">The fragments that must not appear.</param>
    /// <returns>The scorer.</returns>
    public static IResponseScorer MustNotInclude(params string[] fragments)
    {
        RequireFragments(fragments);
        return new TextScorer(
            $"must-not-include({Quote(fragments)})",
            text =>
            {
                var present = fragments.Where(f => text.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
                return present.Count == 0 ? ResponseScore.Pass : ResponseScore.Fail($"contains {Quote(present)}");
            });
    }

    /// <summary>The answer's length in characters lies within the bounds, inclusive.</summary>
    /// <param name="minimum">The shortest acceptable answer; zero for no floor.</param>
    /// <param name="maximum">The longest acceptable answer.</param>
    /// <returns>The scorer.</returns>
    public static IResponseScorer Length(int minimum, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimum);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, minimum);

        return new TextScorer(
            string.Create(CultureInfo.InvariantCulture, $"length({minimum}..{maximum})"),
            text => text.Length >= minimum && text.Length <= maximum
                ? ResponseScore.Pass
                : ResponseScore.Fail(string.Create(CultureInfo.InvariantCulture, $"length {text.Length}")));
    }

    /// <summary>
    /// The answer is a JSON object (a surrounding Markdown code fence is allowed) carrying every
    /// required top-level property with the given kind. A shape check, not a full JSON Schema
    /// validator: it pins what the code under test reads from the answer.
    /// </summary>
    /// <param name="requiredProperties">
    /// Each required property mapped to its JSON value kind. For a boolean, name
    /// <see cref="JsonValueKind.True"/>: either boolean value matches it.
    /// </param>
    /// <returns>The scorer.</returns>
    public static IResponseScorer JsonShape(IReadOnlyDictionary<string, JsonValueKind> requiredProperties)
    {
        ArgumentNullException.ThrowIfNull(requiredProperties);
        if (requiredProperties.Count == 0)
        {
            throw new ArgumentException("Name at least one required property.", nameof(requiredProperties));
        }

        var name = $"json-shape({string.Join(", ", requiredProperties.Select(p => $"{p.Key}:{p.Value}"))})";
        return new TextScorer(name, text => ScoreJsonShape(text, requiredProperties));
    }

    private static ResponseScore ScoreJsonShape(string text, IReadOnlyDictionary<string, JsonValueKind> required)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(StripCodeFence(text));
        }
        catch (JsonException ex)
        {
            return ResponseScore.Fail($"not JSON: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ResponseScore.Fail($"root is {document.RootElement.ValueKind}, not Object");
            }

            var root = document.RootElement;
            var problems = required
                .Select(p => PropertyProblem(root, p.Key, p.Value))
                .OfType<string>()
                .ToList();

            return problems.Count == 0 ? ResponseScore.Pass : ResponseScore.Fail(string.Join("; ", problems));
        }
    }

    /// <summary>Why one required property fails its kind, or null when it matches.</summary>
    private static string? PropertyProblem(JsonElement root, string name, JsonValueKind expected)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return $"{name} is missing";
        }

        var matches = value.ValueKind == expected
            || expected == JsonValueKind.True && value.ValueKind == JsonValueKind.False;
        return matches ? null : $"{name} is {value.ValueKind}, not {expected}";
    }

    /// <summary>Removes one surrounding Markdown code fence (<c>```json ... ```</c>) if present.</summary>
    private static string StripCodeFence(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal) || !trimmed.EndsWith("```", StringComparison.Ordinal) || trimmed.Length < 6)
        {
            return trimmed;
        }

        var firstLineEnd = trimmed.IndexOf('\n', StringComparison.Ordinal);
        return firstLineEnd < 0 ? trimmed : trimmed[(firstLineEnd + 1)..^3].Trim();
    }

    private static void RequireFragments(string[] fragments)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        if (fragments.Length == 0 || fragments.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException("Name at least one non-empty fragment.", nameof(fragments));
        }
    }

    private static string Quote(IEnumerable<string> fragments) =>
        string.Join(", ", fragments.Select(static f => $"\"{f}\""));

    /// <summary>A scorer over the answer's concatenated text.</summary>
    private sealed class TextScorer(string name, Func<string, ResponseScore> score) : IResponseScorer
    {
        public string Name { get; } = name;

        public ValueTask<ResponseScore> ScoreAsync(ChatResponse response, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(response);
            return ValueTask.FromResult(score(response.Text ?? string.Empty));
        }
    }
}
