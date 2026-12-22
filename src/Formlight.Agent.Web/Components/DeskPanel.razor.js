const key = 'formlight.status.fields';
const openers = new WeakMap();

export function focusPanel(panel) {
    if (!panel || panel.inert) return;
    openers.set(panel, document.activeElement);
    if (!panel.contains(document.activeElement)) panel.focus({preventScroll: true});
}

export async function exitPanel(panel) {
    if (!panel) return;
    const shade = panel.previousElementSibling;
    const opener = openers.get(panel);
    panel.inert = true;
    panel.classList.add('closing');
    shade?.classList.add('closing');
    // A hidden tab may pause the animation timeline. Never delay an action indefinitely.
    const animations = panel.getAnimations().map(a => a.finished);
    if (animations.length && !document.hidden)
        await Promise.race([Promise.allSettled(animations), new Promise(resolve => setTimeout(resolve, 260))]);
    if (opener?.isConnected) opener.focus({preventScroll: true});
}

export function readFields() {
    try {
        const fields = JSON.parse(localStorage.getItem(key));
        return Array.isArray(fields) && fields.every(f => typeof f === 'string') ? fields : null;
    } catch { return null; }
}

export function writeFields(fields) {
    try { localStorage.setItem(key, JSON.stringify(fields)); } catch {}
}
