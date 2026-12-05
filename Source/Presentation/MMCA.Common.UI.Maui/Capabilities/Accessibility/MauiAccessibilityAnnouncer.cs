using MMCA.Common.UI.Services.Capabilities.Accessibility;

namespace MMCA.Common.UI.Maui.Capabilities.Accessibility;

/// <summary>
/// MAUI <see cref="IAccessibilityAnnouncer"/> over <c>SemanticScreenReader.Default</c>
/// (TalkBack / VoiceOver / Narrator). Silent no-op when no screen reader is active.
/// </summary>
public sealed class MauiAccessibilityAnnouncer : IAccessibilityAnnouncer
{
    /// <inheritdoc />
    public Task AnnounceAsync(string message, CancellationToken cancellationToken = default)
    {
        try
        {
            SemanticScreenReader.Default.Announce(message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No screen-reader integration on this platform, or any other platform fault: drop the
            // announcement rather than fail the caller over an assistive extra.
        }

        return Task.CompletedTask;
    }
}
