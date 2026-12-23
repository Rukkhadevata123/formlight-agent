const key = 'formlight.status.fields';
const openers = new WeakMap();

export function focusPanel(panel) {
    if (!panel || panel.inert) return;
    openers.set(panel, document.activeElement);
    if (!panel.contains(document.activeElement))
        (panel.querySelector('.source-path') || panel).focus({preventScroll: true});
}

export async function exitPanel(panel) {
    if (!panel) return;
    const shade = panel.previousElementSibling;
    const opener = openers.get(panel);
    panel.inert = true;
    panel.classList.add('closing');
    shade?.classList.add('closing');
    // Wait on the animation timeline. A slow first frame can consume a wall-clock timeout.
    const exit = panel.getAnimations().find(animation => animation.animationName === 'panel-out');
    if (exit && !document.hidden) {
        // A tab hidden during dismissal may stop receiving animation frames.
        const finish = () => exit.finish();
        document.addEventListener('visibilitychange', finish, { once: true });
        try {
            await Promise.allSettled([exit.finished]);
        } finally {
            document.removeEventListener('visibilitychange', finish);
        }
    }
    if (opener?.isConnected) opener.focus({preventScroll: true});
}

export function selection(text) {
    return text && [text.selectionStart, text.selectionEnd];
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
