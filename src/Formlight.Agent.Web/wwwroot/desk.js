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

// Follow streaming text only while the reader is near the bottom.
let viewport, follow;
new MutationObserver(() => {
    const next = document.querySelector('.scroll');
    if (next !== viewport) {
        viewport = next;
        follow = true;
        next?.addEventListener('scroll', () => {
            follow = next.scrollHeight - next.scrollTop - next.clientHeight < 70;
        });
    }
    if (viewport && follow) viewport.scrollTop = viewport.scrollHeight;
}).observe(page, { subtree: true, childList: true, characterData: true });
