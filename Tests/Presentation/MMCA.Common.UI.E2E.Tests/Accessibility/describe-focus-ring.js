// What is wrong with the focus ring of the focused control inside root, or '' when it is fine.
// The focused input of a checkbox, switch or radio is invisible (opacity 0), so the ring is looked for on
// the focused element and its ancestors up to root, and an outline on an invisible element does not count.
// The contrast is the lower of the two against the element's own composited background and its parent's.
root => {
    const parse = c => {
        const n = (c.match(/[\d.]+/g) || ['0', '0', '0', '0']).map(Number);
        return [n[0], n[1], n[2], n.length > 3 ? n[3] : 1];
    };
    const over = (top, under) => [0, 1, 2].map(i => top[i] * top[3] + under[i] * (1 - top[3])).concat([1]);
    const backgroundOf = e => {
        const chain = [];
        for (let n = e; n; n = n.parentElement) { chain.unshift(parse(getComputedStyle(n).backgroundColor)); }
        return chain.reduce((under, top) => over(top, under), [255, 255, 255, 1]);
    };
    const luminance = c => {
        const [r, g, b] = c.slice(0, 3).map(v => v / 255).map(v => v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    };
    const contrast = (a, b) => {
        const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
        return (hi + 0.05) / (lo + 0.05);
    };
    const visible = e => {
        for (let n = e; n; n = n.parentElement) { if (Number(getComputedStyle(n).opacity) < 1) { return false; } }
        return true;
    };

    const focused = document.activeElement;
    if (!root.contains(focused)) { return 'focus is outside the control'; }
    for (let e = focused; e && root.contains(e); e = e.parentElement) {
        const s = getComputedStyle(e);
        const width = parseFloat(s.outlineWidth);
        if (s.outlineStyle === 'none' || width < 2 || !visible(e)) { continue; }

        const reach = width + parseFloat(s.outlineOffset);
        const r = e.getBoundingClientRect();
        for (let a = e.parentElement; a; a = a.parentElement) {
            const o = getComputedStyle(a);
            if (o.overflowX === 'visible' && o.overflowY === 'visible') { continue; }
            const c = a.getBoundingClientRect();
            if (r.left - reach < c.left - 0.5 || r.right + reach > c.right + 0.5 || r.top - reach < c.top - 0.5 || r.bottom + reach > c.bottom + 0.5) {
                return 'the ring is cut off by .' + a.className;
            }
        }

        const parent = backgroundOf(e.parentElement);
        const ring = over(parse(s.outlineColor), parent);
        const ratio = Math.min(contrast(ring, parent), contrast(ring, backgroundOf(e)));
        return ratio >= 3 ? '' : 'the ring has a contrast of ' + ratio.toFixed(2) + ':1, under 3:1';
    }
    return 'no outline of at least 2px on ' + focused.tagName + '.' + focused.className + ' or its control';
}
