namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// The service provider of the Blazor Server circuit whose inbound activity (circuit start, a UI event,
/// a JS-to-.NET call, a navigation) is running on the current async flow, or <see langword="null"/>
/// outside one (an SSR prerender, a background service). Set by
/// <see cref="CircuitServicesAccessorHandler"/>; the value flows with the execution context, so the
/// awaits and timers a component starts keep it, and two circuits never see each other's.
/// <para>
/// It lets a service that <c>IHttpClientFactory</c> builds in its own handler scope reach the calling
/// circuit's scoped instances (the pattern Microsoft documents for reaching circuit services from a
/// different DI scope). <see cref="CircuitRoutedTokenStorage"/> is the one reader.
/// </para>
/// </summary>
internal static class CircuitServicesAccessor
{
    private static readonly AsyncLocal<IServiceProvider?> CurrentServices = new();

    /// <summary>Gets or sets the calling circuit's scoped service provider.</summary>
    internal static IServiceProvider? Current
    {
        get => CurrentServices.Value;
        set => CurrentServices.Value = value;
    }
}
