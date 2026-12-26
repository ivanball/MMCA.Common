using System.Globalization;
using Microsoft.JSInterop;
using MMCA.Common.Shared.Globalization;

namespace MMCA.Common.UI.Services.Culture;

/// <summary>
/// Blazor WebAssembly culture bootstrap (ADR-027). Resolves the culture the way the server's request
/// localization did during SSR prerender (a <c>?culture=</c> in the address, then the ASP.NET culture
/// cookie, then the browser's preferred languages, which is what the browser sends as
/// <c>Accept-Language</c>, then <see cref="SupportedCultures.Default"/>) and sets the thread default cultures <b>before</b> the WASM
/// host runs, so the interactive client renders in the same language the server prerendered — no
/// locale flash and no prerender/hydration mismatch. Call from the <c>.Client</c> <c>Program.cs</c>
/// after <c>builder.Build()</c> and before <c>host.RunAsync()</c>.
/// <para>
/// The cookie wins over the browser's languages: it is written by the culture switch and, for a signed-in user, from the
/// stored profile preference on sign-in, so a chosen language is never overridden by the browser's.
/// Without the browser-language step a Spanish browser with no cookie got a Spanish server render and
/// an English WebAssembly one (Store run 6 D4).
/// </para>
/// </summary>
public static class MmcaCultureBootstrap
{
    /// <summary>
    /// How many browser languages are tried, in order: the server's request localization tries at most
    /// this many <c>Accept-Language</c> values (the
    /// <c>AcceptLanguageHeaderRequestCultureProvider.MaximumAcceptLanguageHeaderValuesToTry</c>
    /// default), so trying more would pick a culture the server never reaches.
    /// </summary>
    private const int MaxBrowserLanguagesToTry = 3;

    /// <summary>
    /// Resolves the culture from the address, the browser's culture cookie, then its preferred languages
    /// (falling back to <see cref="SupportedCultures.Default"/>) and assigns it to
    /// <see cref="CultureInfo.DefaultThreadCurrentCulture"/> / <see cref="CultureInfo.DefaultThreadCurrentUICulture"/>.
    /// The pseudo locale is never accepted; a Development host that wants it uses
    /// <see cref="SetBrowserCultureAsync(IJSRuntime, bool)"/>.
    /// </summary>
    /// <param name="jsRuntime">The WASM host's JS runtime (resolve from <c>host.Services</c>).</param>
    /// <returns>A task that completes once the thread default cultures are set.</returns>
    public static Task SetBrowserCultureAsync(IJSRuntime jsRuntime) =>
        SetBrowserCultureAsync(jsRuntime, allowPseudoLocale: false);

    /// <summary>
    /// Resolves the culture from the address, the culture cookie and the preferred languages exactly as
    /// <see cref="SetBrowserCultureAsync(IJSRuntime)"/> does, additionally keeping the
    /// <see cref="SupportedCultures.PseudoLocale"/> when <paramref name="allowPseudoLocale"/> is
    /// <see langword="true"/>. The server accepts the pseudo locale only in Development
    /// (<c>MapCultureEndpoint</c> and request localization), so pass
    /// <c>builder.HostEnvironment.IsDevelopment()</c> from the WASM <c>Program.cs</c>: hydration then
    /// stays in the pseudo locale the server prerendered, and the pseudo localizer registered by
    /// <c>AddUIShared</c> transforms the client's strings too.
    /// </summary>
    /// <param name="jsRuntime">The WASM host's JS runtime (resolve from <c>host.Services</c>).</param>
    /// <param name="allowPseudoLocale">Whether the pseudo locale is a culture this host may run in.</param>
    /// <returns>A task that completes once the thread default cultures are set.</returns>
    public static async Task SetBrowserCultureAsync(IJSRuntime jsRuntime, bool allowPseudoLocale)
    {
        ArgumentNullException.ThrowIfNull(jsRuntime);

#pragma warning disable BL0016 // Runs in the WASM Program.cs before the host starts (no circuit), and a failure must reach that caller rather than silently boot in the default culture
        await using var module = await jsRuntime.InvokeAsync<IJSObjectReference>(
            "import", "./_content/MMCA.Common.UI/culture.js");
        var resolved = Match(await module.InvokeAsync<string?>("getQueryCulture"), allowPseudoLocale)
            ?? Match(await module.InvokeAsync<string?>("getCulture"), allowPseudoLocale)
            ?? MatchFirst(await module.InvokeAsync<string[]?>("getBrowserLanguages"), allowPseudoLocale)
            ?? SupportedCultures.Default;
#pragma warning restore BL0016

        var cultureInfo = new CultureInfo(resolved);
        CultureInfo.DefaultThreadCurrentCulture = cultureInfo;
        CultureInfo.DefaultThreadCurrentUICulture = cultureInfo;
    }

    /// <summary>
    /// The first of the browser's preferred <paramref name="languages"/> (at most
    /// <see cref="MaxBrowserLanguagesToTry"/>) that <see cref="Match"/> resolves, or
    /// <see langword="null"/> when none does.
    /// </summary>
    private static string? MatchFirst(string[]? languages, bool allowPseudoLocale) =>
        languages?
            .Take(MaxBrowserLanguagesToTry)
            .Select(language => Match(language, allowPseudoLocale))
            .FirstOrDefault(match => match is not null);

    /// <summary>
    /// Request localization's own matching rule: <paramref name="culture"/> itself when it is a culture
    /// this host may run in, else its nearest parent that is (<c>es-ES</c> resolves to <c>es</c>), else
    /// <see langword="null"/>. Only parents count, never siblings, so <c>en-GB</c> does not resolve to
    /// <c>en-US</c>, exactly as on the server.
    /// </summary>
    private static string? Match(string? culture, bool allowPseudoLocale)
    {
        for (var candidate = culture; !string.IsNullOrWhiteSpace(candidate); candidate = ParentOf(candidate))
        {
            if (SupportedCultures.IsSupported(candidate)
                || allowPseudoLocale && SupportedCultures.IsPseudoLocale(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>The culture name with its last subtag removed (<c>zh-Hant-TW</c> to <c>zh-Hant</c>), or null.</summary>
    private static string? ParentOf(string culture)
    {
        var separator = culture.AsSpan().LastIndexOf('-');
        return separator > 0 ? culture[..separator] : null;
    }
}
