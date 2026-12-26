// Reads the ASP.NET culture cookie (.AspNetCore.Culture, value "c=<culture>|uic=<uiCulture>") so the
// Blazor WebAssembly client can set its thread culture to match the server's SSR prerender (ADR-027).
// Returns the UI culture string, or null when the cookie is absent/unparseable.
export function getCulture() {
    const cookieName = '.AspNetCore.Culture';
    const cookies = document.cookie ? document.cookie.split('; ') : [];
    for (const cookie of cookies) {
        const separator = cookie.indexOf('=');
        if (separator < 0) {
            continue;
        }
        if (cookie.substring(0, separator) !== cookieName) {
            continue;
        }
        const raw = decodeURIComponent(cookie.substring(separator + 1));
        for (const part of raw.split('|')) {
            if (part.startsWith('uic=')) {
                return part.substring(4);
            }
        }
    }
    return null;
}

// The language the address asks for, which the server's request localization puts before the cookie
// (?ui-culture=, or ?culture= alone, which stands for both there too), or null when it names none.
export function getQueryCulture() {
    const query = new URLSearchParams(window.location.search);
    return query.get('ui-culture') || query.get('culture');
}

// The browser's preferred languages, most preferred first: the same list the browser turns into the
// Accept-Language header the server's request localization falls back to when there is no cookie, so
// the WebAssembly bootstrap can resolve the culture the server prerendered (ADR-027). Matching against
// the supported cultures happens in MmcaCultureBootstrap, not here.
export function getBrowserLanguages() {
    if (navigator.languages && navigator.languages.length > 0) {
        return Array.from(navigator.languages);
    }
    return navigator.language ? [navigator.language] : [];
}

// Returns focus to the culture switcher's activator once its menu has closed (WCAG 2.4.3): MudMenu
// removes the open list without moving focus, so Escape, or choosing a language, otherwise drops focus
// onto <body>. Only when focus was left with the menu (inside its popover, or already dropped onto
// <body>): a click that closed the menu by focusing another control keeps that control.
export function returnFocusToMenuActivator(menuId) {
    const menu = document.getElementById(menuId);
    const activator = menu ? menu.querySelector('.mud-menu-activator') : null;
    if (!activator) {
        return;
    }
    const active = document.activeElement;
    if (!active || active === document.body || active.closest('.mud-popover')) {
        activator.focus();
    }
}

// Sets <html lang> to the active UI language (ADR-027 Decision 10). A Blazor Web head emits the right
// value server-side from CurrentCulture, so this is a no-op there. A MAUI Blazor Hybrid head serves a
// STATIC index.html that cannot be templated, so without this the document keeps declaring whatever
// language was hardcoded, misreporting the page language to assistive technology (WCAG 3.1.1) after a
// switch. Automated checks do not catch it: axe flags a missing or malformed lang, never a wrong one.
export function setDocumentLanguage(language) {
    if (language) {
        document.documentElement.lang = language;
    }
}
