const page = document.documentElement;
try { page.dataset.theme = localStorage.getItem('formlight.theme') || 'system'; } catch {}

document.addEventListener('click', event => {
    if (event.target.closest('.theme')) {
        const dark = page.dataset.theme === 'dark' ||
            (page.dataset.theme === 'system' && matchMedia('(prefers-color-scheme: dark)').matches);
        page.dataset.theme = dark ? 'light' : 'dark';
        try { localStorage.setItem('formlight.theme', page.dataset.theme); } catch {}
    }
    if (event.target.closest('.suggestions button'))
        document.querySelector('.composer textarea')?.focus();
});
document.addEventListener('keydown', event => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing && event.target.matches('.composer textarea')) {
        event.preventDefault();
        if (!event.repeat) event.target.closest('.composer').querySelector('.send').click();
    }
});

// Only follow new messages while pinned to the end. Allow for fractional scroll offsets.
let viewport, thread, follow;
function trackReader() {
    follow = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight <= 2;
}
new MutationObserver(records => {
    const next = document.querySelector('.scroll');
    const changed = next !== viewport || next?.dataset.thread !== thread;
    if (next !== viewport) {
        viewport?.removeEventListener('scroll', trackReader);
        viewport = next;
        viewport?.addEventListener('scroll', trackReader);
    }
    if (!viewport) return;
    if (changed) {
        thread = viewport.dataset.thread;
        follow = true;
    }
    if (follow && (changed || records.some(record => viewport.contains(record.target))))
        viewport.scrollTop = viewport.scrollHeight;
}).observe(page, { subtree: true, childList: true, characterData: true, attributeFilter: ['data-thread'] });
