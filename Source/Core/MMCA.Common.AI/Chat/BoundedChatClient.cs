using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MMCA.Common.AI.Guardrails;

namespace MMCA.Common.AI.Chat;

/// <summary>
/// The outermost layer of the governed chat pipeline: the one that decides what a call is ALLOWED to
/// do, before any other layer gets to log it, cache it or count it.
/// <para>
/// Four bounds, all read from <see cref="AiSettings"/> and all applied to both the buffered and the
/// streaming path:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>Output tokens.</b> <c>MaxOutputTokens</c> is clamped down to
/// <see cref="AiSettings.MaxOutputTokens"/>. A caller asking for less keeps its smaller number, a
/// caller asking for more (or for nothing at all) gets the configured ceiling. This is a cost bound:
/// output tokens are the expensive half of a chat call.
/// </description></item>
/// <item><description>
/// <b>Wall clock.</b> The call runs under a token linked to the caller's own and cancelled after
/// <see cref="AiSettings.Timeout"/>, so a provider that stops answering cannot hold a request thread
/// indefinitely and a caller that cancels early still wins.
/// </description></item>
/// <item><description>
/// <b>Tool use.</b> While <see cref="AiSettings.AllowTools"/> is false, tools and the tool mode are
/// stripped from the request. A model that is never handed a tool cannot be argued into calling one,
/// which is the difference between "we told it not to" and "it could not". While it is true, each
/// tool is offered only when EVERY registered <see cref="Guardrails.IChatToolPolicy"/> allows it,
/// and a tool marked consequential
/// (<see cref="Guardrails.ChatToolPolicy.ConsequentialPropertyKey"/>) only when the request also
/// names it in <see cref="Guardrails.ChatToolPolicy.ConfirmedToolsPropertyKey"/>. With no policy
/// registered every tool is stripped: the layer fails closed, so a missing policy costs a capability
/// rather than granting one. A response carrying a function call for a tool the request did not
/// offer is refused with a <see cref="ChatGuardrailException"/> (on the streaming path, at the
/// update that carries it), so a function-invocation layer around this client never runs a tool
/// the governance withheld.
/// </description></item>
/// <item><description>
/// <b>Input size.</b> When <see cref="AiSettings.PerCallInputTokenBudget"/> is set, an ESTIMATED
/// input size above the budget fails the call locally instead of paying for it remotely.
/// </description></item>
/// <item><description>
/// <b>Model.</b> The request goes out naming <see cref="AiSettings.Model"/>, and a request that
/// names a different model is refused. Adapters differ in whether a per-request model id overrides
/// the one the client was built with; pinning it here makes <see cref="PromptContract.Model"/>
/// mean the same thing on every provider: the model the prompt was evaluated against, and the
/// only one it may be sent to.
/// </description></item>
/// </list>
/// <para>
/// <b>The input estimate is an estimate.</b> It counts one token per four characters, the usual
/// rough rule for English prose, over the instructions and every message's text, reasoning text,
/// tool results and tool-call arguments (a result or argument that is not a string is counted in
/// its serialized JSON form, the shape it is sent in). A tool returning a large payload therefore
/// counts against the budget like the same text typed by a user. Images, tool schemas,
/// provider-side system additions and non-Latin scripts are still under-counted. Use it as a
/// runaway-input guardrail with headroom, never as a billing figure: the authoritative counts are
/// the provider's, recorded after the fact by <see cref="UsageRecordingChatClient"/>.
/// </para>
/// <para>
/// The options a caller passes are never mutated: each call works on a clone, so a caller reusing
/// one <see cref="ChatOptions"/> instance across requests does not silently inherit this client's
/// clamping.
/// </para>
/// </summary>
public sealed class BoundedChatClient : DelegatingChatClient
{
    /// <summary>
    /// The options Microsoft.Extensions.AI marshals tool values with, minus the indentation: a
    /// provider receives compact JSON, so indented whitespace would only inflate the estimate.
    /// </summary>
    private static readonly JsonSerializerOptions CompactToolJson = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    private readonly AiSettings _settings;
    private readonly IChatToolPolicy[] _toolPolicies;

    /// <summary>Initializes a new instance of the <see cref="BoundedChatClient"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="settings">The bounds to enforce.</param>
    /// <remarks>
    /// No tool policies, which while <see cref="AiSettings.AllowTools"/> is true means every tool is
    /// stripped. Registration refuses that combination outright, so this overload is for a host that
    /// composes the client by hand and does not offer tools.
    /// </remarks>
    public BoundedChatClient(IChatClient innerClient, AiSettings settings)
        : this(innerClient, settings, [])
    {
    }

    /// <summary>Initializes a new instance of the <see cref="BoundedChatClient"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="settings">The bounds to enforce.</param>
    /// <param name="toolPolicies">Every tool policy to consult, all of which must allow a tool for it to be offered.</param>
    public BoundedChatClient(
        IChatClient innerClient,
        AiSettings settings,
        IEnumerable<IChatToolPolicy> toolPolicies)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(toolPolicies);
        _settings = settings;
        _toolPolicies = [.. toolPolicies];
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var materialized = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var bounded = Bound(options);
        EnforceInputBudget(materialized, bounded);

        using var timeout = CreateLinkedTimeout(cancellationToken);

        var response = await base.GetResponseAsync(materialized, bounded, timeout.Token).ConfigureAwait(false);
        RefuseUnofferedToolCalls(response.Messages.SelectMany(static message => message.Contents), bounded);
        return response;
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Bound and budget-check eagerly, outside the iterator: a request that the configuration
        // forbids is refused when it is made, not when somebody starts reading the stream.
        var materialized = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var bounded = Bound(options);
        EnforceInputBudget(materialized, bounded);

        return StreamBoundedAsync(materialized, bounded, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamBoundedAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var timeout = CreateLinkedTimeout(cancellationToken);

        // The timeout covers the whole stream, not just its first update: a provider that opens a
        // response and then stalls is the failure mode a per-call budget exists to bound.
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, timeout.Token).ConfigureAwait(false))
        {
            RefuseUnofferedToolCalls(update.Contents, options);
            yield return update;
        }
    }

    /// <summary>
    /// Estimates the input size of a request, in tokens, the way the budget check does.
    /// </summary>
    /// <param name="messages">The messages about to be sent.</param>
    /// <param name="options">The options about to be sent, whose instructions count too.</param>
    /// <returns>The estimated input token count.</returns>
    public static int EstimateInputTokens(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);

        long characters = options?.Instructions?.Length ?? 0;
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                characters += CountCharacters(content);
            }
        }

        // Four characters per token: the usual rough rule for English prose, and deliberately the
        // cheaper-to-be-wrong direction (an under-count lets a call through, it never blocks one
        // that would have fit).
        return (int)Math.Min((characters + 3) / 4, int.MaxValue);
    }

    /// <summary>
    /// The characters one content item puts on the wire: its text for message and reasoning text,
    /// the result of a tool call and the arguments of one. Anything else (images, provider-specific
    /// items) counts as zero, which is the under-count the type remarks state.
    /// </summary>
    private static long CountCharacters(AIContent content) => content switch
    {
        TextContent text => text.Text?.Length ?? 0,
        TextReasoningContent reasoning => reasoning.Text?.Length ?? 0,
        FunctionResultContent result => CountSerializedCharacters(result.Result),
        FunctionCallContent call => CountSerializedCharacters(call.Arguments),
        _ => 0,
    };

    /// <summary>
    /// The length of a tool result or argument set as the provider receives it: a string as it is,
    /// a <see cref="JsonElement"/> as its raw JSON, anything else serialized with the options
    /// Microsoft.Extensions.AI marshals tool values with, written compact. A value that does not serialize falls back
    /// to its <see cref="object.ToString"/> length, so the estimate never fails a call the provider
    /// adapter might still be able to send.
    /// </summary>
    private static long CountSerializedCharacters(object? value) => value switch
    {
        null => 0,
        string text => text.Length,
        JsonElement element => element.GetRawText().Length,
        _ => CountSerializedObject(value),
    };

    private static long CountSerializedObject(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value, CompactToolJson.GetTypeInfo(value.GetType())).Length;
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            return value.ToString()?.Length ?? 0;
        }
    }

    /// <summary>
    /// Whether the provider can honor the request's tool mode with the tools left after filtering.
    /// A tool mode without tools cannot be honored (and RequireAny would make it an error rather
    /// than a plain answer), and neither can a RequireSpecific mode naming a tool the filter
    /// stripped: the provider rejects a tool_choice for a tool the request does not offer. In both
    /// cases the mode falls back to auto, so the model answers plainly.
    /// </summary>
    private static bool CanHonorToolMode(ChatOptions options) =>
        options.Tools is { } tools
        && (options.ToolMode is not RequiredChatToolMode { RequiredFunctionName: { } required }
            || tools.Any(tool => string.Equals(tool.Name, required, StringComparison.Ordinal)));

    private ChatOptions Bound(ChatOptions? options)
    {
        var bounded = options?.Clone() ?? new ChatOptions();

        bounded.MaxOutputTokens = bounded.MaxOutputTokens is { } requested
            ? Math.Min(requested, _settings.MaxOutputTokens)
            : _settings.MaxOutputTokens;

        if (!_settings.AllowTools)
        {
            bounded.Tools = null;
            bounded.ToolMode = null;
        }
        else
        {
            bounded.Tools = FilterTools(bounded);
            if (!CanHonorToolMode(bounded))
            {
                bounded.ToolMode = null;
            }
        }

        if (_settings.Model is { } pinned)
        {
            if (bounded.ModelId is { } requestedModel && !string.Equals(requestedModel, pinned, StringComparison.Ordinal))
            {
                var setting = $"{AiSettings.SectionName}:{nameof(AiSettings.Model)}";
                throw new InvalidOperationException(
                    $"The request names model '{requestedModel}' but {setting} pins '{pinned}'. The model is part of the "
                    + "prompt contract and is not negotiated per call: align the PromptContract.Model with the "
                    + "configured model, or change the configured model deliberately and re-evaluate.");
            }

            // Stated explicitly so every adapter is asked for the pinned model by name, whether or
            // not it honors a per-request override, and so the model tag on an errored call is
            // never blank.
            bounded.ModelId = pinned;
        }

        return bounded;
    }

    /// <summary>
    /// Narrows the tools on a request to the ones every policy allows and the caller confirmed where
    /// confirmation is required.
    /// </summary>
    /// <param name="bounded">This client's own clone of the options, never the caller's.</param>
    /// <returns>The tools to offer, or <see langword="null"/> when none survive.</returns>
    private List<AITool>? FilterTools(ChatOptions bounded)
    {
        if (bounded.Tools is not { Count: > 0 } requested)
        {
            return null;
        }

        // No policy is not "no restriction": an unanswered question about a capability is answered
        // by withholding it. Registration refuses this combination, so reaching here means the
        // client was composed by hand.
        if (_toolPolicies.Length == 0)
        {
            return null;
        }

        var confirmed = ChatToolPolicy.ReadConfirmedTools(bounded);
        var offered = new List<AITool>(requested.Count);

        foreach (var tool in requested)
        {
            if (!Array.TrueForAll(_toolPolicies, policy => policy.Authorize(tool, bounded) == ToolAuthorization.Allowed))
            {
                continue;
            }

            // The confirmation is checked on top of the policies, never instead of them: a confirmed
            // tool a policy denies stays denied, because a human saying yes to a prompt is not a
            // grant of an authority the application never had.
            if (ChatToolPolicy.IsConsequential(tool) && !confirmed.Contains(tool.Name, StringComparer.Ordinal))
            {
                continue;
            }

            offered.Add(tool);
        }

        return offered.Count == 0 ? null : offered;
    }

    /// <summary>
    /// Throws when the model answered with a call to a tool this request did not offer: one the
    /// filter stripped, one no caller ever declared, or any tool at all while
    /// <see cref="AiSettings.AllowTools"/> is false. The governance decides what is offered, and a
    /// function-invocation layer a host wraps around this client resolves a returned call against
    /// the CALLER's tool list, which still holds every tool the filter withheld; refusing the
    /// response here is what makes "not offered" also mean "not executed".
    /// </summary>
    /// <param name="contents">The content items of a response or of one streamed update.</param>
    /// <param name="bounded">This client's own options, whose <see cref="ChatOptions.Tools"/> is what was offered.</param>
    /// <exception cref="ChatGuardrailException">A function call names a tool that was not offered.</exception>
    private static void RefuseUnofferedToolCalls(IEnumerable<AIContent> contents, ChatOptions bounded)
    {
        foreach (var name in contents.OfType<FunctionCallContent>().Select(static call => call.Name))
        {
            if (bounded.Tools?.Any(tool => string.Equals(tool.Name, name, StringComparison.Ordinal)) != true)
            {
                throw new ChatGuardrailException(
                    $"Refused the response: the model called the tool '{name}', which this request did not offer.");
            }
        }
    }

    private CancellationTokenSource CreateLinkedTimeout(CancellationToken cancellationToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(_settings.Timeout);
        return linked;
    }

    private void EnforceInputBudget(IReadOnlyList<ChatMessage> messages, ChatOptions options)
    {
        if (_settings.PerCallInputTokenBudget is not { } budget)
        {
            return;
        }

        var estimated = EstimateInputTokens(messages, options);
        if (estimated <= budget)
        {
            return;
        }

        var setting = $"{AiSettings.SectionName}:{nameof(AiSettings.PerCallInputTokenBudget)}";
        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The request's estimated input size ({estimated} tokens) exceeds {setting} ({budget} tokens). The estimate is approximate: shorten the prompt or raise the budget deliberately."));
    }
}
