// Start-up watchdog for a MAUI head's index.html. A full page load inside the app (sign-in, sign-out, a
// language change) now and then leaves the host page on its loading placeholder for good: messages of the
// page being left and of the new one cross in the WebView, and Blazor never attaches. Only closing the app
// helped. When the placeholder is still inside #app after the wait, load the page once more and say so in
// the console, which the in-app diagnostics log records.
//
// Once per stuck start: the mark set before the reload is cleared by the first start that renders, so a
// page that can never start does not reload for ever. Include it after blazor.webview.js.
//
// It also loads nav-interop.js with the page. Blazor imports that module on the first Back, which is too
// late for it to see the touch that started the swipe.
(function () {
    'use strict';

    import('./nav-interop.js').catch(function () {
        // Back then works as it does without the module's touch listener.
    });

    var markKey = 'mmca.start-watchdog';
    var script = document.currentScript;
    var waitMs = Number(script && script.getAttribute('data-wait-ms')) || 15000;

    function isStarting() {
        return document.querySelector('#app .host-loading-spinner') !== null;
    }

    function readMark() {
        try {
            return window.sessionStorage.getItem(markKey) !== null;
        } catch {
            // No storage means no way to stop at one reload, so act as if it was used.
            return true;
        }
    }

    function clearMark() {
        try {
            window.sessionStorage.removeItem(markKey);
        } catch {
            // Nothing was stored either.
        }
    }

    function onTimeUp() {
        observer.disconnect();
        if (!isStarting()) {
            clearMark();
            return;
        }

        if (readMark()) {
            console.error('MMCA start-up: the page did not start after a reload either.');
            return;
        }

        console.warn('MMCA start-up: the page did not start in ' + waitMs + ' ms; reloading it once.');
        window.sessionStorage.setItem(markKey, '1');
        window.location.reload();
    }

    var timer = window.setTimeout(onTimeUp, waitMs);
    var observer = new MutationObserver(function () {
        if (!isStarting()) {
            window.clearTimeout(timer);
            observer.disconnect();
            clearMark();
        }
    });
    observer.observe(document.getElementById('app') || document.body, { childList: true, subtree: true });
})();
