// Clears the HttpOnly session cookies on the UI host's origin at logout (invoked via JS interop by
// ISessionCookieSync in Blazor Server and WebAssembly). Nothing on this page ever writes those
// cookies: the server is their only writer, when it obtains or rotates the tokens itself, and a
// Blazor Server circuit seeds them through mmcaAuthHandoff.setCookie (below) with an opaque handoff.
// Returns whether the endpoint answered 2xx, so the caller can tell a cleared cookie from a failed
// clear (a 429 from the host limiter, a dropped connection). The clear is tried twice.
window.mmcaAuthCookie = {
    clear: async function () {
        let ok = false;
        for (let attempt = 0; attempt < 2 && !ok; attempt++) {
            try {
                const response = await fetch('/auth/session-cookie', {
                    method: 'DELETE',
                    credentials: 'same-origin'
                });
                ok = response.ok;
            } catch (e) {
                console.warn('mmcaAuthCookie.clear failed', e);
                ok = false;
            }
        }
        return ok;
    }
};

// Same-origin "validate-or-refresh": the session is refreshed server-side from the HttpOnly refresh
// cookie when the access cookie has expired. Neither credential reaches JS: the endpoint answers with
// a claims-only (unsigned) copy of the access token, enough to render the user's state.
// Returns that token string, or null when the endpoint answers 401 (no valid session) or its 2xx
// body carries no token. Any
// other failure (a 429 from the host limiter, a 5xx, a dropped connection) throws, because it says
// nothing about the session and the caller must not treat it as "signed out".
window.mmcaAuthSession = {
    getToken: async function () {
        const response = await fetch('/auth/session/token', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Accept': 'application/json' }
        });
        if (response.status === 401) {
            return null;
        }
        if (!response.ok) {
            throw new Error('mmcaAuthSession.getToken: HTTP ' + response.status);
        }
        const data = await response.json();
        return data && data.accessToken ? data.accessToken : null;
    }
};

// Same-origin API proxy hosts (AddCommonSameOriginApiProxy, MMCA.Common.UI.Web). The Blazor Server
// circuit holds its tokens in server memory and must never pass them through this page, so these two
// helpers only ever carry an opaque, server-encrypted, short-lived handoff string: JS can neither read
// a token out of it nor use it against any API. Both send the proxy's fixed CSRF header.
window.mmcaAuthHandoff = {
    // Seeds the HttpOnly session cookies from a protected token pair the circuit produced.
    setCookie: async function (handoff) {
        try {
            const response = await fetch('/auth/session-cookie/handoff', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'X-CSRF': '1' },
                credentials: 'same-origin',
                body: JSON.stringify({ handoff: handoff })
            });
            return response.ok;
        } catch (e) {
            console.warn('mmcaAuthHandoff.setCookie failed', e);
            return false;
        }
    },
    // Validate-or-refresh from the session cookies; returns a protected access token for the circuit,
    // or null ONLY when the endpoint answers 401 (no valid session). Any other failure throws, for the
    // same reason as mmcaAuthSession.getToken. forceRefresh is set when the circuit renews a token an
    // API refused: the access cookie still holds that token, so only a real refresh can end the session.
    getToken: async function (forceRefresh) {
        const response = await fetch(forceRefresh ? '/auth/session/handoff?refresh=1' : '/auth/session/handoff', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Accept': 'application/json', 'X-CSRF': '1' }
        });
        if (response.status === 401) {
            return null;
        }
        if (!response.ok) {
            throw new Error('mmcaAuthHandoff.getToken: HTTP ' + response.status);
        }
        const data = await response.json();
        return data && data.handoff ? data.handoff : null;
    }
};

// Read-only view-as (ADR-137), web hosts with the same-origin API proxy only. Both calls go from the
// browser through the proxy, which keeps the view-as token in its HttpOnly overlay cookie: the page
// never sees it. Both send the proxy's fixed CSRF header and reload the app on the session they leave.
// The list pages keep their search and filters in this tab's sessionStorage, which outlives that
// reload, so both calls drop them (the mmca.lps: keys ListPageStateService writes): a view must not
// open on the staff user's searches, nor leave its own behind.
window.mmcaViewAs = {
    forgetListState: function () {
        try {
            Object.keys(window.sessionStorage)
                .filter(key => key.startsWith('mmca.lps:'))
                .forEach(key => window.sessionStorage.removeItem(key));
        } catch (e) {
            console.warn('mmcaViewAs.forgetListState failed', e);
        }
    },
    // Starts a view; returns the HTTP status (0 when the request failed) and reloads on success.
    start: async function (url, reason) {
        try {
            const response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'X-CSRF': '1' },
                credentials: 'same-origin',
                body: JSON.stringify({ reason: reason })
            });
            if (response.ok) {
                window.mmcaViewAs.forgetListState();
                window.location.assign('/');
            }
            return response.status;
        } catch (e) {
            console.warn('mmcaViewAs.start failed', e);
            return 0;
        }
    },
    // Ends the view; the proxy deletes the overlay whatever the API answered, so this always reloads.
    end: async function (url) {
        try {
            await fetch(url, {
                method: 'POST',
                headers: { 'X-CSRF': '1' },
                credentials: 'same-origin'
            });
        } catch (e) {
            console.warn('mmcaViewAs.end failed', e);
        }
        window.mmcaViewAs.forgetListState();
        window.location.assign('/');
    }
};
