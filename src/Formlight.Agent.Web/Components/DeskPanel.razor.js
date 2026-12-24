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

const noticeKey = 'formlight.notifications';
const seenKey = 'formlight.notifications.seen';

export function noticesEnabled() {
    try { return 'Notification' in window && Notification.permission === 'granted' && localStorage.getItem(noticeKey) === 'yes'; }
    catch { return false; }
}

export async function setNotices(enabled) {
    try {
        if (!enabled) { localStorage.removeItem(noticeKey); return false; }
        if (!('Notification' in window) || await Notification.requestPermission() !== 'granted') return false;
        localStorage.setItem(noticeKey, 'yes');
        return true;
    } catch { return false; }
}

export async function notify(id, text) {
    const publish = () => {
        if (!noticesEnabled()) return;
        const seen = JSON.parse(localStorage.getItem(seenKey) || '[]');
        if (seen.includes(id)) return;
        localStorage.setItem(seenKey, JSON.stringify([...seen.slice(-63), id]));
        new Notification('Formlight Agent', { body: text, tag: id });
    };
    try {
        if (navigator.locks) await navigator.locks.request('formlight-notice', publish);
        else publish();
    } catch {}
}

let highlightTimer;
export function revealTurn(turnId, callId) {
    const article = document.querySelector(`article[data-turn="${turnId}"]`);
    if (!article) return;
    let target = article;
    if (callId) {
        const match = Array.from(article.querySelectorAll('[data-call]')).find(el => el.dataset.call === callId);
        if (match) {
            const group = match.closest('.tool-group');
            if (group) group.open = true;
            if (match.matches('details')) match.open = true;
            target = match;
        }
    }
    document.querySelectorAll('.search-target').forEach(el => el.classList.remove('search-target'));
    target.classList.add('search-target');
    target.scrollIntoView({ block: callId ? 'center' : 'start' });
    const viewport = document.querySelector('.scroll');
    // Update desk.js scroll tracking immediately so subsequent updates do not pull back to the bottom.
    viewport?.dispatchEvent(new Event('scroll'));
    clearTimeout(highlightTimer);
    highlightTimer = setTimeout(() => target.classList.remove('search-target'), 2400);
}
