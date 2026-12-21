namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// The one process-wide gate that <see cref="SqlServerIntegrationTestFixtureBase{TEntryPoint}"/> and
/// <see cref="CrossServiceFixtureBase"/> take for their whole life. Both pass every host setting through
/// process environment variables, which every fixture of the process reads and writes, so a second
/// fixture alive beside the first would overwrite the settings the first host still reads. A fixture takes
/// the gate as the first step of <c>InitializeAsync</c> and lets it go at the end of <c>DisposeAsync</c>
/// (or when its initialisation throws), so such fixtures run one at a time.
/// </summary>
internal static class ProcessEnvironmentGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // The type name of the fixture holding the gate, for the timeout message only.
    private static string? _holder;

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the gate and records <paramref name="fixtureType"/> as
    /// its holder.
    /// </summary>
    /// <param name="fixtureType">The type of the fixture taking the gate.</param>
    /// <param name="timeout">How long to wait before giving up.</param>
    /// <param name="cancellationToken">Ends the wait early, so a cancelled run does not sit out the timeout.</param>
    /// <exception cref="TimeoutException">The gate was not let go within <paramref name="timeout"/>.</exception>
    internal static async Task EnterAsync(Type fixtureType, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await Gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            var holder = Volatile.Read(ref _holder) ?? "another fixture";
            throw new TimeoutException(
                $"{NameOf(fixtureType)} waited {timeout} for the process environment held by {holder}. " +
                "Fixtures that push settings through the process environment cannot be alive at the same time in one " +
                "process, so two of them on one test class or collection wait for each other until this timeout; " +
                "a long suite can raise EnvironmentGateTimeout instead.");
        }

        Volatile.Write(ref _holder, NameOf(fixtureType));
    }

    /// <summary>Lets the gate go. Call it once for each successful <see cref="EnterAsync"/>.</summary>
    internal static void Exit()
    {
        Volatile.Write(ref _holder, null);
        Gate.Release();
    }

    private static string NameOf(Type fixtureType) => fixtureType.FullName ?? fixtureType.Name;
}
