using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Redis;

/// <summary>
/// Sends the cache's and the lock's Redis commands through the connection's
/// <see cref="RedisOutageCircuit"/>, the one the counter store uses, so an outage costs one client
/// timeout per open window instead of one per command.
/// </summary>
/// <remarks>
/// A command that is not sent fails with a <see cref="RedisConnectionException"/>, the exception an
/// unreachable server raises, so a caller degrades the same way whether the command was tried or not.
/// </remarks>
/// <param name="connection">The Redis connection.</param>
/// <param name="timeProvider">The clock of the circuit's window; the system clock when omitted.</param>
internal sealed class RedisOutageGuard(IConnectionMultiplexer connection, TimeProvider? timeProvider = null)
{
    private readonly RedisOutageCircuit _circuit = RedisOutageCircuit.For(connection);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Gets the database the guarded commands run on.</summary>
    public IDatabase Database => connection.GetDatabase();

    /// <summary>The failure of a command the open circuit held back.</summary>
    /// <returns>The exception.</returns>
    public static RedisConnectionException NotSent() => new(
        ConnectionFailureType.UnableToConnect,
        CommandFlags.None,
        "Redis did not answer a moment ago, so this command was not sent. The next attempt follows within seconds.",
        innerException: null,
        CommandStatus.WaitingToBeSent);

    /// <summary>Whether a read, or an attempt that has a fallback, may be sent now.</summary>
    /// <returns><see langword="false"/> while the circuit is open.</returns>
    public bool MayRead() => _circuit.ShouldAttempt(_timeProvider);

    /// <summary>
    /// Whether a write or a removal may be sent now. Unlike a read it has no fallback, so it is held
    /// back only when the client also reports that it is not connected: a revocation issued right after
    /// recovery reaches Redis although the circuit is still open.
    /// </summary>
    /// <returns><see langword="false"/> while the circuit is open and the client is disconnected.</returns>
    public bool MayWrite() => _circuit.ShouldAttemptWrite(connection, _timeProvider);

    /// <summary>Sends a read, or an attempt that has a fallback.</summary>
    /// <typeparam name="T">The reply type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="RedisConnectionException">The circuit is open.</exception>
    public Task<T> ReadAsync<T>(Func<Task<T>> command, CancellationToken cancellationToken = default) =>
        MayRead() ? SendAsync(command, cancellationToken) : Task.FromException<T>(NotSent());

    /// <summary>Sends a write or a removal.</summary>
    /// <typeparam name="T">The reply type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="RedisConnectionException">The circuit is open and the client is disconnected.</exception>
    public Task<T> WriteAsync<T>(Func<Task<T>> command, CancellationToken cancellationToken = default) =>
        MayWrite() ? SendAsync(command, cancellationToken) : Task.FromException<T>(NotSent());

    /// <summary>
    /// Sends a command whatever the circuit says, and reports its outcome to the circuit: an answer
    /// closes it, a fault opens it, and a caller that gave up says nothing about Redis.
    /// </summary>
    /// <typeparam name="T">The reply type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The reply.</returns>
    public async Task<T> SendAsync<T>(Func<Task<T>> command, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await command().ConfigureAwait(false);
            _circuit.RecordSuccess();
            return reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // An error reply (a wrong type, a server that is loading) came from a server that answers,
            // so there is no timeout to save the next caller from.
            if (ex is RedisServerException)
            {
                _circuit.RecordSuccess();
            }
            else
            {
                _circuit.RecordFault(_timeProvider);
            }

            throw;
        }
    }
}
