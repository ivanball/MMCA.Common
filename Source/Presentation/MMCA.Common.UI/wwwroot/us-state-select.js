// Type-ahead for UsStateSelect: collects what is typed without a pause and hands the whole text to the
// component, which knows both the names and the codes. The listener runs in the capture phase, so
// MudSelect's own one-letter search never sees these keys; every other key passes through untouched.

const pauseMs = 1000;

export function listen(root, component) {
    if (!root) {
        return;
    }

    let typed = '';
    let lastKeyAt = 0;

    root.addEventListener('keydown', e => {
        if (e.isComposing || e.ctrlKey || e.altKey || e.metaKey || !e.key || e.key.length !== 1) {
            // Shift alone is part of typing a capital letter.
            if (e.key !== 'Shift') {
                typed = '';
            }
            return;
        }

        if (performance.now() - lastKeyAt > pauseMs) {
            typed = '';
        }

        // A space inside a name ("New York") is part of it; on its own it opens the list as before.
        if (e.key === ' ' && typed === '') {
            return;
        }

        e.preventDefault();
        e.stopPropagation();
        typed += e.key;
        lastKeyAt = performance.now();
        component.invokeMethodAsync('OnTypedAsync', typed).catch(() => { });
    }, true);
}
