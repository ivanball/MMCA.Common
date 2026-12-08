using Microsoft.Extensions.AI;

namespace MMCA.Common.AI.Chat;

/// <summary>
/// The extension point an application implements to inspect what goes to the model and what comes
/// back, and to refuse either.
/// <para>
/// The framework ships the extension point, two opt-in domain-neutral guardrails
/// (<c>AddPiiRedactionGuardrail</c>, <c>AddContentPolicyGuardrail</c>) and no domain policy (ADR-120).
/// What counts as an off-topic answer or a disallowed topic is an application decision that depends on
/// the data the application holds and the jurisdiction it operates in, so such a rule baked into a
/// shared package would be wrong somewhere by construction. Register one
/// implementation per concern; every registered guardrail runs, and the first block stops the call.
/// </para>
/// </summary>
/// <remarks>
/// A guardrail runs on the hot path of every chat call, so an implementation that needs a remote
/// classifier should carry its own timeout: it inherits the caller's token, not a budget of its own.
/// </remarks>
public interface IChatGuardrail
{
    /// <summary>Inspects an outgoing request before it reaches the model.</summary>
    /// <param name="messages">The messages about to be sent.</param>
    /// <param name="options">The options the call carries, including the prompt contract, if any.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A verdict; a block stops the call before the provider is reached.</returns>
    ValueTask<GuardrailVerdict> InspectRequestAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        CancellationToken cancellationToken);

    /// <summary>Inspects a completed response before it reaches the caller.</summary>
    /// <param name="response">The response the model returned.</param>
    /// <param name="options">The options the call carried.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A verdict; a block stops the response from being returned.</returns>
    ValueTask<GuardrailVerdict> InspectResponseAsync(
        ChatResponse response,
        ChatOptions? options,
        CancellationToken cancellationToken);

    /// <summary>
    /// Inspects one streamed update before it reaches the caller. Allows by default, so a guardrail
    /// written before this member existed keeps compiling and keeps its streaming behavior.
    /// </summary>
    /// <param name="update">The update about to be yielded.</param>
    /// <param name="options">The options the call carried.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A verdict; a block ends the stream at this update.</returns>
    /// <remarks>
    /// An update is a fragment, not an answer: a rule that needs the whole text has to accumulate it
    /// in the implementation, because this member is handed the pieces as they arrive. Blocking here
    /// stops the stream from that point on, and the caller has already seen everything yielded
    /// before it.
    /// </remarks>
    ValueTask<GuardrailVerdict> InspectStreamedUpdateAsync(
        ChatResponseUpdate update,
        ChatOptions? options,
        CancellationToken cancellationToken) => ValueTask.FromResult(GuardrailVerdict.Allow);

    /// <summary>
    /// How many trailing characters of a streamed answer this guardrail needs held back unreleased,
    /// so that a rule matching across two updates still sees the match whole. <c>0</c> by default,
    /// which keeps the per-update behavior: each update is inspected on its own and released at once.
    /// </summary>
    /// <remarks>
    /// When any registered guardrail reports a window greater than <c>0</c>,
    /// <see cref="GuardrailChatClient"/> releases an update only once its text has left the largest
    /// window, and hands each guardrail that reported a window the update with the last N characters
    /// before it (still unreleased) prepended as a leading <see cref="TextContent"/>, so
    /// <see cref="ChatResponseUpdate.Text"/> reads as that tail joined to the fragment. A guardrail
    /// reporting <c>0</c> keeps receiving the update exactly as the provider produced it. A block
    /// ends the stream before any held update is released. A match longer than the window can
    /// straddle text already released and is not seen whole.
    /// </remarks>
    int StreamedHoldBackCharacters => 0;
}
