// Centralised navigation/session interop helpers used by ListPageStateService
// (sessionStorage tier) and MauiBackNavigationBridge.
//
// Every call is wrapped in try/catch so that:
//   * Safari Private Browsing (which throws on storage writes)
//   * iframes / WebViews with disabled storage
//   * SSR-time invocations that race the JS runtime
// degrade gracefully and never break the calling Blazor component.

// ── sessionStorage helpers ──────────────────────────────────────────────────

export function sessionGet(key) {
    try {
        const raw = window.sessionStorage.getItem(key);
        if (raw === null || raw === undefined) {
            return null;
        }
        return JSON.parse(raw);
    } catch {
        return null;
    }
}

export function sessionSet(key, value) {
    try {
        window.sessionStorage.setItem(key, JSON.stringify(value));
        return true;
    } catch {
        return false;
    }
}

export function sessionRemove(key) {
    try {
        window.sessionStorage.removeItem(key);
        return true;
    } catch {
        return false;
    }
}

// Removes every key that starts with the prefix and nothing else (sign-out forgets the
// list pages' mmca.lps:* state). Keys are collected first because removing while
// walking sessionStorage by index shifts the indices. Returns how many were removed.
export function sessionRemoveByPrefix(prefix) {
    try {
        const doomed = [];
        for (let i = 0; i < window.sessionStorage.length; i++) {
            const key = window.sessionStorage.key(i);
            if (key !== null && key.startsWith(prefix)) {
                doomed.push(key);
            }
        }
        for (const key of doomed) {
            window.sessionStorage.removeItem(key);
        }
        return doomed.length;
    } catch {
        return 0;
    }
}

// ── History helpers ─────────────────────────────────────────────────────────

// Used by MauiBackNavigationBridge: attempt to go back inside the WebView's
// own history stack. Resolves { handled, atRoot } so the MAUI host can decide
// whether to bubble the back gesture (e.g. exit the app on Android root).
//
// history.length cannot tell: it counts FORWARD entries too, so after a deep-link
// cold start (landing entry + the link's entry) Back returned to the landing entry,
// which still reported length 2, and the app never closed (ADC Run 23 A-75). Nor can
// history.state: Blazor stamps _index only on entries it pushes, not on the landing
// entry or a native anchor jump. So go back and see: a traversal fires popstate; at
// the first entry history.back() does nothing and the wait times out.
const backTraversalTimeoutMs = 400;

export function tryGoBack() {
    try {
        if ((window.history.length || 0) <= 1) {
            return Promise.resolve({ handled: false, atRoot: true });
        }

        return new Promise(resolve => {
            let settled = false;
            const finish = result => {
                if (settled) {
                    return;
                }
                settled = true;
                clearTimeout(timer);
                window.removeEventListener('popstate', onPopState);
                resolve(result);
            };
            const onPopState = () => finish({ handled: true, atRoot: false });
            const timer = setTimeout(() => finish({ handled: false, atRoot: true }), backTraversalTimeoutMs);
            window.addEventListener('popstate', onPopState);
            window.history.back();
        });
    } catch {
        return Promise.resolve({ handled: false, atRoot: true });
    }
}
