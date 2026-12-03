namespace MMCA.Common.Application.InternalCommands;

/// <summary>
/// An optional callback the internal-command processor runs after it dead-letters a command of type
/// <typeparamref name="TCommand"/>, so the feature that scheduled the command can record that its
/// work was abandoned (for example, mark the aggregate it was driving as failed) instead of leaving
/// that aggregate in a state that waits forever.
/// </summary>
/// <typeparam name="TCommand">The internal command type this callback is for.</typeparam>
/// <remarks>
/// <para>
/// <b>When it runs.</b> Once, after the dead-letter stamp has been written under this replica's
/// claim, for a row whose payload still deserializes as <typeparamref name="TCommand"/> (a row
/// dead-lettered because its type or payload cannot be read has no typed command to hand over). It
/// runs in a fresh DI scope with the scheduling user, tenant and correlation id restored, like the
/// command itself, but NOT through the command pipeline and not in the dead-letter stamp's
/// transaction.
/// </para>
/// <para>
/// <b>Best-effort.</b> An exception is logged and swallowed: the row is already dead-lettered and
/// the processor does not retry the callback. A callback must therefore be idempotent and cheap,
/// and must not schedule more internal commands to make up for the abandoned one.
/// </para>
/// <para>
/// <b>Requeue.</b> Requeuing the dead-lettered row (<see cref="IInternalCommandAdministration.RequeueAsync"/>)
/// runs the command again and does not undo what the callback recorded; a command whose handler
/// can complete the work after a requeue decides itself whether it restores the earlier state.
/// </para>
/// <para>
/// Register with <c>services.AddScoped&lt;IInternalCommandDeadLetterHandler&lt;MyCommand&gt;, MyHandler&gt;()</c>.
/// Every registration for the command type runs; one that throws does not stop the others.
/// </para>
/// </remarks>
public interface IInternalCommandDeadLetterHandler<in TCommand>
    where TCommand : IInternalCommand
{
    /// <summary>Records that <paramref name="command"/> was dead-lettered.</summary>
    /// <param name="command">The abandoned command, deserialized from its row.</param>
    /// <param name="notice">Why and after how many attempts the row was abandoned.</param>
    /// <param name="cancellationToken">Cancelled on host shutdown.</param>
    /// <returns>A task that completes when the callback has run.</returns>
    Task HandleAsync(TCommand command, InternalCommandDeadLetterNotice notice, CancellationToken cancellationToken = default);
}
