using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using MMCA.Common.AI.Guardrails;

namespace MMCA.Common.AI.Chat;

/// <summary>
/// Redacts the request with every registered <see cref="IChatRequestRedactor"/>, then runs every
/// registered <see cref="IChatGuardrail"/> over the redacted request on the way out and over the
/// answer on the way back, and throws <see cref="ChatGuardrailException"/> on the first block.
/// <para>
/// The layer is only in the pipeline when the application registered at least one guardrail or one
/// redactor, so a host that adopts neither keeps the chain it had. It sits inside the bounds (a call
/// the configuration forbids is refused before a guardrail is asked about it) and outside usage
/// recording (a blocked request never reaches the provider, so it has no cost to record).
/// </para>
/// <para>
/// Redaction runs FIRST, on both paths, and its output is what the guardrails inspect and what the
/// provider is sent. A guardrail therefore never has to reason about text a redactor was going to
/// remove anyway, and nothing downstream of this layer can see the original.
/// </para>
/// </summary>
/// <remarks>
/// The streaming path inspects the request and each update as it arrives, and a block ends the
/// stream at that update. What it does NOT do is inspect the assembled answer: an update is a
/// fragment, and accumulating a whole streamed answer before releasing any of it defeats the reason
/// a caller chose streaming. A guardrail that needs context across updates reports a bounded
/// <see cref="IChatGuardrail.StreamedHoldBackCharacters"/> window instead: the last N characters
/// stay unreleased, each update is inspected joined to that tail, and an update is yielded only once
/// its text has left the window, so the latency cost is N characters rather than the whole answer.
/// With every window at <c>0</c> each update is yielded as soon as it is inspected.
/// </remarks>
public sealed class GuardrailChatClient : DelegatingChatClient
{
    private readonly IChatGuardrail[] _guardrails;
    private readonly IChatRequestRedactor[] _redactors;

    /// <summary>Initializes a new instance of the <see cref="GuardrailChatClient"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="guardrails">Every guardrail to run, in registration order.</param>
    public GuardrailChatClient(IChatClient innerClient, IEnumerable<IChatGuardrail> guardrails)
        : this(innerClient, guardrails, [])
    {
    }

    /// <summary>Initializes a new instance of the <see cref="GuardrailChatClient"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="guardrails">Every guardrail to run, in registration order.</param>
    /// <param name="redactors">Every redactor to apply, in registration order, before any guardrail runs.</param>
    public GuardrailChatClient(
        IChatClient innerClient,
        IEnumerable<IChatGuardrail> guardrails,
        IEnumerable<IChatRequestRedactor> redactors)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(guardrails);
        ArgumentNullException.ThrowIfNull(redactors);
        _guardrails = [.. guardrails];
        _redactors = [.. redactors];
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Materialized once: the redactors, the guardrails and the inner client must see the same
        // messages, and a caller is free to hand us a lazily generated sequence.
        var inspected = Redact(Materialize(messages));

        await InspectRequestAsync(inspected, options, cancellationToken).ConfigureAwait(false);

        var response = await base.GetResponseAsync(inspected, options, cancellationToken).ConfigureAwait(false);

        foreach (var guardrail in _guardrails)
        {
            var verdict = await guardrail
                .InspectResponseAsync(response, options, cancellationToken)
                .ConfigureAwait(false);

            if (!verdict.IsAllowed)
            {
                throw new ChatGuardrailException(verdict.Reason ?? GuardrailVerdict.UnspecifiedReason);
            }
        }

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var inspected = Redact(Materialize(messages));

        await InspectRequestAsync(inspected, options, cancellationToken).ConfigureAwait(false);

        // Read once per call: a guardrail's window is fixed for the stream it inspects.
        var windows = Array.ConvertAll(_guardrails, guardrail => Math.Max(0, guardrail.StreamedHoldBackCharacters));
        var window = windows.Length == 0 ? 0 : windows.Max();

        // The held updates, oldest first, with the text length each contributes to heldText. The
        // release rule keeps at least the last `window` characters held, so every tail a guardrail
        // asks for lies inside heldText.
        var held = new Queue<(ChatResponseUpdate Update, int Length)>();
        var heldText = new StringBuilder();

        await foreach (var update in base.GetStreamingResponseAsync(inspected, options, cancellationToken).ConfigureAwait(false))
        {
            // Inspected BEFORE it is yielded: once the caller has the fragment, refusing it is a
            // statement rather than a control, so the block has to happen on this side of the yield.
            await InspectUpdateAsync(update, windows, heldText, options, cancellationToken).ConfigureAwait(false);

            if (window == 0)
            {
                yield return update;
                continue;
            }

            var text = update.Text;
            held.Enqueue((update, text.Length));
            heldText.Append(text);

            // An update leaves once the text after it still fills the window: no later match of at
            // most `window` characters can reach back into it.
            while (held.Count > 0 && heldText.Length - held.Peek().Length >= window)
            {
                var (released, length) = held.Dequeue();
                heldText.Remove(0, length);
                yield return released;
            }
        }

        // The provider finished and every held update was inspected: release the rest in order.
        while (held.Count > 0)
        {
            yield return held.Dequeue().Update;
        }
    }

    /// <summary>
    /// Runs every guardrail over one streamed update, handing a windowed guardrail the update joined
    /// to its held tail, and throws on the first block.
    /// </summary>
    private async Task InspectUpdateAsync(
        ChatResponseUpdate update,
        int[] windows,
        StringBuilder heldText,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < _guardrails.Length; index++)
        {
            var candidate = windows[index] > 0 && heldText.Length > 0
                ? WithTail(update, heldText, windows[index])
                : update;

            var verdict = await _guardrails[index]
                .InspectStreamedUpdateAsync(candidate, options, cancellationToken)
                .ConfigureAwait(false);

            if (!verdict.IsAllowed)
            {
                throw new ChatGuardrailException(verdict.Reason ?? GuardrailVerdict.UnspecifiedReason);
            }
        }
    }

    /// <summary>
    /// The update a windowed guardrail inspects: the last <paramref name="characters"/> held
    /// characters as a leading <see cref="TextContent"/>, then the update's own contents.
    /// </summary>
    private static ChatResponseUpdate WithTail(ChatResponseUpdate update, StringBuilder heldText, int characters)
    {
        var length = Math.Min(characters, heldText.Length);
        var tail = heldText.ToString(heldText.Length - length, length);

        return new ChatResponseUpdate(update.Role, [new TextContent(tail), .. update.Contents])
        {
            AuthorName = update.AuthorName,
            ResponseId = update.ResponseId,
            MessageId = update.MessageId,
            CreatedAt = update.CreatedAt,
            FinishReason = update.FinishReason,
            ModelId = update.ModelId,
            AdditionalProperties = update.AdditionalProperties,
        };
    }

    private static IReadOnlyList<ChatMessage> Materialize(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        return messages as IReadOnlyList<ChatMessage> ?? [.. messages];
    }

    private IReadOnlyList<ChatMessage> Redact(IReadOnlyList<ChatMessage> messages)
    {
        var current = messages;
        foreach (var redactor in _redactors)
        {
            current = redactor.Redact(current);
        }

        return current;
    }

    private async Task InspectRequestAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        foreach (var guardrail in _guardrails)
        {
            var verdict = await guardrail
                .InspectRequestAsync(messages, options, cancellationToken)
                .ConfigureAwait(false);

            if (!verdict.IsAllowed)
            {
                throw new ChatGuardrailException(verdict.Reason ?? GuardrailVerdict.UnspecifiedReason);
            }
        }
    }
}
