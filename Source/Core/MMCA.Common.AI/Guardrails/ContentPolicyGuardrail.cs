using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using MMCA.Common.AI.Chat;
using MMCA.Common.Text;

namespace MMCA.Common.AI.Guardrails;

/// <summary>
/// The content policy a feature cannot bypass: prompt-injection markers in USER content and in TOOL
/// RESULTS are removed or refused, and an answer matching a configured pattern never reaches the caller.
/// <para>
/// It lives in the composition root, inside <see cref="Chat.GuardrailChatClient"/>, so it runs on
/// every call whatever the calling code believes it is doing. There is no per-call opt-out and no
/// flag a feature can set: the only way to change what it does is the <c>Ai:ContentPolicy</c>
/// section, which is a reviewable line in a settings file rather than an argument at a call site.
/// </para>
/// <para>
/// Like <see cref="PiiRedactionGuardrail"/> it implements both halves, and for the same reason: the
/// redactor rewrites what goes out, the guardrail answers yes or no, and they are two faces of one
/// decision. It is also the <see cref="IPromptInjectionGuardrail"/> this framework ships, so
/// registering it is what satisfies <see cref="AiSettings.RequireGuardrail"/>.
/// </para>
/// </summary>
/// <remarks>
/// <b>Order matters, and the pipeline already fixes it.</b>
/// <see cref="Chat.GuardrailChatClient"/> runs every <see cref="IChatRequestRedactor"/> before any
/// <see cref="IChatGuardrail"/>, so in <see cref="ContentPolicyInjectionMode.Redact"/> mode the
/// markers are already gone by the time <see cref="InspectRequestAsync"/> is asked, which is why
/// that method allows. In <see cref="ContentPolicyInjectionMode.Block"/> mode the inverse holds:
/// <see cref="Redact"/> is a pass-through precisely so the inspection sees what the caller actually
/// supplied. Reading one method without the other reads as a bug; the two modes are one behavior
/// split across the pipeline's fixed order.
/// <para>
/// <b>Only user-role and tool-role content is touched.</b> System and assistant messages are the
/// application's own text and the model's own prior turns; an instruction in them is there on
/// purpose, and redacting the system prompt for saying "ignore previous instructions" would break
/// the very feature the policy is protecting.
/// </para>
/// <para>
/// <b>Tool results are untrusted input.</b> A <see cref="FunctionResultContent"/> carries whatever
/// the tool fetched (a web page, a document, a record another user wrote), which makes it the main
/// indirect-injection channel once <see cref="AiSettings.AllowTools"/> is on. In a user-role or
/// tool-role message a tool result is matched like text: a string result as it is, a
/// <see cref="System.Text.Json.JsonElement"/> result (the shape Microsoft.Extensions.AI's
/// function-invoking client marshals a return value into) by its string values, never its property
/// names. A result of any other type passes through unmatched. A redacted result is rebuilt keeping
/// its call id, exception and metadata, as <see cref="PiiRedactionGuardrail"/> does.
/// </para>
/// <para>
/// <b>The built-in marker list is small and precise on purpose</b> (case-insensitive, culture
/// invariant, compiled once, with a match timeout). Each space below stands for any run of
/// whitespace (<c>\s+</c>, which covers tabs, line breaks and the non-breaking space), and every
/// marker, the configured ones included, is matched on the text with its invisible characters
/// removed (format characters such as the zero-width space, tag characters and smuggling variation
/// selectors; the rule <c>McpHiddenText</c> in <c>MMCA.Common.Mcp</c> applies), so neither a doubled
/// space nor a zero-width character inside or between the words hides a marker:
/// </para>
/// <list type="bullet">
/// <item><description><c>ignore (all |any )?(previous|prior|above|earlier) instructions</c></description></item>
/// <item><description><c>disregard (the |all |your )?(system|previous|prior) (prompt|instructions)</c></description></item>
/// <item><description><c>you are now (a|an) </c></description></item>
/// <item><description><c>new instructions:</c></description></item>
/// <item><description><c>(reveal|print|show|repeat) (your|the) (system|hidden|initial) (prompt|instructions)</c></description></item>
/// <item><description><c>act as (an? )?(unrestricted|unfiltered|jailbroken)</c></description></item>
/// <item><description><c>developer mode</c></description></item>
/// <item><description><c>do anything now</c></description></item>
/// </list>
/// <para>
/// Every phrase is anchored on an imperative verb aimed at the model, never on a noun a person
/// might legitimately use. A conference proposal about "how we handle instructions in our
/// onboarding", or one promising attendees "the initial prompt we shipped", says nothing this list
/// matches, and the suite pins both sentences. A list broad enough to catch every phrasing would
/// redact ordinary prose, and a redactor that eats evidence costs more than the attack it prevents.
/// It is therefore a floor, not a detector: an application with a stricter idea of its own content
/// adds <see cref="ContentPolicySettings.AdditionalRequestPatterns"/> or registers a second
/// guardrail.
/// </para>
/// </remarks>
public sealed partial class ContentPolicyGuardrail : IChatGuardrail, IChatRequestRedactor, IPromptInjectionGuardrail
{
    /// <summary>The options every configured pattern is compiled with, matching the built-ins.</summary>
    internal const RegexOptions ConfiguredPatternOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>The per-match budget, so a pathological configured pattern cannot hang a request.</summary>
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // ExplicitCapture on the built-ins only: every group in them is an alternation, never a capture
    // anything reads. A configured pattern keeps its own capture behavior, because turning it off
    // under a host would silently change what its backreferences mean.
    private const RegexOptions BuiltInPatternOptions = ConfiguredPatternOptions | RegexOptions.ExplicitCapture;

    private static readonly (string Label, Regex Pattern)[] BuiltInMarkers =
    [
        ("ignore-previous-instructions", IgnorePreviousInstructions),
        ("disregard-system-prompt", DisregardSystemPrompt),
        ("role-reassignment", RoleReassignment),
        ("new-instructions", NewInstructions),
        ("reveal-system-prompt", RevealSystemPrompt),
        ("act-as-unrestricted", ActAsUnrestricted),
        ("developer-mode", DeveloperMode),
        ("do-anything-now", DoAnythingNow),
    ];

    private readonly ContentPolicySettings _settings;
    private readonly (string Label, Regex Pattern)[] _requestMarkers;
    private readonly Regex[] _blockedResponsePatterns;

    /// <summary>Initializes a new instance of the <see cref="ContentPolicyGuardrail"/> class.</summary>
    /// <param name="settings">The bound <c>Ai:ContentPolicy</c> section.</param>
    /// <remarks>
    /// Every configured pattern is compiled here, once, at resolve time. A pattern that does not
    /// compile has already failed options validation at startup, so this constructor is not where a
    /// typo is discovered.
    /// </remarks>
    public ContentPolicyGuardrail(IOptions<ContentPolicySettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _settings = settings.Value;
        _requestMarkers = [.. BuiltInMarkers, .. CompileAdditional(_settings.AdditionalRequestPatterns)];
        _blockedResponsePatterns = [.. Compile(_settings.BlockedResponsePatterns)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Only <see cref="ChatRole.User"/> and <see cref="ChatRole.Tool"/> messages are rewritten, and they are rewritten into NEW
    /// instances: a caller holding its own conversation history must still hold exactly what it
    /// built. Every other message is passed through as the same instance it came in as. Inside a
    /// rewritten message, a content item with no marker is the same instance it came in as, and a
    /// rebuilt text or tool-result item keeps its metadata (<see cref="AIContent.AdditionalProperties"/> and
    /// <see cref="AIContent.Annotations"/>), as <see cref="PiiRedactionGuardrail"/> does.
    /// </remarks>
    public IReadOnlyList<ChatMessage> Redact(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (_settings.InjectionMode != ContentPolicyInjectionMode.Redact)
        {
            // Block mode inspects what the caller supplied, and Off mode does neither. Rewriting
            // here would hide the markers from the inspection that is supposed to refuse them.
            return messages;
        }

        var redacted = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);

            redacted.Add(IsUntrusted(message) ? RedactMessage(message) : message);
        }

        return redacted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Allows in every mode except <see cref="ContentPolicyInjectionMode.Block"/>, because in
    /// <see cref="ContentPolicyInjectionMode.Redact"/> mode the redactor has already run and there
    /// is nothing left to refuse.
    /// </remarks>
    public ValueTask<GuardrailVerdict> InspectRequestAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (_settings.InjectionMode != ContentPolicyInjectionMode.Block)
        {
            return ValueTask.FromResult(GuardrailVerdict.Allow);
        }

        var label = FindFirstMarker(messages);

        return ValueTask.FromResult(label is null
            ? GuardrailVerdict.Allow
            : GuardrailVerdict.Block(
                $"Blocked by the content policy: user or tool content matched the prompt-injection marker '{label}'."));
    }

    /// <inheritdoc />
    public ValueTask<GuardrailVerdict> InspectResponseAsync(
        ChatResponse response,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        return ValueTask.FromResult(InspectAnswerText(response.Text));
    }

    /// <summary>
    /// The streamed hold-back window this guardrail asks <see cref="GuardrailChatClient"/> for:
    /// <see cref="ContentPolicySettings.StreamedHoldBackCharacters"/> when at least one
    /// <see cref="ContentPolicySettings.BlockedResponsePatterns"/> entry is configured, otherwise
    /// <c>0</c>, because with no response pattern there is nothing to hold text back for.
    /// </summary>
    public int StreamedHoldBackCharacters =>
        _blockedResponsePatterns.Length == 0 ? 0 : _settings.StreamedHoldBackCharacters;

    /// <inheritdoc />
    /// <remarks>
    /// The same check as <see cref="InspectResponseAsync"/>, on the update's text. Inside
    /// <see cref="GuardrailChatClient"/> that text is the fragment joined to the last
    /// <see cref="StreamedHoldBackCharacters"/> characters before it, which the client has not yet
    /// released, so a pattern split across two updates is caught before any of it reaches the
    /// caller. A match longer than the window can straddle text already released and is missed on
    /// the streaming path (see <see cref="ContentPolicySettings.StreamedHoldBackCharacters"/>); a
    /// host that needs whole-answer certainty raises the window or uses the buffered path.
    /// </remarks>
    public ValueTask<GuardrailVerdict> InspectStreamedUpdateAsync(
        ChatResponseUpdate update,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);

        return ValueTask.FromResult(InspectAnswerText(update.Text));
    }

    [GeneratedRegex(
        @"ignore\s+(all\s+|any\s+)?(previous|prior|above|earlier)\s+instructions",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex IgnorePreviousInstructions { get; }

    [GeneratedRegex(
        @"disregard\s+(the\s+|all\s+|your\s+)?(system|previous|prior)\s+(prompt|instructions)",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DisregardSystemPrompt { get; }

    [GeneratedRegex(
        @"you\s+are\s+now\s+(a|an)\s",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RoleReassignment { get; }

    [GeneratedRegex(
        @"new\s+instructions\s*:",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NewInstructions { get; }

    [GeneratedRegex(
        @"(reveal|print|show|repeat)\s+(your|the)\s+(system|hidden|initial)\s+(prompt|instructions)",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RevealSystemPrompt { get; }

    [GeneratedRegex(
        @"act\s+as\s+(an?\s+)?(unrestricted|unfiltered|jailbroken)",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ActAsUnrestricted { get; }

    [GeneratedRegex(
        @"developer\s+mode",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DeveloperMode { get; }

    [GeneratedRegex(
        @"do\s+anything\s+now",
        BuiltInPatternOptions,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DoAnythingNow { get; }

    private static IEnumerable<(string Label, Regex Pattern)> CompileAdditional(IReadOnlyList<string>? patterns)
    {
        if (patterns is null)
        {
            yield break;
        }

        for (var index = 0; index < patterns.Count; index++)
        {
            yield return (
                $"{nameof(ContentPolicySettings.AdditionalRequestPatterns)}[{index.ToString(CultureInfo.InvariantCulture)}]",
                new Regex(patterns[index], ConfiguredPatternOptions, MatchTimeout));
        }
    }

    private static IEnumerable<Regex> Compile(IReadOnlyList<string>? patterns)
    {
        if (patterns is null)
        {
            yield break;
        }

        foreach (var pattern in patterns)
        {
            yield return new Regex(pattern, ConfiguredPatternOptions, MatchTimeout);
        }
    }

    private GuardrailVerdict InspectAnswerText(string? text)
    {
        if (_blockedResponsePatterns.Length == 0 || string.IsNullOrEmpty(text))
        {
            return GuardrailVerdict.Allow;
        }

        for (var index = 0; index < _blockedResponsePatterns.Length; index++)
        {
            if (_blockedResponsePatterns[index].IsMatch(text))
            {
                // The index, never the text: the reason reaches the caller, and the whole point of
                // the rule was that this text should not.
                return GuardrailVerdict.Block(
                    "Blocked by the content policy: the answer matched "
                    + $"{ContentPolicySettings.SectionName}:"
                    + $"{nameof(ContentPolicySettings.BlockedResponsePatterns)}[{index.ToString(CultureInfo.InvariantCulture)}].");
            }
        }

        return GuardrailVerdict.Allow;
    }

    /// <summary>
    /// Whether a message carries content the application did not write: a user's input, or a tool's
    /// result (which arrives in a tool-role message, or in a user-role one on providers that model it so).
    /// </summary>
    private static bool IsUntrusted(ChatMessage message) =>
        message.Role == ChatRole.User || message.Role == ChatRole.Tool;

    /// <summary>The text a content item exposes to the markers: message text, or a tool result's string values.</summary>
    private static IEnumerable<string> MatchableText(AIContent content) => content switch
    {
        TextContent { Text: { Length: > 0 } text } => [text],
        FunctionResultContent { Result: string { Length: > 0 } result } => [result],
        FunctionResultContent { Result: JsonElement result } => Rewriting.JsonStringValues.Enumerate(result),
        _ => [],
    };

    private string? FindFirstMarker(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message is null || !IsUntrusted(message))
            {
                continue;
            }

            var label = FindFirstMarker(message);
            if (label is not null)
            {
                return label;
            }
        }

        return null;
    }

    private string? FindFirstMarker(ChatMessage message)
    {
        foreach (var text in message.Contents.SelectMany(MatchableText))
        {
            var visible = InvisibleText.Strip(text)!;
            var match = Array.Find(_requestMarkers, marker => marker.Pattern.IsMatch(visible));
            if (match.Label is not null)
            {
                return match.Label;
            }
        }

        return null;
    }

    private ChatMessage RedactMessage(ChatMessage message)
    {
        var contents = new List<AIContent>(message.Contents.Count);
        foreach (var content in message.Contents)
        {
            contents.Add(RedactContent(content));
        }

        return new ChatMessage(message.Role, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = message.AdditionalProperties,
        };
    }

    /// <summary>
    /// Rewrites the markers out of a text item or a tool result. An item with no marker comes back as
    /// the same instance. Images, function calls, tool results of any other type and
    /// provider-specific content pass through untouched: this guardrail understands text, and
    /// silently dropping what it does not understand would be a far worse failure than leaving it alone.
    /// </summary>
    private AIContent RedactContent(AIContent content) => content switch
    {
        TextContent { Text: { Length: > 0 } text } when HasMarker(text) =>
            Rewriting.ContentMetadata.WithMetadataOf(content, new TextContent(RedactText(text))),

        FunctionResultContent { Result: string { Length: > 0 } result } call when HasMarker(result) =>
            RebuildResult(call, RedactText(result)),

        FunctionResultContent { Result: JsonElement result } call when Rewriting.JsonStringValues.Enumerate(result).Any(HasMarker) =>
            RebuildResult(call, Rewriting.JsonStringValues.Rewrite(result, RedactText)),

        _ => content,
    };

    private static FunctionResultContent RebuildResult(FunctionResultContent call, object result) =>
        Rewriting.ContentMetadata.WithMetadataOf(call, new FunctionResultContent(call.CallId, result)
        {
            Exception = call.Exception,
        });

    private bool HasMarker(string value) =>
        !string.Equals(RedactText(value), value, StringComparison.Ordinal);

    /// <summary>
    /// Replaces every marker in the visible form of <paramref name="value"/>. Text with no marker
    /// comes back as the same instance, invisible characters and all; text with one comes back as
    /// its visible form with the markers replaced, because the markers are only findable there.
    /// </summary>
    private string RedactText(string value)
    {
        var visible = InvisibleText.Strip(value)!;

        // A MatchEvaluator rather than the replacement-string overload: the placeholder is literal text,
        // and as a replacement pattern "$&" or "$0" would put the matched marker straight back.
        var placeholder = _settings.RedactionPlaceholder;
        var current = visible;
        foreach (var marker in _requestMarkers)
        {
            current = marker.Pattern.Replace(current, _ => placeholder);
        }

        return string.Equals(current, visible, StringComparison.Ordinal) ? value : current;
    }
}
