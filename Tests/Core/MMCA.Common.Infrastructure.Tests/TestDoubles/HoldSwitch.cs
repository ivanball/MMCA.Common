using System.Collections.Concurrent;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Tests.TestDoubles;

/// <summary>
/// An <see cref="IBackgroundWorkHold"/> a test sets and lifts while the services run, which counts how
/// often it was asked.
/// </summary>
/// <param name="held">The kinds held at first.</param>
internal sealed class HoldSwitch(BackgroundWorkKinds held = BackgroundWorkKinds.None) : IBackgroundWorkHold
{
    private volatile BackgroundWorkKinds _held = held;
    private volatile Exception? _failure;
    private volatile IReadOnlyCollection<string> _allowed = [];
    private int _reads;

    /// <summary>Gets or sets the held kinds.</summary>
    public BackgroundWorkKinds Held
    {
        get => _held;
        set => _held = value;
    }

    /// <summary>Gets or sets what every read throws, or <see langword="null"/>.</summary>
    public Exception? Failure
    {
        get => _failure;
        set => _failure = value;
    }

    /// <summary>Gets how often the hold was asked.</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>Gets the calls of <see cref="WhenReadAsync"/> still waiting.</summary>
    private ConcurrentQueue<(int Count, TaskCompletionSource Source)> Waiters { get; } = new();

    /// <inheritdoc />
    public IReadOnlyCollection<string> CommandsAllowedWhileHeld => _allowed;

    /// <summary>Sets the allowed command types.</summary>
    /// <param name="commandTypes">The stored command types.</param>
    /// <returns>This switch.</returns>
    public HoldSwitch Allow(params string[] commandTypes)
    {
        _allowed = commandTypes;
        return this;
    }

    /// <summary>Completes once the hold was asked <paramref name="more"/> more times.</summary>
    /// <param name="more">How many further questions to wait for.</param>
    /// <returns>The task.</returns>
    public Task WhenReadAsync(int more)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiters.Enqueue((Reads + more, source));
        return source.Task;
    }

    /// <inheritdoc />
    public ValueTask<BackgroundWorkKinds> GetHeldAsync(CancellationToken cancellationToken)
    {
        var reads = Interlocked.Increment(ref _reads);
        foreach (var (count, source) in Waiters)
        {
            if (reads >= count)
            {
                source.TrySetResult();
            }
        }

        return _failure is { } failure
            ? ValueTask.FromException<BackgroundWorkKinds>(failure)
            : ValueTask.FromResult(_held);
    }
}
