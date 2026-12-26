using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// Configuration of the default <see cref="IBackgroundWorkHold"/>, bound from the <c>BackgroundWork</c>
/// section. Without the section nothing is held. A value or a key the section does not know fails the
/// host at start: a hold that is misspelled must not read as no hold.
/// </summary>
public sealed class BackgroundWorkSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "BackgroundWork";

    /// <summary>
    /// Gets the kinds of background work that are held, as one comma-separated value, for example
    /// <c>"Outbox, Receivers"</c> or <c>"All"</c>. Defaults to <see cref="BackgroundWorkKinds.None"/>.
    /// Removing the value from a configuration source that reloads lifts the hold without a restart.
    /// </summary>
    public BackgroundWorkKinds Held { get; init; }

    /// <summary>
    /// Gets the command types, as saved in the queue, that run although
    /// <see cref="BackgroundWorkKinds.InternalCommands"/> is held (see
    /// <see cref="IBackgroundWorkHold.CommandsAllowedWhileHeld"/>).
    /// </summary>
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];
}
