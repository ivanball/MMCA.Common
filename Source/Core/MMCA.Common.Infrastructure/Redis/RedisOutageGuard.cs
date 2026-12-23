using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure.Redis;

/// <summary>
/// Sends the cache's and the lock's Redis commands through the connection's
/// <see cref="RedisOutageCircuit"/>, the one the counter store uses, so an outage costs one client
/// timeout per open window instead of one per command.
/// </summary>
/// <remarks>
/// <para>
/// A command is held back only while the circuit is open AND the client reports that it is not
/// connected. The open circuit alone is a suspicion, left by one slow command, and these callers have
/// more to lose than time: a deleted-user, ended-view or lockout marker that is not read counts as
/// absent, and a revocation that is not written is lost. As soon as the connection is back, every
/// command is sent again.
/// </para>
/// <para>
/// A command that is held back fails with a <see cref="RedisConnectionException"/>, the exception an
/// unreachable server raises, so a caller degrades the same way whether the command was tried or not.
/// </para>
/// </remarks>
/// <param name="connection">The Redis connection.</param>
/// <param name="timeProvider">The clock of the circuit's window; the system clock when omitted.</param>
internal sealed class RedisOutageGuard(IConnectionMultiplexer connection, TimeProvider? timeProvider = null)
{
    private readonly RedisOutageCircuit _circuit = RedisOutageCircuit.For(connection);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Gets the database the guarded commands run on.</summary>
    public IDatabase Database => connection.GetDatabase();

    /// <summary>
    /// Whether a command may be sent now. Asked only by a caller that goes on to send one: while the
    /// client is disconnected, the first to ask after the window is the one that probes.
    /// </summary>
    /// <returns><see langword="false"/> while the circuit is open and the client is disconnected.</returns>
    public bool MaySend() => _circuit.ShouldAttemptWhenConnected(connection, _timeProvider);

    /// <summary>Sends a command unless it is held back.</summary>
    /// <typeparam name="T">The reply type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="RedisConnectionException">The circuit is open and the client is disconnected.</exception>
    public async Task<T> SendAsync<T>(Func<Task<T>> command, CancellationToken cancellationToken = default)
    {
        // Before the circuit is asked, so a caller that gave up never takes the probe.
        cancellationToken.ThrowIfCancellationRequested();

        return MaySend()
            ? await SendAlwaysAsync(command).ConfigureAwait(false)
            : throw new RedisConnectionException(
                ConnectionFailureType.UnableToConnect,
                CommandFlags.None,
                "Redis is not connected and did not answer a moment ago, so this command was not sent. The next attempt follows within seconds.",
                innerException: null,
                CommandStatus.WaitingToBeSent);
    }

    /// <summary>
    /// Sends a command whatever the circuit says, and reports its outcome to the circuit: an answer
    /// closes it, a lost connection or a timeout opens it, and any other failure (an entry over the
    /// reader's limit, a caller that gave up) says nothing about Redis.
    /// </summary>
    /// <typeparam name="T">The reply type.</typeparam>
    /// <param name="command">The command.</param>
    /// <returns>The reply.</returns>
    public async Task<T> SendAlwaysAsync<T>(Func<Task<T>> command)
    {
        try
        {
            var reply = await command().ConfigureAwait(false);
            _circuit.RecordSuccess();
            return reply;
        }
        catch (RedisServerException)
        {
            // An error reply (a wrong type, a server out of memory) is an answer.
            _circuit.RecordSuccess();
            throw;
        }
        catch (Exception ex) when (ex is RedisConnectionException or TimeoutException)
        {
            _circuit.RecordFault(_timeProvider);
            throw;
        }
    }
}
