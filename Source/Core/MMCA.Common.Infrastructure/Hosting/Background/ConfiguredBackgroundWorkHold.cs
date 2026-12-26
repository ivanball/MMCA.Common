using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// The default <see cref="IBackgroundWorkHold"/>: answers from <see cref="BackgroundWorkSettings"/> as they
/// are now, so a configuration that reloads sets and lifts the hold while the program runs. A reload that
/// brings an invalid value makes the read throw, which holds everything until it is corrected.
/// </summary>
/// <param name="settings">The settings, read again on every call.</param>
internal sealed class ConfiguredBackgroundWorkHold(IOptionsMonitor<BackgroundWorkSettings> settings) : IBackgroundWorkHold
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> CommandsAllowedWhileHeld => settings.CurrentValue.AllowedCommands;

    /// <inheritdoc />
    public ValueTask<BackgroundWorkKinds> GetHeldAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(settings.CurrentValue.Held);
}
