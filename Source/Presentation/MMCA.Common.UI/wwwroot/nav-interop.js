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

// Used by MauiBackNavigationBridge: close what is open on top of the page, or else
// attempt to go back inside the WebView's own history stack. Resolves { handled, atRoot } so the MAUI host can decide
// whether to bubble the back gesture (e.g. exit the app on Android root).
//
// history.length cannot tell: it counts FORWARD entries too, so after a deep-link
// cold start (landing entry + the link's entry) Back returned to the landing entry,
// which still reported length 2, and the app never closed (ADC Run 23 A-75). Nor can
// history.state: Blazor stamps _index only on entries it pushes, not on the landing
// entry or a native anchor jump. So go back and see: a traversal fires popstate; at
// the first entry history.back() does nothing and the wait times out.
const backTraversalTimeoutMs = 400;

export async function tryGoBack() {
    if (edgeTouchClosedALayer() || await closeTopLayer()) {
        return { handled: true, atRoot: false };
    }

    try {
        if ((window.history.length || 0) <= 1) {
            return { handled: false, atRoot: true };
        }

        return await new Promise(resolve => {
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
        return { handled: false, atRoot: true };
    }
}

// ── Open layers ─────────────────────────────────────────────────────────────

// What the user sees as "the thing on top", topmost kind first. Back closes one of them before it
// leaves the page, as it does everywhere else on Android; leaving first dropped the page under an open
// dialog or date picker, and a drawer stayed open over the page Back returned to.
const layers = [
    { open: '.mud-popover-open:not(.mud-tooltip)', overlay: '.mud-overlay-popover' },
    { open: '.mud-dialog-container', overlay: '.mud-overlay-dialog' },
    { open: '.mud-drawer-temporary.mud-drawer--open, .mud-drawer-overlay--open', overlay: '.mud-overlay-drawer, .mud-drawer-overlay--open' },
    { open: '.nav-toggler:checked', overlay: '.nav-backdrop' },
];

const layerCloseTimeoutMs = 300;

// Android's back swipe starts as a touch on the page's edge, which the system then takes over
// (pointercancel) before it sends Back. MudBlazor closes a list or a menu on that touch, so by then
// nothing is open and Back would leave the page (ADC run 26 A-75). A Back right after such a touch has
// done its work. The edge tells the swipe from a scroll, which ends in the same event.
const swipeEdgePx = 48;
const swipeToBackMs = 3000;
let edgeTouch = null;

document.addEventListener('pointerdown', e => {
    edgeTouch = null;
    if (e.clientX > swipeEdgePx && e.clientX < window.innerWidth - swipeEdgePx) {
        return;
    }

    const layer = layers.find(l => visible(l.open).length > 0);
    if (layer) {
        edgeTouch = { layer, open: visible(layer.open).length, takenOverAt: null };
    }
}, { capture: true, passive: true });

document.addEventListener('pointerup', () => { edgeTouch = null; }, { capture: true, passive: true });

document.addEventListener('pointercancel', () => {
    if (edgeTouch) {
        edgeTouch.takenOverAt = performance.now();
    }
}, { capture: true, passive: true });

function edgeTouchClosedALayer() {
    const touch = edgeTouch;
    edgeTouch = null;
    return touch !== null
        && touch.takenOverAt !== null
        && performance.now() - touch.takenOverAt < swipeToBackMs
        && visible(touch.layer.open).length < touch.open;
}

async function closeTopLayer() {
    try {
        // The app lock is not a layer to close, and nothing behind it may change while it is up.
        if (document.querySelector('.mmca-app-lock-root')) {
            return false;
        }

        for (const layer of layers) {
            const open = visible(layer.open);
            if (open.length === 0) {
                continue;
            }

            // Escape first, because it hands focus back to the control that opened the layer; then a tap
            // beside it, for a layer that does not listen to the keyboard. One that closes on neither
            // (a dialog that insists on an answer) does not hold Back: it goes on to the history.
            const top = open[open.length - 1];
            pressEscape(top);
            if (await hasClosed(layer, open.length)) {
                return true;
            }

            tapBeside(layer);
            return await hasClosed(layer, open.length);
        }
    } catch {
        // Fall through to the history.
    }

    return false;
}

function visible(selector) {
    return Array.from(document.querySelectorAll(selector)).filter(e => e.getClientRects().length > 0);
}

function pressEscape(layer) {
    // A select list or a menu opens beside its control, which keeps the focus; a dialog or a drawer
    // takes it. With the focus somewhere else the layer itself is told.
    const focused = document.activeElement;
    const target = focused && focused !== document.body ? focused : (layer.querySelector('.mud-dialog') || layer);
    for (const type of ['keydown', 'keyup']) {
        target.dispatchEvent(new KeyboardEvent(type, { key: 'Escape', code: 'Escape', bubbles: true, cancelable: true }));
    }
}

function tapBeside(layer) {
    const overlays = visible(layer.overlay);
    const overlay = overlays[overlays.length - 1];
    if (!overlay) {
        return;
    }

    // A modal overlay listens to its own click. The others let the pointer through and are found by its
    // position instead, so the corner of the overlay is what gets tapped.
    const box = overlay.getBoundingClientRect();
    const at = { clientX: box.left + 1, clientY: box.top + 1, bubbles: true, cancelable: true };
    overlay.dispatchEvent(new PointerEvent('pointerdown', at));
    overlay.dispatchEvent(new PointerEvent('pointerup', at));
    overlay.dispatchEvent(new MouseEvent('click', at));
}

async function hasClosed(layer, before) {
    const until = performance.now() + layerCloseTimeoutMs;
    while (performance.now() < until) {
        await new Promise(resolve => setTimeout(resolve, 20));
        if (visible(layer.open).length < before) {
            return true;
        }
    }

    return false;
}
