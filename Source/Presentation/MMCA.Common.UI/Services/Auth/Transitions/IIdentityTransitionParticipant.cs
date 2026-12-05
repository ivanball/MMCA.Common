namespace MMCA.Common.UI.Services.Auth.Transitions;

/// <summary>
/// Clears client-side state that belongs to the account the shell was signed in as, run by
/// <see cref="JwtAuthenticationStateProvider"/> on every <see cref="IdentityTransition"/> (sign-in,
/// sign-out, a session ended on the server) and never on an observed anonymous state. Register an
/// implementation with <c>services.TryAddEnumerable(ServiceDescriptor.Scoped&lt;IIdentityTransitionParticipant, T&gt;())</c>;
/// the framework registers one for what it owns (the device-local document cache), and an app adds one
/// per store of its own (memoized lookups, scheduled local notifications, device preferences).
/// </summary>
/// <remarks>
/// <para>
/// Each participant is isolated: one that throws, or runs past the provider's bound, is logged and
/// skipped, and the others still run. On sign-in and sign-out the provider awaits the participants
/// before it reports the new state; on <see cref="IdentityTransition.SessionEnded"/> the event handler
/// cannot await, so they run in the background after the state already reads anonymous.
/// </para>
/// <para>
/// THREADING: a participant may be invoked off the renderer's thread (on MAUI a session ended on the
/// server is raised from a background continuation). Touch only thread-safe state, or marshal to the
/// renderer yourself; <c>ScopedMemo&lt;T&gt;.Invalidate</c> is safe from any thread.
/// </para>
/// </remarks>
public interface IIdentityTransitionParticipant
{
    /// <summary>Forgets this participant's state for the account that is no longer current.</summary>
    /// <param name="transition">Which definitive transition happened.</param>
    /// <param name="cancellationToken">Signalled when the provider's per-participant bound elapses.</param>
    /// <returns>A task that completes when the state is forgotten.</returns>
    Task OnIdentityTransitionAsync(IdentityTransition transition, CancellationToken cancellationToken);
}
