using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MudBlazor;

namespace MMCA.Common.UI.Services;

/// <summary>
/// The framework's snackbar configuration, applied by <c>AddUIShared</c> on every head (web server,
/// WebAssembly client and MAUI alike): toasts at the top centre, at most three on screen. The cap is
/// framework behaviour rather than app styling, because <see cref="MudToastService"/> evicts the
/// oldest pinned toast against <see cref="SnackbarConfiguration.MaxDisplayedSnackbars"/>, so every
/// head has to agree on it.
/// <para>
/// Registered as the FIRST configure step for <see cref="SnackbarConfiguration"/>, so it is a default
/// rather than a decision: anything the host configures (<c>AddMudServices(config =&gt; ...)</c>
/// before or after <c>AddUIShared</c>, <c>MmcaBlazorWebHostOptions.ConfigureMudServices</c>, or a
/// plain <c>services.Configure&lt;SnackbarConfiguration&gt;</c>) runs after it and wins. A
/// parameterless <c>AddMudServices()</c> configures nothing, so the defaults stand.
/// </para>
/// </summary>
internal sealed class SnackbarDefaults : IConfigureOptions<SnackbarConfiguration>
{
    /// <summary>Most toasts on screen at once; the rest queue.</summary>
    internal const int MaxDisplayedSnackbars = 3;

    /// <summary>Where toasts appear.</summary>
    internal static string PositionClass => Defaults.Classes.Position.TopCenter;

    /// <inheritdoc />
    public void Configure(SnackbarConfiguration options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PositionClass = PositionClass;
        options.MaxDisplayedSnackbars = MaxDisplayedSnackbars;
    }

    /// <summary>
    /// Inserts the defaults ahead of every other <see cref="SnackbarConfiguration"/> configure step
    /// already registered, once, however often <c>AddUIShared</c> runs.
    /// </summary>
    /// <param name="services">The service collection.</param>
    internal static void Register(IServiceCollection services)
    {
        if (services.Any(descriptor => descriptor.ImplementationType == typeof(SnackbarDefaults)))
        {
            return;
        }

        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<SnackbarConfiguration>, SnackbarDefaults>());
    }
}
