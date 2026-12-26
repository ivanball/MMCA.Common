namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Decides which background work of this host is held back. After its databases were restored to an
/// earlier moment an application has to check its data before events go out again, saved commands run and
/// sweeps delete; this is the switch it holds the background work with until it has.
/// </summary>
/// <remarks>
/// <para>
/// <b>Default.</b> <c>AddInfrastructure</c> registers an implementation that reads the
/// <c>BackgroundWork</c> configuration section and holds nothing while the section is absent. A
/// configuration that reloads lifts the hold while the program runs. An application replaces it with its
/// own, for example one that reads a mark in its database, with
/// <c>services.AddSingleton&lt;IBackgroundWorkHold, MyHold&gt;()</c>, before or after
/// <c>AddInfrastructure</c>. The background services are singletons, so the implementation must be one
/// too: it opens a scope of its own for each read when it needs a scoped service.
/// </para>
/// <para>
/// <b>Who asks.</b> The outbox processor, the internal-command processor, its lanes, the scheduler and the
/// sweeps ask before every cycle, so an answer has to be cheap. While their kind is held they touch no
/// row (no claim, no attempt used, no due moment moved, no schedule registered) and ask again every five
/// seconds. Work that already started is finished. A message receiver asks once, before it takes its first
/// message; a broker transport of an application's own has to ask by itself. A
/// <c>PeriodicBackgroundService</c> of an application's own is held only when it returns this from its
/// <c>WorkHold</c>.
/// </para>
/// <para>
/// <b>An answer that cannot be read holds.</b> When this throws, every kind counts as held until it
/// answers again.
/// </para>
/// <para>
/// <b>Limits.</b> What a request does itself is not held, which includes an event that is delivered inside
/// the process of the request. A receiver that already runs goes on until the next start of the program.
/// The numbers of identity columns are not moved.
/// </para>
/// </remarks>
public interface IBackgroundWorkHold
{
    /// <summary>
    /// Gets the internal commands that run although <see cref="BackgroundWorkKinds.InternalCommands"/> is
    /// held, by the command type saved in the queue: the name of the command's
    /// <c>[InternalCommandName]</c>, or its assembly-qualified type name when it has none. Only they run
    /// while the kind is held; the list means nothing while it is not.
    /// </summary>
    IReadOnlyCollection<string> CommandsAllowedWhileHeld { get; }

    /// <summary>Returns the kinds of background work that are held now.</summary>
    /// <param name="cancellationToken">Cancelled when the host stops.</param>
    /// <returns>The held kinds; <see cref="BackgroundWorkKinds.None"/> when nothing is held.</returns>
    ValueTask<BackgroundWorkKinds> GetHeldAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The kinds of background work an <see cref="IBackgroundWorkHold"/> can hold back. Kinds combine, so an
/// application can let one kind go on before the others.
/// </summary>
[Flags]
public enum BackgroundWorkKinds
{
    /// <summary>Nothing is held: all background work runs.</summary>
    None = 0,

    /// <summary>The outbox processor: events written with a save are not delivered.</summary>
    Outbox = 1,

    /// <summary>The message receivers of the broker transports: no message is taken from a queue.</summary>
    Receivers = 2,

    /// <summary>
    /// The internal-command queue and its dedicated lanes, except the commands in
    /// <see cref="IBackgroundWorkHold.CommandsAllowedWhileHeld"/>.
    /// </summary>
    InternalCommands = 4,

    /// <summary>The scheduler: no <see cref="IScheduledJob"/> is registered in its table and none runs.</summary>
    ScheduledJobs = 8,

    /// <summary>The periodic sweeps that change data, such as the retention sweeps of the framework.</summary>
    Sweeps = 16,

    /// <summary>Every kind.</summary>
    All = Outbox | Receivers | InternalCommands | ScheduledJobs | Sweeps,
}
